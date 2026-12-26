using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AnimeThemes.Exceptions;
using Jellyfin.Plugin.AnimeThemes.GraphQl;
using Jellyfin.Plugin.AnimeThemes.Models;
using Microsoft.Extensions.Logging;
using Polly.Timeout;

namespace Jellyfin.Plugin.AnimeThemes;

/// <summary>
/// Client of the AnimeThemes GraphQL API (https://api-docs.animethemes.moe/graphql/).
/// </summary>
/// <remarks>
/// The JSON:API at api.animethemes.moe was deprecated in July 2026 and answers 503 to every request since
/// November 2026; the documented API is now GraphQL, served by the Rust backend.
/// </remarks>
public sealed class AnimeThemesApi : IDisposable
{
    /// <summary>
    /// Base address of the GraphQL API.
    /// </summary>
    public const string BaseAddress = "https://rs.animethemes.moe";

    /// <summary>
    /// Path of the GraphQL endpoint, relative to <see cref="BaseAddress"/>.
    /// </summary>
    public const string GraphQlPath = "/graphql";

    /// <summary>
    /// Most external ids the API accepts in one <c>filterAnimeByExternalSite</c> query.
    /// </summary>
    public const int MaxIdsPerRequest = 100;

    /// <summary>
    /// Most series queried in one request (aliases); checked against the live API's complexity limit.
    /// </summary>
    public const int MaxSeriesPerRequest = 20;

    private const string SeriesMemberFields = "slug anime { nodes { id slug format year title { romaji } resourcesV2 { id site externalId } } }";

    // Depth 8 and well below the complexity limit of 200 for a chunk of 100 ids (checked against the live API).
    private const string FilterAnimeQuery = """
        query ($site: ResourceSite!, $ids: [Int!]) {
          filterAnimeByExternalSite(site: $site, id: $ids) {
            id
            slug
            year
            format
            title { romaji }
            resourcesV2 { id site externalId }
            series { nodes { slug } }
            themes {
              id
              type
              sequence
              slug
              group { name }
              entries {
                id
                version
                episodes
                nsfw
                spoiler
                videos {
                  nodes {
                    id
                    basename
                    filename
                    source
                    overlap
                    nc
                    link
                    audio { id filename path mimetype link }
                  }
                }
              }
            }
          }
        }
        """;

    // The API allows 90 requests per minute; one lookup per second leaves room for its retries,
    // which the resilience handler spaces on its own (never less than its base delay after a Retry-After).
    private static readonly TimeSpan _defaultMinInterval = TimeSpan.FromSeconds(1);

    private readonly HttpClient _client;
    private readonly ILogger _logger;
    private readonly string _endpoint;
    private readonly TimeSpan _minInterval;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _throttle = new(1, 1);
    private DateTimeOffset _nextRequestAt = DateTimeOffset.MinValue;

    /// <summary>
    /// Initializes a new instance of the <see cref="AnimeThemesApi"/> class.
    /// </summary>
    /// <param name="clientFactory">Client factory.</param>
    /// <param name="logger">Logger.</param>
    public AnimeThemesApi(IHttpClientFactory clientFactory, ILogger<AnimeThemesDownloader> logger)
        : this(clientFactory, logger, _defaultMinInterval, TimeProvider.System)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AnimeThemesApi"/> class.
    /// </summary>
    /// <param name="clientFactory">Client factory.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="minInterval">Least time between the starts of two requests.</param>
    /// <param name="timeProvider">Clock used for the throttle.</param>
    internal AnimeThemesApi(IHttpClientFactory clientFactory, ILogger logger, TimeSpan minInterval, TimeProvider timeProvider)
    {
        _logger = logger;
        _client = clientFactory.CreateClient("AnimeThemes");
        _endpoint = _client.BaseAddress is { } baseAddress ? new Uri(baseAddress, GraphQlPath).ToString() : GraphQlPath;
        _minInterval = minInterval;
        _timeProvider = timeProvider;
    }

    /// <summary>
    /// Finds anime with all their themes by their AniDB Ids.
    /// </summary>
    /// <param name="ids">IDs on AniDB, at most <see cref="MaxIdsPerRequest"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A dictionary with an entry for each passed <paramref name="ids"/>.</returns>
    /// <exception cref="AnimeThemesApiException">The API is unavailable or refused the query.</exception>
    public ValueTask<Dictionary<int, Anime[]>> FindByAniDbId(IEnumerable<int> ids, CancellationToken cancellationToken = default)
        => FindByExternalId(Sites.ANIDB, ids, cancellationToken);

    /// <summary>
    /// Finds anime with all their themes by their IDs on an external site (AniDB, AniList, MAL).
    /// </summary>
    /// <param name="site">The site, as named by the API's <c>ResourceSite</c> enum (see <see cref="Sites"/>).</param>
    /// <param name="ids">IDs on that site, at most <see cref="MaxIdsPerRequest"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A dictionary with an entry for each passed <paramref name="ids"/>.</returns>
    /// <exception cref="AnimeThemesApiException">The API is unavailable or refused the query.</exception>
    public async ValueTask<Dictionary<int, Anime[]>> FindByExternalId(string site, IEnumerable<int> ids, CancellationToken cancellationToken = default)
    {
        var idList = ids.Distinct().ToArray();

        _logger.LogInformation("Looking up {Count} shows in the AnimeThemes db by {Site} id...", idList.Length, site);

        if (idList.Length == 0)
        {
            return [];
        }

        if (idList.Length > MaxIdsPerRequest)
        {
            throw new ArgumentOutOfRangeException(nameof(ids));
        }

        var data = await QueryAsync<FilterAnimeData>(
            FilterAnimeQuery,
            new Dictionary<string, object> { ["site"] = site, ["ids"] = idList },
            cancellationToken).ConfigureAwait(false);

        var wanted = idList.ToHashSet();
        var animeById = (data.Anime ?? [])
            .Select(ToAnime)
            .SelectMany(a => (a.Resources ?? [])
                .Where(r => r.Site == site && wanted.Contains(r.ExternalId))
                .Select(r => (Id: r.ExternalId, Anime: a)))
            .GroupBy(e => e.Id)
            .ToDictionary(g => g.Key, g => g.Select(e => e.Anime).DistinctBy(a => a.Id).ToArray());

        _logger.LogInformation("Of a total of {TotalCount} shows, we were able to find entries for {FinalCount} shows", idList.Length, animeById.Count);

        return idList.ToDictionary(id => id, id => animeById.GetValueOrDefault(id) ?? []);
    }

    /// <summary>
    /// Finds the anime of AnimeThemes series (franchises), without their themes.
    /// </summary>
    /// <param name="slugs">Slugs of the series.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The members of each series found, by slug.</returns>
    /// <exception cref="AnimeThemesApiException">The API is unavailable or refused the query.</exception>
    public async ValueTask<Dictionary<string, SeriesMember[]>> FindSeriesMembers(IEnumerable<string> slugs, CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<string, SeriesMember[]>(StringComparer.Ordinal);
        foreach (var batch in slugs.Where(s => !string.IsNullOrEmpty(s)).Distinct(StringComparer.Ordinal).Chunk(MaxSeriesPerRequest))
        {
            // Slugs travel as variables, never inside the query text.
            var variables = new Dictionary<string, object>();
            var declarations = new List<string>();
            var selections = new List<string>();
            for (var i = 0; i < batch.Length; i++)
            {
                var name = string.Create(CultureInfo.InvariantCulture, $"s{i}");
                variables[name] = batch[i];
                declarations.Add($"${name}: String!");
                selections.Add($"{name}: series(slug: ${name}) {{ {SeriesMemberFields} }}");
            }

            var query = $"query ({string.Join(", ", declarations)}) {{ {string.Join(" ", selections)} }}";
            var data = await QueryAsync<Dictionary<string, GqlSeries?>>(query, variables, cancellationToken).ConfigureAwait(false);

            foreach (var series in data.Values)
            {
                if (series?.Slug is not { } slug)
                {
                    continue;
                }

                result[slug] = (series.Anime?.Nodes ?? [])
                    .Select(a => new SeriesMember(
                        a.Id,
                        a.Title?.Romaji ?? a.Slug ?? string.Empty,
                        a.Format,
                        a.Year,
                        AniDbIds(a).Cast<int?>().FirstOrDefault(),
                        AniDbIds(a) is { Count: > 1 } several ? several : null))
                    .ToArray();
            }
        }

        _logger.LogDebug("Found the members of {Count} AnimeThemes series", result.Count);
        return result;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _client.Dispose();
        _throttle.Dispose();
    }

    private async Task<T> QueryAsync<T>(string query, IReadOnlyDictionary<string, object> variables, CancellationToken cancellationToken)
        where T : class
    {
        await ThrottleAsync(cancellationToken).ConfigureAwait(false);

        _logger.LogDebug("Querying {Endpoint}", _endpoint);

        HttpResponseMessage response;
        try
        {
            // A buffered body, so the resilience handler can send the same request again.
            using var content = new StringContent(JsonSerializer.Serialize(new GraphQlRequest(query, variables)), Encoding.UTF8, "application/json");
            response = await _client.PostAsync(GraphQlPath, content, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            throw new AnimeThemesApiException($"AnimeThemes API ({_endpoint}) is unreachable: {e.Message}", isTransient: true, e);
        }
        catch (TimeoutRejectedException e)
        {
            throw new AnimeThemesApiException($"AnimeThemes API ({_endpoint}) timed out", isTransient: true, e);
        }
        catch (TaskCanceledException e) when (!cancellationToken.IsCancellationRequested)
        {
            // HttpClient.Timeout elapsed.
            throw new AnimeThemesApiException($"AnimeThemes API ({_endpoint}) timed out", isTransient: true, e);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var status = response.StatusCode;
                var transient = status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)status >= 500;
                throw new AnimeThemesApiException(
                    $"AnimeThemes API ({_endpoint}) answered HTTP {(int)status} ({response.ReasonPhrase})",
                    transient);
            }

            GraphQlResponse<T>? body;
            try
            {
                body = await response.Content.ReadFromJsonAsync<GraphQlResponse<T>>(cancellationToken).ConfigureAwait(false);
            }
            catch (JsonException e)
            {
                throw new AnimeThemesApiException($"AnimeThemes API ({_endpoint}) sent an answer that is not the expected JSON: {e.Message}", isTransient: false, e);
            }

            if (body?.Errors is { Count: > 0 } errors)
            {
                throw new AnimeThemesApiException(
                    $"AnimeThemes API ({_endpoint}) refused the query: {string.Join("; ", errors.Select(e => e.Message))}",
                    isTransient: false);
            }

            return body?.Data ?? throw new AnimeThemesApiException($"AnimeThemes API ({_endpoint}) sent no data", isTransient: false);
        }
    }

    /// <summary>
    /// Spaces the lookups (not their retries) by at least <see cref="_minInterval"/>, so a large library stays within the rate limit.
    /// </summary>
    private async Task ThrottleAsync(CancellationToken cancellationToken)
    {
        await _throttle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var wait = _nextRequestAt - _timeProvider.GetUtcNow();
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, _timeProvider, cancellationToken).ConfigureAwait(false);
            }

            _nextRequestAt = _timeProvider.GetUtcNow() + _minInterval;
        }
        finally
        {
            _throttle.Release();
        }
    }

    private static List<int> AniDbIds(GqlAnime anime)
        => (anime.Resources ?? []).Where(r => r.Site == Sites.ANIDB).Select(r => r.ExternalId).OfType<int>().ToList();

    private static Anime ToAnime(GqlAnime anime)
    {
        var resources = (anime.Resources ?? [])
            .Where(r => r.ExternalId.HasValue && !string.IsNullOrEmpty(r.Site))
            .Select(r => new Resource(r.Id, r.ExternalId!.Value, r.Site!))
            .ToList();

        // Insert songs ("IN") and unknown types are neither OPs nor EDs: this plugin only fetches OPs and EDs.
        var themes = (anime.Themes ?? [])
            .Select(t => (Theme: t, Type: ToThemeType(t.Type)))
            .Where(t => t.Type.HasValue)
            .Select(t => new AnimeTheme(
                t.Theme.Id,
                t.Type,
                t.Theme.Sequence,
                t.Theme.Group?.Name,
                t.Theme.Slug,
                new Collection<AnimeThemeEntry>((t.Theme.Entries ?? []).Select(ToEntry).ToList())))
            .ToList();

        var seriesSlugs = (anime.Series?.Nodes ?? [])
            .Select(s => s.Slug)
            .OfType<string>()
            .ToList();

        return new Anime(
            anime.Id,
            anime.Title?.Romaji ?? anime.Slug ?? string.Empty,
            anime.Slug ?? string.Empty,
            anime.Year,
            new Collection<Resource>(resources),
            new Collection<AnimeTheme>(themes),
            anime.Format,
            seriesSlugs.AsReadOnly());
    }

    private static AnimeThemeEntry ToEntry(GqlEntry entry)
    {
        var videos = (entry.Videos?.Nodes ?? [])
            .Where(v => !string.IsNullOrEmpty(v.Link) && !string.IsNullOrEmpty(v.Filename))
            .Select(v => new Video(
                v.Id,
                v.Basename ?? v.Filename!,
                v.Filename!,
                Enum.TryParse<VideoSource>(v.Source, ignoreCase: true, out var source) ? source : null,
                ToOverlap(v.Overlap),
                v.Link!,
                v.Nc,
                ToAudio(v.Audio)))
            .ToList();

        return new AnimeThemeEntry(entry.Id, entry.Version, entry.Episodes, entry.Nsfw, entry.Spoiler, new Collection<Video>(videos));
    }

    private static Audio? ToAudio(GqlAudio? audio)
    {
        if (audio is null || string.IsNullOrEmpty(audio.Link) || string.IsNullOrEmpty(audio.Filename))
        {
            return null;
        }

        return new Audio(audio.Id, audio.Path ?? string.Empty, audio.Filename, audio.MimeType ?? string.Empty, audio.Link);
    }

    private static ThemeType? ToThemeType(string? type) => type switch
    {
        "OP" => ThemeType.OP,
        "ED" => ThemeType.ED,
        _ => null
    };

    // An unknown value counts as the worst overlap, so "ignore overlapping themes" stays on the safe side.
    private static OverlapType ToOverlap(string? overlap) => overlap switch
    {
        "NONE" => OverlapType.None,
        "TRANS" => OverlapType.Transition,
        _ => OverlapType.Over
    };
}
