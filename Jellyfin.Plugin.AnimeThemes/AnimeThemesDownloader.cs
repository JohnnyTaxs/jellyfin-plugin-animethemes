using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.AnimeThemes.Configuration;
using Jellyfin.Plugin.AnimeThemes.Exceptions;
using Jellyfin.Plugin.AnimeThemes.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;
using MediaType = Jellyfin.Plugin.AnimeThemes.Models.MediaType;
using Video = Jellyfin.Plugin.AnimeThemes.Models.Video;

namespace Jellyfin.Plugin.AnimeThemes;

/// <summary>
/// Class that is responsible for downloading themes.
/// </summary>
public class AnimeThemesDownloader : IDisposable
{
    /// <summary>
    /// Name of the HTTP client used for downloading media files.
    /// </summary>
    internal const string DownloadClientName = "AnimeThemesDownload";

    private const string ThemeMusicDirectory = "theme-music";
    private const string ThemeVideoDirectory = "backdrops";

    // A theme being copied into its folder: hidden, and with an extension Jellyfin does not read.
    private const string StagedFilePrefix = ".animethemes-";
    private const string StagedFileExtension = ".tmp";

    // Time limit of one theme, from the request to the converted file. The HTTP client's own timeout ends when the
    // response headers arrive, so a CDN that stops sending the body would block the task for ever.
    private static readonly TimeSpan _defaultDownloadTimeout = TimeSpan.FromMinutes(30);

    private static readonly TimeSpan _registrationTimeout = TimeSpan.FromMinutes(2);

    // Matches the naming scheme of files written by this plugin: "<name>__<volume>.<ext>", the volume from 0 to 100.
    private static readonly Regex _managedFileRegex = new(@"__([0-9]|[1-9][0-9]|100)\.(mp3|webm)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private readonly HttpClient _client;
    private readonly AnimeThemesApi _api;
    private readonly ILogger<AnimeThemesDownloader> _logger;
    private readonly IMediaEncoder _mediaEncoder;
    private readonly Func<Guid, BaseItem?> _loadItem;
    private readonly Func<BaseItem, CancellationToken, Task> _refreshThemes;
    private readonly TimeSpan _downloadTimeout;

    /// <summary>
    /// Initializes a new instance of the <see cref="AnimeThemesDownloader"/> class.
    /// </summary>
    /// <param name="mediaEncoder">Media Encoder to convert OGG files.</param>
    /// <param name="clientFactory">Client factory.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="libraryManager">Library manager, to reload an item before its themes are registered.</param>
    /// <param name="fileSystem">File system, for the directory service of the themes' refresh.</param>
    public AnimeThemesDownloader(IMediaEncoder mediaEncoder, IHttpClientFactory clientFactory, ILogger<AnimeThemesDownloader> logger, ILibraryManager libraryManager, IFileSystem fileSystem)
        : this(
            mediaEncoder,
            clientFactory,
            logger,
            id => libraryManager.GetItemById(id),
            (item, ct) => item.RefreshMetadata(
                new MetadataRefreshOptions(new DirectoryService(fileSystem))
                {
                    // Only the item's extras (theme-music, backdrops) are re-read; no metadata provider, no image runs.
                    MetadataRefreshMode = MetadataRefreshMode.None,
                    ImageRefreshMode = MetadataRefreshMode.None,
                },
                ct))
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AnimeThemesDownloader"/> class.
    /// </summary>
    /// <param name="mediaEncoder">Media Encoder to convert OGG files.</param>
    /// <param name="clientFactory">Client factory.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="loadItem">Loads the current state of an item from the library.</param>
    /// <param name="refreshThemes">Makes Jellyfin re-read an item's theme files and save the item.</param>
    /// <param name="downloadTimeout">Time limit of one theme; 30 minutes when <c>null</c>.</param>
    internal AnimeThemesDownloader(IMediaEncoder mediaEncoder, IHttpClientFactory clientFactory, ILogger<AnimeThemesDownloader> logger, Func<Guid, BaseItem?> loadItem, Func<BaseItem, CancellationToken, Task> refreshThemes, TimeSpan? downloadTimeout = null)
    {
        _mediaEncoder = mediaEncoder;
        _logger = logger;
        _client = clientFactory.CreateClient(DownloadClientName);
        _api = new AnimeThemesApi(clientFactory, logger);
        _loadItem = loadItem;
        _refreshThemes = refreshThemes;
        _downloadTimeout = downloadTimeout ?? _defaultDownloadTimeout;
    }

    /// <summary>
    /// Checks if this item should be processed.
    /// </summary>
    /// <param name="item">Item to check.</param>
    /// <param name="configuration">Plugin configuration.</param>
    /// <returns>Whether item should be processed.</returns>
    public bool ShouldUpdate(BaseItem item, PluginConfiguration configuration)
    {
        return TryGetAniDbId(item, out _) && (configuration.ForceSync || !IsSatisfied(item, configuration));
    }

    /// <summary>
    /// Checks if this item is a series or movie with an AniDB ID, the only kind the plugin can look up.
    /// </summary>
    /// <param name="item">Item to check.</param>
    /// <returns>Whether the item has an AniDB ID.</returns>
    public bool HasAniDbId(BaseItem item) => TryGetAniDbId(item, out _);

    /// <summary>
    /// Checks if an item lacks themes, or the configuration asks to re-check every item.
    /// </summary>
    /// <param name="item">Item to check.</param>
    /// <param name="configuration">Plugin configuration.</param>
    /// <returns>Whether the item should be processed.</returns>
    public bool NeedsThemes(BaseItem item, PluginConfiguration configuration)
        => configuration.ForceSync || !IsSatisfied(item, configuration);

    /// <summary>
    /// Checks if Jellyfin knows any theme song or theme video of an item, whoever made it.
    /// </summary>
    /// <param name="item">The item, such as a series.</param>
    /// <returns>Whether the item has a theme.</returns>
    public bool HasThemes(BaseItem item) => item.GetThemeSongs().Count > 0 || item.GetThemeVideos().Count > 0;

    /// <summary>
    /// Removes the theme files this plugin wrote into an item's folder, and nothing else.
    /// </summary>
    /// <param name="item">The item, such as a season.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Whether a file was removed.</returns>
    public async ValueTask<bool> RemoveManagedThemes(BaseItem item, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var removed = CleanDirectory(item, MediaType.Audio, []) | CleanDirectory(item, MediaType.Video, []);
        if (removed)
        {
            await RegisterThemesAsync(item).ConfigureAwait(false);
        }

        return removed;
    }

    /// <summary>
    /// Removes a season's managed themes that the series' own replace: per media type, only when the series' run was
    /// complete and it has a theme file of that type to play instead; a type switched off goes when the other one is
    /// there, or off too.
    /// </summary>
    /// <param name="season">The season, whose anime is the series' own.</param>
    /// <param name="series">Its series, already processed in this run.</param>
    /// <param name="outcome">How the series' run went.</param>
    /// <param name="configuration">Plugin configuration.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Whether a file was removed.</returns>
    public async ValueTask<bool> RemoveThemesReplacedBySeries(BaseItem season, BaseItem series, ThemesOutcome outcome, PluginConfiguration configuration, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsLink(season.ContainingFolderPath))
        {
            // It may lead to the very files the series plays.
            _logger.LogInformation("[{Id}] {Path} is a link: nothing is removed there", season.Id, season.ContainingFolderPath);
            return false;
        }

        var removed = false;
        var hasAudio = outcome.AudioComplete && HasThemeFile(series, MediaType.Audio);
        var hasVideo = outcome.VideoComplete && HasThemeFile(series, MediaType.Video);
        var audioOff = configuration.AudioSettings.FetchType == FetchType.None;
        var videoOff = configuration.VideoSettings.FetchType == FetchType.None;

        // A type that is on is replaced by its own kind only: an old file of the type switched off is no replacement.
        if (audioOff ? hasVideo || (videoOff && outcome.AudioComplete) : hasAudio)
        {
            removed |= CleanDirectory(season, MediaType.Audio, []);
        }

        if (videoOff ? hasAudio || (audioOff && outcome.VideoComplete) : hasVideo)
        {
            removed |= CleanDirectory(season, MediaType.Video, []);
        }

        if (removed)
        {
            await RegisterThemesAsync(season).ConfigureAwait(false);
        }

        return removed;
    }

    // Links do not count: they may lead to the very files about to be deleted.
    private static bool HasThemeFile(BaseItem item, MediaType type)
    {
        var directory = new DirectoryInfo(Path.Combine(item.ContainingFolderPath, type == MediaType.Audio ? ThemeMusicDirectory : ThemeVideoDirectory));
        try
        {
            return directory.Exists && directory.LinkTarget is null
                && directory.EnumerateFiles(type == MediaType.Audio ? "*.mp3" : "*.webm").Any(f => f.LinkTarget is null && IsMediaFile(f.FullName));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Checks the first bytes of a file: MP3 and WebM, all this plugin writes, and the formats a user may put there.
    /// </summary>
    /// <returns>Whether it looks like a media file; not when it is empty or cannot be read.</returns>
    private static bool IsMediaFile(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var buffer = new byte[8];
            ReadOnlySpan<byte> start = buffer.AsSpan(0, stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false));
            return start.StartsWith("ID3"u8)
                || (start.Length > 1 && start[0] == 0xFF && (start[1] & 0xE0) == 0xE0) // MPEG audio without a tag
                || start.StartsWith((ReadOnlySpan<byte>)[0x1A, 0x45, 0xDF, 0xA3]) // WebM, Matroska
                || start.StartsWith("OggS"u8)
                || (start.Length == 8 && start[4..].SequenceEqual("ftyp"u8)); // MP4
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Finds anime with their themes by AniList IDs, in batches the API accepts.
    /// </summary>
    /// <param name="aniListIds">The AniList IDs.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The anime found for each ID.</returns>
    public async ValueTask<Dictionary<int, Anime[]>> FindByAniListIds(IEnumerable<int> aniListIds, CancellationToken cancellationToken)
    {
        var result = new Dictionary<int, Anime[]>();
        foreach (var chunk in aniListIds.Distinct().Chunk(AnimeThemesApi.MaxIdsPerRequest))
        {
            foreach (var (id, anime) in await _api.FindByExternalId(Sites.ANILIST, chunk, cancellationToken).ConfigureAwait(false))
            {
                result[id] = anime;
            }
        }

        return result;
    }

    /// <summary>
    /// Gets the AniDB ID of a series or movie.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <returns>The AniDB ID, or <c>null</c>.</returns>
    public int? GetAniDbId(BaseItem item) => TryGetAniDbId(item, out var id) ? id : null;

    /// <summary>
    /// Resolves a list of BaseItems to a list of BaseItems with their corresponding anime object.
    /// </summary>
    /// <param name="items">Chunk of items.</param>
    /// <param name="configuration">Plugin configuration to do some pre-filtering.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="libraryAniDbIds">AniDB IDs of all the library's items, so related anime that are items of their own are not added twice.</param>
    /// <returns>A filtered list of items to be processed with their corresponding anime.</returns>
    public async IAsyncEnumerable<ItemWithAnime> ResolveItems(BaseItem[] items, PluginConfiguration configuration, [EnumeratorCancellation] CancellationToken cancellationToken, IReadOnlySet<int>? libraryAniDbIds = null)
    {
        var itemsByAniDb = items.GroupBy(it =>
        {
            if (TryGetAniDbId(it, out var id))
            {
                return id;
            }

            return -1;
        }).ToDictionary((it) => it.Key, (it) => it.ToList());

        var animeByAniDb = await _api.FindByAniDbId(itemsByAniDb.Keys.Where(it => it != -1), cancellationToken).ConfigureAwait(false);

        var incomplete = new HashSet<int>();
        var related = configuration.RelatedAnime == RelatedAnimeMode.None
            ? []
            : await FindRelatedAnime(animeByAniDb, itemsByAniDb, configuration.RelatedAnime, libraryAniDbIds ?? itemsByAniDb.Keys.ToHashSet(), incomplete, cancellationToken).ConfigureAwait(false);

        foreach (var entry in animeByAniDb)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (entry.Value.Length == 0)
            {
                continue;
            }

            var extra = related.GetValueOrDefault(entry.Key) ?? [];
            foreach (var item in itemsByAniDb[entry.Key])
            {
                // Later seasons belong to a series; a movie keeps only its own anime.
                var isSeries = item.GetBaseItemKind() == BaseItemKind.Series;
                var anime = extra.Length > 0 && isSeries ? [.. entry.Value, .. extra] : entry.Value;
                yield return new ItemWithAnime(item, new ReadOnlyCollection<Anime>(anime), IsComplete: !(isSeries && incomplete.Contains(entry.Key)));
            }
        }
    }

    /// <summary>
    /// Finds the later seasons of the series among the anime found.
    /// </summary>
    /// <remarks>
    /// <paramref name="incomplete"/> collects the series whose later seasons were not all answered, by an error or by an
    /// answer with something missing: that says nothing about those seasons, so their files must stay.
    /// </remarks>
    /// <returns>The related anime by the series' AniDB ID.</returns>
    private async Task<Dictionary<int, Anime[]>> FindRelatedAnime(
        Dictionary<int, Anime[]> animeByAniDb,
        Dictionary<int, List<BaseItem>> itemsByAniDb,
        RelatedAnimeMode mode,
        IReadOnlySet<int> libraryAniDbIds,
        HashSet<int> incomplete,
        CancellationToken cancellationToken)
    {
        var mains = animeByAniDb
            .Where(e => e.Value.Length > 0 && itemsByAniDb[e.Key].Any(it => it.GetBaseItemKind() == BaseItemKind.Series))
            .ToList();
        var slugs = mains.SelectMany(e => e.Value).SelectMany(a => a.SeriesSlugs ?? []).Distinct(StringComparer.Ordinal).ToList();
        if (slugs.Count == 0)
        {
            return [];
        }

        try
        {
            var members = await _api.FindSeriesMembers(slugs, cancellationToken).ConfigureAwait(false);

            var picks = new Dictionary<int, SeriesMember[]>();
            foreach (var (aniDbId, anime) in mains)
            {
                if (anime.SelectMany(a => a.SeriesSlugs ?? []).Any(slug => members.GetValueOrDefault(slug) is not { Length: > 0 }))
                {
                    incomplete.Add(aniDbId);
                }

                var ownIds = anime.Select(a => a.Id).ToHashSet();
                picks[aniDbId] = anime
                    .SelectMany(a => RelatedAnimeSelector.Select(
                        a,
                        (a.SeriesSlugs ?? []).SelectMany(slug => members.GetValueOrDefault(slug) ?? []).Where(m => !ownIds.Contains(m.Id)),
                        mode,
                        libraryAniDbIds))
                    .DistinctBy(m => m.Id)
                    .ToArray();
            }

            var siblingAniDbIds = picks.Values.SelectMany(p => p).Select(m => m.AniDbId!.Value).Distinct().ToList();
            var siblings = new Dictionary<int, Anime[]>();
            foreach (var chunk in siblingAniDbIds.Chunk(AnimeThemesApi.MaxIdsPerRequest))
            {
                foreach (var (id, anime) in await _api.FindByAniDbId(chunk, cancellationToken).ConfigureAwait(false))
                {
                    siblings[id] = anime;
                }
            }

            var result = new Dictionary<int, Anime[]>();
            foreach (var (aniDbId, selected) in picks)
            {
                var anime = selected
                    .SelectMany(m => (siblings.GetValueOrDefault(m.AniDbId!.Value) ?? []).Where(a => a.Id == m.Id))
                    .ToArray();
                if (anime.Length < selected.Length)
                {
                    incomplete.Add(aniDbId);
                }

                if (anime.Length > 0)
                {
                    result[aniDbId] = anime;
                    _logger.LogInformation("AniDB {AniDbId}: adding the themes of {Count} related anime: {Names}", aniDbId, anime.Length, anime.Select(a => a.Name));
                }
            }

            return result;
        }
        catch (AnimeThemesApiException e)
        {
            // The items still get the themes of their own anime, and keep the files they have.
            _logger.LogWarning("Related seasons skipped for {Count} items, their existing themes stay: {Reason}", mains.Count, e.Message);
            incomplete.UnionWith(mains.Where(m => m.Value.Any(a => a.SeriesSlugs is { Count: > 0 })).Select(m => m.Key));
            return [];
        }
    }

    /// <summary>
    /// Processes an item, downloading its theme if applicable.
    /// </summary>
    /// <param name="item">The DB item to process.</param>
    /// <param name="anime">The anime objects belonging to the item.</param>
    /// <param name="configuration">Configuration of the plugin.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="isComplete">Whether every lookup for the item succeeded; when not, no existing theme is removed.</param>
    /// <returns>Which media types are complete, for what depends on them (the series' seasons).</returns>
    public async ValueTask<ThemesOutcome> HandleAsync(BaseItem item, IReadOnlyCollection<Anime> anime, PluginConfiguration configuration, CancellationToken cancellationToken, bool isComplete = true)
    {
        _logger.LogInformation("[{Id}] Attempting to filter theme songs for: {Name} (AniDB={AniId})", item.Id, item.Name, anime.Select(it => it.AniDbId).FirstOrDefault());

        bool isMovie = item.GetBaseItemKind() == BaseItemKind.Movie;
        var collectionTypeConfig = isMovie ? configuration.MovieSettings : new CollectionTypeConfiguration { AudioSettings = configuration.AudioSettings, VideoSettings = configuration.VideoSettings };

        var changed = new StrongBox<bool>();
        ThemesOutcome outcome;
        try
        {
            var videos = await ProcessMediaType(MediaType.Video, anime, item, configuration.ForceSync, collectionTypeConfig, changed, cancellationToken).ConfigureAwait(false);
            var audios = await ProcessMediaType(MediaType.Audio, anime, item, configuration.ForceSync, collectionTypeConfig, changed, cancellationToken).ConfigureAwait(false);

            var isCertain = IsCertain(anime, isComplete);
            outcome = new ThemesOutcome(audios is not null && isCertain, videos is not null && isCertain);

            // Clean up only after all the downloads: a failed one must never leave an item without the themes it had
            // (an old version whose replacement failed, or videos when only audio is wanted now and its download fails).
            if (configuration.ForceSync)
            {
                changed.Value |= CleanUp(MediaType.Video, videos, CanDrop(audios, collectionTypeConfig.AudioSettings), collectionTypeConfig.VideoSettings, item, isCertain);
                changed.Value |= CleanUp(MediaType.Audio, audios, CanDrop(videos, collectionTypeConfig.VideoSettings), collectionTypeConfig.AudioSettings, item, isCertain);
            }
        }
        finally
        {
            // Also after a cancellation: the next run finds the files in place and would not register them.
            if (changed.Value)
            {
                _logger.LogInformation("[{Id}] Saving metadata", item.Id);
                await RegisterThemesAsync(item).ConfigureAwait(false);
            }
        }

        if (!changed.Value)
        {
            _logger.LogInformation("[{Id}] Finished without changes", item.Id);
        }

        return outcome;
    }

    // An anime without any theme is more likely a gap in the answer than all its themes withdrawn.
    private static bool IsCertain(IReadOnlyCollection<Anime> anime, bool isComplete)
        => isComplete && anime.All(a => a.Themes is { Count: > 0 });

    // A media type switched off is removed when the other one is off too, or is really there to take its place.
    private static bool CanDrop(string[]? otherType, MediaTypeConfiguration otherSettings)
        => otherSettings.FetchType == FetchType.None || otherType is { Length: > 0 };

    /// <summary>
    /// Removes the obsolete files of one media type, when nothing about them is in doubt.
    /// </summary>
    private bool CleanUp(MediaType type, string[]? wanted, bool canDrop, MediaTypeConfiguration settings, BaseItem item, bool isCertain)
    {
        if (settings.FetchType == FetchType.None)
        {
            return canDrop && CleanDirectory(item, type, []);
        }

        if (wanted is null)
        {
            _logger.LogWarning("[{Id}] {Type}: not every theme wanted is there, keeping the existing theme files until they all are", item.Id, type);
            return false;
        }

        if (!isCertain)
        {
            _logger.LogInformation("[{Id}] {Type}: the answer may be incomplete, keeping the existing theme files", item.Id, type);
            return false;
        }

        return CleanDirectory(item, type, wanted);
    }

    /// <summary>
    /// Makes Jellyfin pick up the theme files written for an item.
    /// </summary>
    /// <remarks>
    /// The item was loaded when the run started, possibly an hour ago, and Jellyfin saves the whole instance it refreshes:
    /// refreshing that copy wrote back metadata another refresh had replaced in the meantime (2026-12-05: AnimeMultiSource
    /// had removed HTML from 22 overviews at 14:01, this task saved the old copies at 14:11). So the item is reloaded right
    /// before, and only its extras are re-read: no metadata provider and no image refresh runs.
    /// </remarks>
    private async Task RegisterThemesAsync(BaseItem item)
    {
        // Not the run's token: the files have changed already, and the next run would find nothing left to register.
        using var limit = new CancellationTokenSource(_registrationTimeout);
        try
        {
            var current = _loadItem(item.Id);
            if (current is null)
            {
                _logger.LogInformation("[{Id}] No longer in the library; its themes are picked up at the next scan", item.Id);
                return;
            }

            await _refreshThemes(current, limit.Token).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // The files are in place; Jellyfin picks them up at its next scan.
            _logger.LogWarning("[{Id}] Metadata refresh failed: {Message}", item.Id, e.Message);
        }
    }

    /// <summary>
    /// Downloads the themes of one media type; nothing is removed here.
    /// </summary>
    /// <returns>The names of the files the configuration asks for, or <c>null</c> when one of them is not there for certain.</returns>
    private async ValueTask<string[]?> ProcessMediaType(MediaType type, IReadOnlyCollection<Anime> anime, BaseItem item, bool forceSync, CollectionTypeConfiguration configuration, StrongBox<bool> changed, CancellationToken cancellationToken)
    {
        var settings = type == MediaType.Audio ? configuration.AudioSettings : configuration.VideoSettings;
        if (settings.FetchType == FetchType.None && !forceSync)
        {
            return [];
        }

        var available = anime.Sum(a => (a.Themes ?? []).Count);
        // The item's own anime come first, the related ones (later seasons) after: with "Single theme" a later
        // season only fills in when the item's own anime has no theme that passes the filters. OrderBy is stable,
        // so equally rated themes keep AnimeThemes' order (OP1 before ED1).
        // GetBestThemes leaves out what has no audio before anything is picked: such a video must not hide another one.
        var ownAniDbId = GetAniDbId(item);
        List<FlattenedTheme> Rated(bool allowTransitions) => anime
            .SelectMany(it => GetBestThemes(type, it, settings, allowTransitions).Select(theme => (Own: ownAniDbId is { } id && it.HasAniDbId(id), Theme: theme)))
            .OrderBy(it => it.Own ? 0 : 1)
            .ThenBy(it => Rate(it.Theme))
            .Select(it => it.Theme)
            .ToList();

        var rated = Rated(allowTransitions: false);

        // Some anime have only versions that fade into the episode (TRANS): with "Ignore overlapping" the item would
        // get no theme at all (The Iceblade Sorcerer Shall Rule the World, 2026-12-05). When asked, those fill in, but
        // only for an item left without any theme; versions with the episode over the theme (OVER) never do.
        if (rated.Count == 0 && settings.IgnoreOverlapping && settings.TransitionsAsFallback)
        {
            rated = Rated(allowTransitions: true);
            if (rated.Count > 0)
            {
                _logger.LogInformation("[{Id}] {Type}: no theme without overlap, using the ones that fade into the episode", item.Id, type);
            }
        }

        // One file per theme (its best video, the first version on a tie), or one per version of the theme when
        // asked for. The version only breaks ties inside a theme, never between themes.
        var byTheme = rated.GroupBy(it => it.Theme.Id).Select(g => g.OrderBy(Rate).ThenBy(it => it.Entry.Version ?? 1).ToList());
        var distinctThemes = settings.AllVersions
            ? byTheme.SelectMany(g => g).DistinctBy(it => it.Entry.Id)
            : byTheme.Select(g => g[0]);

        // Pick themes according to fetch type
        var requiredThemes = PickThemes(settings.FetchType, distinctThemes);

        // Turn them into downloadable links
        var links = ExtractLinks(type, requiredThemes, settings).ToArray();

        if (links.Length == 0 && settings.FetchType != FetchType.None)
        {
            if (available == 0)
            {
                _logger.LogInformation("[{Id}] {Type}: AnimeThemes has no themes for this anime yet", item.Id, type);
            }
            else
            {
                _logger.LogInformation("[{Id}] {Type}: none of the {Count} themes on AnimeThemes matches the filters", item.Id, type, available);
            }
        }

        bool downloadFailed = false;
        foreach (var (url, relativePath) in links)
        {
            // Download if needed
            var result = await Download(type, url, item, relativePath, ClampVolume(settings.Volume), cancellationToken).ConfigureAwait(false);
            changed.Value |= result == DownloadResult.Downloaded;
            downloadFailed |= result == DownloadResult.Failed;
        }

        return downloadFailed ? null : links.Select(it => Path.GetFileName(it.Filepath)).ToArray();
    }

    private IEnumerable<FlattenedTheme> PickThemes(FetchType fetchType, IEnumerable<FlattenedTheme> themes)
    {
        switch (fetchType)
        {
            case FetchType.None:
                return [];
            case FetchType.Single:
                return themes.Take(1);
            case FetchType.All:
                return themes;
            default:
                throw new ArgumentOutOfRangeException($"Unknown fetch type: {fetchType}");
        }
    }

    private IEnumerable<(string Url, string Filepath)> ExtractLinks(MediaType type, IEnumerable<FlattenedTheme> themes, MediaTypeConfiguration settings)
    {
        bool isAudio = type == MediaType.Audio;

        var volume = ClampVolume(settings.Volume);

        // Versions of a theme often share one audio track: download each file once.
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var theme in themes)
        {
            if (isAudio && theme.Audio is null)
            {
                continue;
            }

            var link = isAudio ? theme.Audio!.Link : theme.Video.Link;

            // Never trust file names coming from the API to stay inside the target directory.
            var name = Path.GetFileName(isAudio ? theme.Audio!.Filename : theme.Video.Filename);
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var path = isAudio
                ? Path.Combine(ThemeMusicDirectory, string.Create(CultureInfo.InvariantCulture, $"{name}__{volume * 100:0}.mp3"))
                : Path.Combine(ThemeVideoDirectory, string.Create(CultureInfo.InvariantCulture, $"{name}__{volume * 100:0}.webm"));

            if (seen.Add(path))
            {
                yield return (link, path);
            }
        }
    }

    private bool CleanDirectory(BaseItem series, MediaType mediaType, IEnumerable<string> allowedNames)
    {
        var directory = mediaType == MediaType.Audio ? ThemeMusicDirectory : ThemeVideoDirectory;
        var searchPattern = mediaType == MediaType.Audio ? "*.mp3" : "*.webm";

        var path = Path.Combine(series.ContainingFolderPath, directory);
        string[] files;
        try
        {
            if (!Directory.Exists(path))
            {
                return false;
            }

            if (IsLink(path))
            {
                _logger.LogInformation("[{Id}] {Path} is a link: nothing is removed there", series.Id, path);
                return false;
            }

            RemoveStagedFiles(series, path);
            files = Directory.GetFiles(path, searchPattern);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("[{Id}] Cannot list {Path}: {Message}", series.Id, path, e.Message);
            return false;
        }

        var allowedNamesSet = allowedNames.ToHashSet(StringComparer.OrdinalIgnoreCase); // Some file systems ignore the case.
        var removed = false;

        foreach (var filepath in files)
        {
            var name = Path.GetFileName(filepath);

            // Only touch files created by this plugin, never the user's own files.
            if (!_managedFileRegex.IsMatch(name))
            {
                continue;
            }

            if (!allowedNamesSet.Contains(name))
            {
                _logger.LogInformation("[{Id}] Removing obsolete theme: {Theme}", series.Id, filepath);
                removed |= TryDeleteFile(series, filepath);
            }
        }

        if (removed)
        {
            RemoveIfEmpty(path);
        }

        return removed;
    }

    /// <summary>
    /// Removes the unfinished copies left by a run that was killed; a day old, so never one still being written.
    /// </summary>
    private void RemoveStagedFiles(BaseItem series, string directory)
    {
        foreach (var path in Directory.GetFiles(directory, StagedFilePrefix + "*" + StagedFileExtension))
        {
            if (File.GetLastWriteTimeUtc(path) < DateTime.UtcNow.AddDays(-1))
            {
                TryDeleteFile(series, path);
            }
        }
    }

    // An empty theme folder is not harmless: other theme plugins skip an item that has one.
    private void RemoveIfEmpty(string directory)
    {
        try
        {
            if (!IsLink(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
            {
                Directory.Delete(directory);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug("Cannot remove the empty folder {Path}: {Message}", directory, e.Message);
        }
    }

    private static bool IsLink(string path) => new FileInfo(path).LinkTarget is not null;

    private static void ThrowIfLink(string directory)
    {
        if (IsLink(directory))
        {
            throw new IOException($"{directory} is a link");
        }
    }

    private bool TryDeleteFile(BaseItem series, string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("[{Id}] Cannot delete {Path}: {Message}", series.Id, path, e.Message);
            return false;
        }
    }

    /// <summary>
    /// Looks at what already has a theme's name.
    /// </summary>
    /// <returns>
    /// <see cref="DownloadResult.Exists"/> for a media file; <see cref="DownloadResult.Failed"/> for what is kept but proves
    /// nothing, so that nothing is deleted in its favour; <c>null</c> when the theme is to be downloaded: there is no file,
    /// or an empty one, left by an interrupted copy.
    /// </returns>
    private DownloadResult? FindExisting(BaseItem item, string path)
    {
        var file = new FileInfo(path);
        if (file.LinkTarget is not null)
        {
            _logger.LogInformation("[{Id}] {Path} is a link: it stays, and no other theme is removed in its favour", item.Id, path);
            return DownloadResult.Failed;
        }

        if (!file.Exists || file.Length == 0)
        {
            return null;
        }

        // Files and folders written by older versions get the folder's permissions.
        AlignPermissions(item.ContainingFolderPath, path);
        if (IsMediaFile(path))
        {
            return DownloadResult.Exists;
        }

        _logger.LogWarning("[{Id}] {Path} cannot be read or is no media file; delete it to have it downloaded again", item.Id, path);
        return DownloadResult.Failed;
    }

    private static double ClampVolume(double volume) => double.IsNaN(volume) ? 1.0 : Math.Clamp(volume, 0.0, 1.0);

    private async ValueTask<DownloadResult> Download(MediaType type, string url, BaseItem item, string relativePath, double volume = 1.0, CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(item.ContainingFolderPath, relativePath);
        var directory = Path.GetDirectoryName(path)!;
        if (!Directory.Exists(item.ContainingFolderPath))
        {
            // Renamed or removed since the run started, or its share is gone: never create it again.
            _logger.LogWarning("[{Id}] {Folder} does not exist, skipping its themes", item.Id, item.ContainingFolderPath);
            return DownloadResult.Failed;
        }

        if (IsLink(directory))
        {
            // What is behind the link may belong to something else.
            _logger.LogWarning("[{Id}] {Path} is a link, themes are not written there", item.Id, directory);
            return DownloadResult.Failed;
        }

        if (FindExisting(item, path) is { } existing)
        {
            return existing;
        }

        var replacesEmptyFile = File.Exists(path);

        // A file with the final name counts as a valid theme on the next run, so it only gets that name once complete:
        // converted in the temp folder, copied next to its target (often another file system, where a move is a copy
        // that can stop half way), then renamed.
        var tempFile = Path.GetTempFileName();
        var tempOutput = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + Path.GetExtension(path));
        var staged = Path.Combine(directory, StagedFilePrefix + Guid.NewGuid().ToString("N") + StagedFileExtension);
        var createdDirectory = false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_downloadTimeout);
        try
        {
            _logger.LogInformation("[{Id}] Downloading {Url} to {Path}", item.Id, url, path);
            using (var response = await _client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                var downloadStream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
                await using (downloadStream.ConfigureAwait(false))
                {
                    var fileStream = new FileStream(tempFile, FileMode.Create, FileAccess.Write);
                    await using (fileStream.ConfigureAwait(false))
                    {
                        await downloadStream.CopyToAsync(fileStream, deadline.Token).ConfigureAwait(false);
                    }
                }
            }

            // Convert OGG
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,

                    // stdout is not redirected, so only stderr has to be consumed to avoid deadlocks.
                    RedirectStandardError = true,
                    FileName = _mediaEncoder.EncoderPath,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    ErrorDialog = false,
                    ArgumentList = { "-hide_banner", "-nostdin", "-y", "-i", tempFile }
                },
                EnableRaisingEvents = true
            };

            // Update arguments
            var arguments = process.StartInfo.ArgumentList;
            if (type == MediaType.Video)
            {
                // Copy video stream
                arguments.Add("-c:v");
                arguments.Add("copy");
            }

            if (volume < 0.01 && type == MediaType.Video)
            {
                // Mute videos when volume is low enough
                arguments.Add("-an");
            }
            else
            {
                arguments.Add("-filter:a");
                arguments.Add(string.Create(CultureInfo.InvariantCulture, $"volume={volume:0.00}"));
            }

            arguments.Add(tempOutput);

            process.Start();
            try
            {
                var error = await process.StandardError.ReadToEndAsync(deadline.Token).ConfigureAwait(false);
                await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);

                if (process.ExitCode != 0)
                {
                    var commandInfo = $"Command line: {process.StartInfo.FileName} {string.Join(" ", arguments)}";
                    throw new ConversionException(process.ExitCode, commandInfo + "\n" + error);
                }
            }
            finally
            {
                // Don't leave ffmpeg running when we get cancelled.
                if (!process.HasExited)
                {
                    process.Kill(true);
                }
            }

            if (!IsMediaFile(tempOutput))
            {
                // Published, it would never count as a theme.
                throw new InvalidDataException("The converted file is empty or no media file");
            }

            // Only the theme folder itself: when the item's folder disappeared meanwhile this fails instead of creating it.
            if (!Directory.Exists(item.ContainingFolderPath))
            {
                throw new DirectoryNotFoundException($"{item.ContainingFolderPath} no longer exists");
            }

            // The download may have taken long: look again before anything is written there.
            createdDirectory = !Directory.Exists(directory);
            Directory.CreateDirectory(directory);
            ThrowIfLink(directory);
            await CopyToDiskAsync(tempOutput, staged, deadline.Token).ConfigureAwait(false);

            // And again before the file gets its name, never to replace one.
            deadline.Token.ThrowIfCancellationRequested();
            ThrowIfLink(directory);

            var meanwhile = FindExisting(item, path);
            if (meanwhile is not null || (!replacesEmptyFile && File.Exists(path)))
            {
                // An empty file that was not there before may be one that somebody is just writing.
                _logger.LogInformation("[{Id}] {Path} was created meanwhile, keeping it", item.Id, path);
                return meanwhile ?? DownloadResult.Failed;
            }

            // With "overwrite: true" this is only ever a rename inside one folder, which cannot leave half a file. Without
            // it, .NET falls back to a hard link and then to a copy onto the final name when the rename fails.
            File.Move(staged, path, overwrite: true);
            AlignPermissions(item.ContainingFolderPath, path);
            _logger.LogInformation("[{Id}] Successfully downloaded theme: {Path}", item.Id, path);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("[{Id}] Download of {Url} gave up after {Timeout}", item.Id, url, _downloadTimeout);
            return DownloadResult.Failed;
        }
        catch (HttpRequestException e)
        {
            // Already retried by the resilience handler: a line is enough, the stack trace says nothing new.
            _logger.LogWarning("[{Id}] Download of {Url} failed: {Message}", item.Id, url, e.Message);
            return DownloadResult.Failed;
        }
        catch (Exception e)
        {
            _logger.LogError(e, "[{Id}] Download of {Url} to {Path} failed", item.Id, url, path);
            return DownloadResult.Failed;
        }
        finally
        {
            TryDeleteFile(item, tempFile);
            TryDeleteFile(item, tempOutput);
            if (Directory.Exists(directory))
            {
                TryDeleteFile(item, staged);
                if (createdDirectory)
                {
                    RemoveIfEmpty(directory);
                }
            }
        }

        return DownloadResult.Downloaded;
    }

    // Flushed to the disk before the caller renames it, so that a delayed write error (NFS, full disk) shows up here.
    private static async Task CopyToDiskAsync(string source, string target, CancellationToken cancellationToken)
    {
        var input = new FileStream(source, FileMode.Open, FileAccess.Read);
        await using (input.ConfigureAwait(false))
        {
            var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
            await using (output.ConfigureAwait(false))
            {
                await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                RandomAccess.FlushToDisk(output.SafeFileHandle);
            }
        }
    }

    /// <summary>
    /// Gives a theme folder the permissions of the item's folder, and a theme file the same without execute bits.
    /// </summary>
    /// <remarks>
    /// Jellyfin's container runs with umask 022, so a new theme-music or backdrops folder would be rwxr-xr-x even in a
    /// library whose folders are rwxrws--- for a shared group (the owner's NAS share): the group could not change or
    /// delete the themes. Only what this process owns can be changed; anything else is left alone. Links are left alone
    /// too: the mode would change on their target. Not on Windows.
    /// </remarks>
    /// <param name="itemFolder">The series', season's or movie's folder.</param>
    /// <param name="file">A theme file inside one of the item's theme folders.</param>
    internal void AlignPermissions(string itemFolder, string file)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            const UnixFileMode Permissions = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
            const UnixFileMode Execute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

            var parentMode = File.GetUnixFileMode(itemFolder);
            var folderMode = parentMode & (Permissions | UnixFileMode.SetGroup);
            var fileMode = parentMode & Permissions & ~Execute;

            SetMode(Path.GetDirectoryName(file)!, folderMode);
            SetMode(file, fileMode);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug("Cannot read the permissions of {Folder}: {Message}", itemFolder, e.Message);
        }
    }

    private void SetMode(string path, UnixFileMode mode)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            if (!IsLink(path) && File.GetUnixFileMode(path) != mode)
            {
                File.SetUnixFileMode(path, mode);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Owned by someone else (an older version, the user): not ours to change.
            _logger.LogDebug("Cannot set the permissions of {Path}: {Message}", path, e.Message);
        }
    }

    private bool IsSatisfied(BaseItem item, PluginConfiguration configuration)
    {
        var isMovie = item.GetBaseItemKind() == BaseItemKind.Movie;
        var audio = isMovie ? configuration.MovieSettings.AudioSettings : configuration.AudioSettings;
        var video = isMovie ? configuration.MovieSettings.VideoSettings : configuration.VideoSettings;
        var audioSatisfied = audio.FetchType == FetchType.None || item.GetThemeSongs().Count > 0;
        var videoSatisfied = video.FetchType == FetchType.None || item.GetThemeVideos().Count > 0;

        return audioSatisfied && videoSatisfied;
    }

    private bool TryGetAniDbId(BaseItem item, out int id)
    {
        id = -1;

        // Ignore non-series and already processed ones.
        if (item.GetBaseItemKind() != BaseItemKind.Series && item.GetBaseItemKind() != BaseItemKind.Movie)
        {
            return false;
        }

        if (item.TryGetProviderId("AniDB", out var idAsString)
            && int.TryParse(idAsString, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            && parsed > 0)
        {
            id = parsed;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Gets themes roughly sorted by relevance and filtered as needed.
    /// </summary>
    /// <param name="type">The media type wanted; for audio, videos without an audio file are left out.</param>
    /// <param name="anime">The anime in question.</param>
    /// <param name="settings">The configuration that sets the rules.</param>
    /// <param name="allowTransitions">Whether versions that fade into the episode pass "Ignore overlapping".</param>
    /// <returns>A filtered and sorted and flattened enumerable of themes.</returns>
    private IEnumerable<FlattenedTheme> GetBestThemes(MediaType type, Anime anime, MediaTypeConfiguration settings, bool allowTransitions)
    {
        return (anime.Themes ?? []).SelectMany(theme => theme.Entries.SelectMany(entry => entry.Videos.Select(video => Wrap(theme, entry, video))))
            .Where(it => type != MediaType.Audio || it.Audio is not null)
            .OrderBy(Rate)
            .Where(it => !settings.IgnoreOverlapping
                || it.Video.Overlap == OverlapType.None
                || (allowTransitions && it.Video.Overlap == OverlapType.Transition))
            .Where(it => !settings.IgnoreThemesWithCredits || it.Video.Creditless)
            .Where(it => !settings.IgnoreEDs || it.Theme.Type != ThemeType.ED)
            .Where(it => !settings.IgnoreOPs || it.Theme.Type != ThemeType.OP);
    }

    private FlattenedTheme Wrap(AnimeTheme theme, AnimeThemeEntry entry, Video video)
    {
        return new FlattenedTheme(theme, entry, video, video.Audio);
    }

    private double Rate(FlattenedTheme theme)
    {
        double score = 0;

        if (theme.Entry.Nsfw)
        {
            score += 10;
        }

        if (theme.Entry.Spoiler)
        {
            // Huge penalty for spoilers
            score += 50;
        }

        // Big penalties for overlap
        switch (theme.Video.Overlap)
        {
            case OverlapType.Over:
                score += 20;
                break;
            case OverlapType.Transition:
                score += 15;
                break;
        }

        // Small penalties for source
        switch (theme.Video.Source)
        {
            case VideoSource.LD:
            case VideoSource.VHS:
                score += 10;
                break;
            case VideoSource.WEB:
            case VideoSource.RAW:
                score += 5;
                break;
        }

        // Medium penalty for credits
        if (!theme.Video.Creditless)
        {
            score += 10;
        }

        return score;
    }

    /// <summary>
    /// Dispose.
    /// </summary>
    /// <param name="disposing">Whether we're disposing.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            _api.Dispose();
            _client.Dispose();
        }
    }

    /// <summary>
    /// Dispose.
    /// </summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }
}
