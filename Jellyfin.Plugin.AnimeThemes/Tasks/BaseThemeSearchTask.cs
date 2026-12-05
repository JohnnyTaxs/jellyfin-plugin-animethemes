using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.AnimeThemes.Configuration;
using Jellyfin.Plugin.AnimeThemes.Exceptions;
using Jellyfin.Plugin.AnimeThemes.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AnimeThemes.Tasks;

/// <summary>
/// Base class for search tasks.
/// </summary>
public abstract class BaseThemeSearchTask
{
    private const int ChunkSize = 50;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);
    private readonly ILogger _logger;
    private readonly AnimeThemesDownloader _downloader;
    private readonly ILibraryManager _libraryManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="BaseThemeSearchTask"/> class.
    /// </summary>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="downloader">Downloader.</param>
    /// <param name="userManager">Use manager.</param>
    /// <param name="logger">Logger.</param>
    protected BaseThemeSearchTask(ILibraryManager libraryManager, AnimeThemesDownloader downloader, IUserManager userManager, ILogger logger)
    {
        _libraryManager = libraryManager;
        _downloader = downloader;
        _logger = logger;
    }

    /// <summary>
    /// Processes all relevant items and calls a callback function.
    /// </summary>
    /// <param name="progress">Progress indicator.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that runs until the process is done.</returns>
    protected async Task FindAndProcessAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting theme search");
        var configuration = Plugin.Instance!.Configuration;
        List<BaseItem> applicable;
        try
        {
            applicable = GetApplicableItems(configuration);
        }
        catch (ArgumentException e)
        {
            _logger.LogError(e, "Invalid library include/exclude regular expression in the plugin configuration -- aborting");
            return;
        }

        if (applicable.Count == 0)
        {
            _logger.LogInformation("No applicable items found -- aborting");
            return;
        }

        // @formatter:off
        var items = _libraryManager.GetItemList(
            new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.Series, BaseItemKind.Movie],
                IsVirtualItem = false,
                Recursive = true,
            },
            applicable);
        // @formatter:on

        // Get the anime objects in chunks
        var withoutAniDb = items.Where(it => !_downloader.HasAniDbId(it)).ToList();
        if (withoutAniDb.Count > 0)
        {
            _logger.LogInformation(
                "Skipping {Count} of {Total} items without an AniDB id (the AniDB plugin provides it): {Names}",
                withoutAniDb.Count,
                items.Count,
                withoutAniDb.Select(it => it.Name).Take(20));
        }

        var toUpdate = items.Where(it => _downloader.ShouldUpdate(it, configuration)).ToList();
        var satisfied = items.Count - withoutAniDb.Count - toUpdate.Count;
        if (satisfied > 0)
        {
            _logger.LogInformation("Skipping {Count} items that already have themes (\"Enforce conformity\" re-checks them)", satisfied);
        }

        var libraryAniDbIds = items.Select(_downloader.GetAniDbId).OfType<int>().ToHashSet();
        var itemsWithAnime = new List<ItemWithAnime>();
        var chunks = toUpdate
            .Chunk(ChunkSize)
            .ToList();
        var lookedUp = new List<BaseItem>();
        for (var index = 0; index < chunks.Count; index++)
        {
            var chunk = chunks[index];
            try
            {
                await foreach (var itemWithAnime in _downloader.ResolveItems(chunk, configuration, cancellationToken, libraryAniDbIds).ConfigureAwait(false))
                {
                    itemsWithAnime.Add(itemWithAnime);
                }

                lookedUp.AddRange(chunk);
            }
            catch (AnimeThemesApiException e)
            {
                // Every chunk sends the same query to the same API: when one fails after the retries, the others
                // would too. One line per run, no stack trace, so a long outage does not flood the log.
                var skipped = chunks.Skip(index).Sum(c => c.Length);
                _logger.LogWarning(
                    "AnimeThemes lookup stopped: {Reason}. Skipped {Skipped} of {Total} items ({Chunks} of {TotalChunks} chunks); the next run will try again",
                    e.Message,
                    skipped,
                    chunks.Sum(c => c.Length),
                    chunks.Count - index,
                    chunks.Count);
                break;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Don't let one failing chunk abort the whole run.
                _logger.LogError(e, "Failed to look up a chunk of {Count} items -- skipping it", chunk.Length);
            }
        }

        var found = itemsWithAnime.Select(it => it.Item.Id).ToHashSet();
        var notFound = lookedUp.Where(it => !found.Contains(it.Id)).ToList();
        if (notFound.Count > 0)
        {
            _logger.LogInformation(
                "{Count} of {Total} items are not on AnimeThemes (no anime with their AniDB id): {Names}",
                notFound.Count,
                lookedUp.Count,
                notFound.Select(it => it.Name).Take(20));
        }

        var semaphore = new SemaphoreSlim(1, 1);
        int counter = 0;
        int count = itemsWithAnime.Count;
        var parallelism = Math.Clamp(configuration.DegreeOfParallelism, 1, 32);

        // Process in parallel
        await Parallel.ForEachAsync(itemsWithAnime, new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = parallelism }, async (item, ct) =>
        {
            try
            {
                await _downloader.HandleAsync(item.Item, item.Anime, configuration, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // A single broken item must not abort the remaining ones.
                _logger.LogError(e, "[{Id}] Failed to process {Name}", item.Item.Id, item.Item.Name);
            }

            await semaphore.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                counter++;
                progress.Report(counter / (double)count * 100);
            }
            finally
            {
                semaphore.Release();
            }
        }).ConfigureAwait(false);

        await ProcessSeasonsAsync(applicable, itemsWithAnime, configuration, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Ending theme search ({Count})", count);
    }

    /// <summary>
    /// Gives each season its own themes (option "Themes per season"), or removes them when the option is off and
    /// "Enforce conformity" is on.
    /// </summary>
    private async Task ProcessSeasonsAsync(List<BaseItem> applicable, List<ItemWithAnime> itemsWithAnime, PluginConfiguration configuration, CancellationToken cancellationToken)
    {
        if (!configuration.SeasonThemes && !configuration.ForceSync)
        {
            return;
        }

        // @formatter:off
        var seasons = _libraryManager.GetItemList(
            new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.Season],
                IsVirtualItem = false,
                Recursive = true,
            },
            applicable).OfType<Season>().Where(s => !string.IsNullOrEmpty(s.Path)).ToList();
        // @formatter:on

        if (!configuration.SeasonThemes)
        {
            var cleaned = 0;
            foreach (var season in seasons)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (await _downloader.RemoveManagedThemes(season, cancellationToken).ConfigureAwait(false))
                {
                    cleaned++;
                }
            }

            if (cleaned > 0)
            {
                _logger.LogInformation("Themes per season are off: removed the season themes of {Count} seasons", cleaned);
            }

            return;
        }

        var infos = seasons.Select(s => new SeasonInfo(
                s.Id,
                s.SeriesId,
                s.IndexNumber,
                s.TryGetProviderId("AniList", out var raw) && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null))
            .ToList();
        var withId = infos.Where(i => i.AniListId.HasValue).ToList();
        _logger.LogInformation("Themes per season: {Count} of {Total} seasons have an AniList id", withId.Count, infos.Count);

        Dictionary<int, Anime[]> animeByAniList;
        try
        {
            animeByAniList = await _downloader.FindByAniListIds(withId.Select(i => i.AniListId!.Value), cancellationToken).ConfigureAwait(false);
        }
        catch (AnimeThemesApiException e)
        {
            _logger.LogWarning("Themes per season skipped this run: {Reason}", e.Message);
            return;
        }

        var seriesOwnAnimeIds = itemsWithAnime
            .Where(it => it.Item is Series)
            .GroupBy(it => it.Item.Id)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlySet<int>)g.SelectMany(it => it.Anime.Where(a => a.AniDbId == _downloader.GetAniDbId(it.Item))).Select(a => a.Id).ToHashSet());

        var byId = seasons.ToDictionary(s => s.Id);
        var plan = SeasonThemePlanner.Plan(withId, animeByAniList, seriesOwnAnimeIds)
            .Where(p => _downloader.NeedsThemes(byId[p.SeasonId], configuration))
            .ToList();
        _logger.LogInformation("Themes per season: {Count} seasons get themes of their own", plan.Count);

        var parallelism = Math.Clamp(configuration.DegreeOfParallelism, 1, 32);
        await Parallel.ForEachAsync(plan, new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = parallelism }, async (entry, ct) =>
        {
            var season = byId[entry.SeasonId];
            try
            {
                await _downloader.HandleAsync(season, entry.Anime, configuration, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _logger.LogError(e, "[{Id}] Failed to process {Series} {Name}", season.Id, season.SeriesName, season.Name);
            }
        }).ConfigureAwait(false);
    }

    private List<BaseItem> GetApplicableItems(PluginConfiguration configuration)
    {
        var includeRegex = !string.IsNullOrWhiteSpace(configuration.IncludeLibraries)
            ? new Regex(configuration.IncludeLibraries, RegexOptions.IgnoreCase, RegexTimeout)
            : new Regex("^.*$", RegexOptions.IgnoreCase, RegexTimeout);

        var excludeRegex = !string.IsNullOrWhiteSpace(configuration.ExcludeLibraries)
            ? new Regex(configuration.ExcludeLibraries, RegexOptions.IgnoreCase, RegexTimeout)
            : null;

        var libraries = _libraryManager.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.CollectionFolder] });

        _logger.LogInformation("Considering the following libraries: {Libraries}", libraries.Select(it => it.Name));

        var matches = libraries.Where(item => includeRegex.IsMatch(item.Name)).ToList();

        _logger.LogInformation("Matching libraries (Included): {Libraries}", matches.Select(i => i.Name));

        if (excludeRegex != null)
        {
            matches = matches.Where(item => !excludeRegex.IsMatch(item.Name)).ToList();
            _logger.LogInformation("Matching libraries (Without Excluded): {Libraries}", matches.Select(i => i.Name));
        }
        else
        {
            _logger.LogInformation("No exclusion defined -- proceeding");
        }

        return matches;
    }
}
