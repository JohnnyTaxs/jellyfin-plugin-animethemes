using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Polly;
using Polly.Retry;
using Polly.Timeout;

namespace Jellyfin.Plugin.AnimeThemes;

/// <summary>
/// Resilience handler that uses Polly under the hood: retries transient failures (network errors, timeouts,
/// 408, 429 and 5xx answers) with exponential backoff and jitter, honouring <c>Retry-After</c>.
/// </summary>
public sealed class PollyResilienceHandler : DelegatingHandler
{
    /// <summary>
    /// Default number of retries after the first attempt.
    /// </summary>
    public const int DefaultMaxRetries = 4;

    // A longer Retry-After is cut to this, so one answer cannot hold the scheduled task for hours.
    private static readonly TimeSpan _maxRetryAfter = TimeSpan.FromMinutes(2);

    private readonly ResiliencePipeline<HttpResponseMessage> _pipeline;
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="PollyResilienceHandler"/> class.
    /// </summary>
    public PollyResilienceHandler()
        : this(NullLogger<PollyResilienceHandler>.Instance)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PollyResilienceHandler"/> class.
    /// </summary>
    /// <param name="logger">Logger for the retries (debug level).</param>
    /// <param name="attemptTimeout">Time limit of each attempt until the response headers arrive; <c>null</c> for none.</param>
    /// <param name="baseDelay">Delay before the first retry, doubled for each further one; 2 seconds when <c>null</c>.</param>
    /// <param name="maxRetries">Number of retries after the first attempt.</param>
    public PollyResilienceHandler(ILogger<PollyResilienceHandler> logger, TimeSpan? attemptTimeout = null, TimeSpan? baseDelay = null, int maxRetries = DefaultMaxRetries)
    {
        _logger = logger;

        var builder = new ResiliencePipelineBuilder<HttpResponseMessage>()
            .AddRetry(GetRetryOptions(baseDelay ?? TimeSpan.FromSeconds(2), maxRetries));

        // Added after the retry, so it limits each attempt rather than all of them together.
        if (attemptTimeout is { } timeout)
        {
            builder.AddTimeout(timeout);
        }

        _pipeline = builder.Build();
    }

    /// <inheritdoc />
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        return _pipeline.ExecuteAsync(
            async token => await base.SendAsync(request, token).ConfigureAwait(false),
            cancellationToken).AsTask();
    }

    private static ValueTask<bool> HandleTransientHttpError(Outcome<HttpResponseMessage> outcome) => outcome switch
    {
        { Exception: HttpRequestException } => PredicateResult.True(),
        { Exception: TimeoutRejectedException } => PredicateResult.True(),
        { Result.StatusCode: HttpStatusCode.RequestTimeout } => PredicateResult.True(),
        { Result.StatusCode: HttpStatusCode.TooManyRequests } => PredicateResult.True(),
        { Result.StatusCode: >= HttpStatusCode.InternalServerError } => PredicateResult.True(),
        _ => PredicateResult.False()
    };

    private RetryStrategyOptions<HttpResponseMessage> GetRetryOptions(TimeSpan baseDelay, int maxRetries) => new()
    {
        ShouldHandle = args => HandleTransientHttpError(args.Outcome),
        MaxRetryAttempts = maxRetries,
        BackoffType = DelayBackoffType.Exponential,
        UseJitter = true,
        Delay = baseDelay,
        DelayGenerator = args => ValueTask.FromResult(GetRetryAfter(args.Outcome.Result, baseDelay)),
        OnRetry = args =>
        {
            _logger.LogDebug(
                "Request to {Host} failed ({Reason}); retry {Attempt} of {MaxAttempts} in {Delay}",
                args.Outcome.Result?.RequestMessage?.RequestUri?.Host ?? "AnimeThemes",
                args.Outcome.Exception?.Message ?? $"HTTP {(int?)args.Outcome.Result?.StatusCode}",
                args.AttemptNumber + 1,
                maxRetries,
                args.RetryDelay);

            // The response of a failed attempt is never returned to the caller, so release it.
            args.Outcome.Result?.Dispose();
            return default;
        }
    };

    private static TimeSpan? GetRetryAfter(HttpResponseMessage? response, TimeSpan minimum)
    {
        var retryAfter = response?.Headers.RetryAfter;
        if (retryAfter is null)
        {
            return null;
        }

        TimeSpan? wait = null;
        if (retryAfter.Delta is { } delta)
        {
            wait = delta;
        }
        else if (retryAfter.Date is { } date)
        {
            var untilDate = date - DateTimeOffset.UtcNow;
            wait = untilDate > TimeSpan.Zero ? untilDate : TimeSpan.Zero;
        }

        // "Retry-After: 0" must not turn the retries into a burst.
        if (wait < minimum)
        {
            wait = minimum;
        }

        return wait > _maxRetryAfter ? _maxRetryAfter : wait;
    }
}
