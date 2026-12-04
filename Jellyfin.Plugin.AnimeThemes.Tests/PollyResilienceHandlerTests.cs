using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.AnimeThemes.Tests;

public sealed class PollyResilienceHandlerTests
{
    private sealed class ScriptedHandler(params Func<CancellationToken, Task<HttpResponseMessage>>[] steps) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var step = steps[Math.Min(Calls, steps.Length - 1)];
            Calls++;
            return step(cancellationToken);
        }
    }

    private static Func<CancellationToken, Task<HttpResponseMessage>> Answer(HttpStatusCode status)
        => _ => Task.FromResult(new HttpResponseMessage(status));

    private static HttpClient CreateClient(ScriptedHandler inner, TimeSpan? attemptTimeout = null, int maxRetries = 3)
    {
        var handler = new PollyResilienceHandler(
            NullLogger<PollyResilienceHandler>.Instance,
            attemptTimeout,
            baseDelay: TimeSpan.FromMilliseconds(1),
            maxRetries)
        {
            InnerHandler = inner
        };
        return new HttpClient(handler) { BaseAddress = new Uri("https://example.test") };
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.RequestTimeout)]
    public async Task RetriesTransientAnswers(HttpStatusCode status)
    {
        var inner = new ScriptedHandler(Answer(status), Answer(status), Answer(HttpStatusCode.OK));
        using var client = CreateClient(inner);

        using var response = await client.GetAsync("/x");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, inner.Calls);
    }

    [Fact]
    public async Task RetriesNetworkErrors()
    {
        var inner = new ScriptedHandler(_ => throw new HttpRequestException("reset"), Answer(HttpStatusCode.OK));
        using var client = CreateClient(inner);

        using var response = await client.GetAsync("/x");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task DoesNotRetryClientErrors()
    {
        var inner = new ScriptedHandler(Answer(HttpStatusCode.NotFound));
        using var client = CreateClient(inner);

        using var response = await client.GetAsync("/x");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task GivesUpAfterTheLastRetryAndReturnsTheLastAnswer()
    {
        var inner = new ScriptedHandler(Answer(HttpStatusCode.ServiceUnavailable));
        using var client = CreateClient(inner, maxRetries: 3);

        using var response = await client.GetAsync("/x");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(4, inner.Calls);
    }

    [Fact]
    public async Task RetriesAnAttemptThatTimesOut()
    {
        var inner = new ScriptedHandler(
            async token =>
            {
                await Task.Delay(TimeSpan.FromSeconds(10), token);
                return new HttpResponseMessage(HttpStatusCode.OK);
            },
            Answer(HttpStatusCode.OK));
        using var client = CreateClient(inner, attemptTimeout: TimeSpan.FromMilliseconds(100));

        using var response = await client.GetAsync("/x");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task DoesNotRetryWhenTheCallerCancels()
    {
        using var cts = new CancellationTokenSource();
        var inner = new ScriptedHandler(async _ =>
        {
            await cts.CancelAsync();
            throw new OperationCanceledException(cts.Token);
        });
        using var client = CreateClient(inner);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAsync("/x", cts.Token));
        Assert.Equal(1, inner.Calls);
    }
}
