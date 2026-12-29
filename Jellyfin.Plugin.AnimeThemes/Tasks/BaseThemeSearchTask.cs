using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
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
    /// <param name="logger">Logger.</param>
    protected BaseThemeSearchTask(ILibraryManager libraryManager, AnimeThemesDownloader downloader, ILogger logger)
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
    protected Task FindAndProcessAsync(IProgress<double> progress, CancellationToken cancellationToken)
        => FindAndProcessAsync(Plugin.Instance!.Configuration, progress, cancellationToken);

    /// <summary>
    /// Processes all relevant items with a configuration.
    /// </summary>
    /// <param name="configuration">The plugin configuration.</param>
    /// <param name="progress">Progress indicator.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that runs until the process is done.</returns>
    internal async Task FindAndProcessAsync(PluginConfiguration configuration, IProgress<double> progress, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting theme search");
        List<BaseItem> applicable;
        try
        {
            applicable = GetApplicableItems(configuration);
        }
        catch (Exception e) when (e is ArgumentException or RegexMatchTimeoutException)
        {
            _logger.LogError(e, "Invalid or too slow library include/exclude regular expression in the plugin configuration -- aborting");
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

        // Jellyfin reads no themes from a folder that holds several movies, and there each movie's cleanup would delete
        // the others' files.
        var libraryAniDbIds = items.Select(_downloader.GetAniDbId).OfType<int>().ToHashSet();
        // The folders of all of them, also of those skipped below: no season may use one.
        var itemFolders = items.Select(FolderOf).ToHashSet(StringComparer.Ordinal);
        var sharedFolder = items.Where(it => it.IsInMixedFolder).ToList();
        if (sharedFolder.Count > 0)
        {
            _logger.LogInformation(
                "Skipping {Count} items without a folder of their own: {Names}",
                sharedFolder.Count,
                sharedFolder.Select(it => it.Name).Take(20));
            items = items.Where(it => !it.IsInMixedFolder).ToList();
        }

        // The same for any two items that still end up in one folder. Versions of one movie have the same id: one of
        // them stands for all.
        items = WithOwnFolder(items, it => _downloader.GetAniDbId(it));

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

        var itemsWithAnime = new List<ItemWithAnime>();
        var chunks = toUpdate
            .Chunk(ChunkSize)
            .ToList();
        var lookedUp = new List<BaseItem>();
        var refusedChunks = 0;
        var apiUnavailable = false;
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
                // Every chunk sends the same query to the same API: when it is unavailable after the retries, the others
                // would fail too. One line, no stack trace, so a long outage does not flood the log. A refusal may
                // instead come from one item's data: the other chunks go on, unless a second one is refused.
                if (!e.IsTransient && ++refusedChunks < 2)
                {
                    _logger.LogWarning("AnimeThemes lookup of {Count} items failed: {Reason}. Going on with the others", chunk.Length, e.Message);
                    continue;
                }

                apiUnavailable = true;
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

        // With "Themes per season" the series and movies are the first half of the work.
        var share = configuration.SeasonThemes ? 50.0 : 100.0;

        // How it went for each item; one that failed is not in here, and its seasons lose nothing.
        var outcomes = new ConcurrentDictionary<Guid, ThemesOutcome>();

        // Process in parallel
        await Parallel.ForEachAsync(itemsWithAnime, new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = parallelism }, async (item, ct) =>
        {
            try
            {
                outcomes[item.Item.Id] = await _downloader.HandleAsync(item.Item, item.Anime, configuration, ct, item.IsComplete).ConfigureAwait(false);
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
                progress.Report(counter / (double)count * share);
            }
            finally
            {
                semaphore.Release();
            }
        }).ConfigureAwait(false);

        if (configuration.SeasonThemes && apiUnavailable)
        {
            _logger.LogInformation("Themes per season skipped this run: AnimeThemes is unavailable");
        }
        else
        {
            // Series that certainly have no themes to fall back on: not on AnimeThemes (or no AniDB id), and none of
            // somebody else's either.
            var seriesWithoutThemes = configuration.SeasonThemes
                ? withoutAniDb.Concat(notFound).OfType<Series>().Where(s => !_downloader.HasThemes(s)).Select(s => s.Id).ToHashSet()
                : [];
            await ProcessSeasonsAsync(applicable, itemsWithAnime, outcomes, seriesWithoutThemes, itemFolders, configuration, progress, cancellationToken).ConfigureAwait(false);
        }

        progress.Report(100);

        _logger.LogInformation("Ending theme search ({Count})", count);
    }

    /// <summary>
    /// Gives each season its own themes (option "Themes per season"), or removes them when the option is off and
    /// "Enforce conformity" is on.
    /// </summary>
    private async Task ProcessSeasonsAsync(List<BaseItem> applicable, List<ItemWithAnime> itemsWithAnime, ConcurrentDictionary<Guid, ThemesOutcome> outcomes, HashSet<Guid> seriesWithoutThemes, HashSet<string> itemFolders, PluginConfiguration configuration, IProgress<double> progress, CancellationToken cancellationToken)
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

        // A season in its series' folder, or whose folder is a link to it, would share the series' theme folder.
        seasons = WithOwnFolder(seasons.Where(s => !itemFolders.Contains(FolderOf(s)) && !itemFolders.Contains(LinkTargetOf(FolderOf(s)))).ToList(), GetAniListId);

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
                GetAniListId(s)))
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
                g => (IReadOnlySet<int>)g.SelectMany(it => it.Anime.Where(a => _downloader.GetAniDbId(it.Item) is { } id && a.HasAniDbId(id))).Select(a => a.Id).ToHashSet());

        var byId = seasons.ToDictionary(s => s.Id);
        if (configuration.ForceSync)
        {
            // Seasons whose ID was corrected to the series' own anime: the themes of the wrong one go, where the series
            // has its own to play instead and all of them arrived in this run.
            var seriesById = itemsWithAnime.Where(it => it.Item is Series).DistinctBy(it => it.Item.Id).ToDictionary(it => it.Item.Id, it => it.Item);
            foreach (var id in SeasonThemePlanner.PlayingTheSeriesThemes(withId, animeByAniList, seriesOwnAnimeIds))
            {
                if (outcomes.TryGetValue(byId[id].SeriesId, out var outcome))
                {
                    await _downloader.RemoveThemesReplacedBySeries(byId[id], seriesById[byId[id].SeriesId], outcome, configuration, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        var plan = SeasonThemePlanner.Plan(withId, animeByAniList, seriesOwnAnimeIds, seriesWithoutThemes)
            .Where(p => _downloader.NeedsThemes(byId[p.SeasonId], configuration))
            .ToList();
        _logger.LogInformation("Themes per season: {Count} seasons get themes of their own", plan.Count);

        var done = 0;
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

            progress.Report(50 + (Interlocked.Increment(ref done) / (double)plan.Count * 50));
        }).ConfigureAwait(false);
    }

    private static int? GetAniListId(Season season)
        => season.TryGetProviderId("AniList", out var raw) && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;

    private static string FolderOf(BaseItem item) => Path.TrimEndingDirectorySeparator(item.ContainingFolderPath ?? string.Empty);

    private static string LinkTargetOf(string folder)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Directory.ResolveLinkTarget(folder, returnFinalTarget: true)?.FullName ?? folder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return folder;
        }
    }

    /// <summary>
    /// Leaves one item per folder: each run writes and cleans a folder for one item only.
    /// </summary>
    /// <returns>The items alone in their folder, and the first of those that share both folder and external ID.</returns>
    private List<T> WithOwnFolder<T>(IReadOnlyList<T> items, Func<T, int?> getId)
        where T : BaseItem
    {
        var result = new List<T>();
        foreach (var group in items.GroupBy(FolderOf, StringComparer.Ordinal))
        {
            if (group.Select(getId).Distinct().Count() == 1)
            {
                result.Add(group.First());
            }
            else
            {
                _logger.LogInformation("Skipping {Names}: different items in one folder, {Folder}", group.Select(it => it.Name).Take(20), group.Key);
            }
        }

        return result;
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
