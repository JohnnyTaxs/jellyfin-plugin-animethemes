using System;
using System.Collections.Generic;
using System.Collections.Immutable;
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

    private const string ThemeMusicFileName = "theme.mp3";
    private const string ThemeMusicDirectory = "theme-music";
    private const string ThemeVideoDirectory = "backdrops";

    // Matches the naming scheme of files written by this plugin: "<name>__<volume>.<ext>".
    private static readonly Regex _managedFileRegex = new(@"__\d+\.(mp3|webm)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private readonly HttpClient _client;
    private readonly AnimeThemesApi _api;
    private readonly ILogger<AnimeThemesDownloader> _logger;
    private readonly IMediaEncoder _mediaEncoder;
    private readonly Func<Guid, BaseItem?> _loadItem;
    private readonly Func<BaseItem, CancellationToken, Task> _refreshThemes;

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
    internal AnimeThemesDownloader(IMediaEncoder mediaEncoder, IHttpClientFactory clientFactory, ILogger<AnimeThemesDownloader> logger, Func<Guid, BaseItem?> loadItem, Func<BaseItem, CancellationToken, Task> refreshThemes)
    {
        _mediaEncoder = mediaEncoder;
        _logger = logger;
        _client = clientFactory.CreateClient(DownloadClientName);
        _api = new AnimeThemesApi(clientFactory, logger);
        _loadItem = loadItem;
        _refreshThemes = refreshThemes;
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
    /// Removes the theme files this plugin wrote into an item's folder, and nothing else.
    /// </summary>
    /// <param name="item">The item, such as a season.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Whether a file was removed.</returns>
    public async ValueTask<bool> RemoveManagedThemes(BaseItem item, CancellationToken cancellationToken)
    {
        var removed = CleanDirectory(item, MediaType.Audio, []) | CleanDirectory(item, MediaType.Video, []);
        if (removed)
        {
            await RegisterThemesAsync(item, cancellationToken).ConfigureAwait(false);
        }

        return removed;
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

        var related = configuration.RelatedAnime == RelatedAnimeMode.None
            ? []
            : await FindRelatedAnime(animeByAniDb, itemsByAniDb, configuration.RelatedAnime, libraryAniDbIds ?? itemsByAniDb.Keys.ToHashSet(), cancellationToken).ConfigureAwait(false);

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
                var anime = extra.Length > 0 && item.GetBaseItemKind() == BaseItemKind.Series ? [.. entry.Value, .. extra] : entry.Value;
                yield return new ItemWithAnime(item, new ReadOnlyCollection<Anime>(anime));
            }
        }
    }

    private async Task<Dictionary<int, Anime[]>> FindRelatedAnime(
        Dictionary<int, Anime[]> animeByAniDb,
        Dictionary<int, List<BaseItem>> itemsByAniDb,
        RelatedAnimeMode mode,
        IReadOnlySet<int> libraryAniDbIds,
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
            // The items still get the themes of their own anime.
            _logger.LogWarning("Related seasons skipped for {Count} items: {Reason}", mains.Count, e.Message);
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
    /// <returns>Task that runts until item is done processing.</returns>
    public async ValueTask HandleAsync(BaseItem item, IReadOnlyCollection<Anime> anime, PluginConfiguration configuration, CancellationToken cancellationToken)
    {
        _logger.LogInformation("[{Id}] Attempting to filter theme songs for: {Name} (AniDB={AniId})", item.Id, item.Name, anime.Select(it => it.AniDbId).FirstOrDefault());

        bool isMovie = item.GetBaseItemKind() == BaseItemKind.Movie;
        var collectionTypeConfig = isMovie ? configuration.MovieSettings : new CollectionTypeConfiguration { AudioSettings = configuration.AudioSettings, VideoSettings = configuration.VideoSettings };

        // Process videos
        bool videoChanged = await ProcessMediaType(MediaType.Video, anime, item, configuration.ForceSync, collectionTypeConfig, cancellationToken).ConfigureAwait(false);

        // Process audios
        bool audioChanged = await ProcessMediaType(MediaType.Audio, anime, item, configuration.ForceSync, collectionTypeConfig, cancellationToken).ConfigureAwait(false);

        if (videoChanged || audioChanged)
        {
            _logger.LogInformation("[{Id}] Saving metadata", item.Id);
            await RegisterThemesAsync(item, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            _logger.LogInformation("[{Id}] Finished without changes", item.Id);
        }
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
    private async Task RegisterThemesAsync(BaseItem item, CancellationToken cancellationToken)
    {
        try
        {
            var current = _loadItem(item.Id);
            if (current is null)
            {
                _logger.LogInformation("[{Id}] No longer in the library; its themes are picked up at the next scan", item.Id);
                return;
            }

            await _refreshThemes(current, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The files are in place; Jellyfin picks them up at its next scan.
            _logger.LogWarning("[{Id}] Metadata refresh failed: {Message}", item.Id, e.Message);
        }
    }

    private async ValueTask<bool> ProcessMediaType(MediaType type, IReadOnlyCollection<Anime> anime, BaseItem item, bool forceSync, CollectionTypeConfiguration configuration, CancellationToken cancellationToken = default)
    {
        var settings = type == MediaType.Audio ? configuration.AudioSettings : configuration.VideoSettings;
        if (settings.FetchType == FetchType.None && !forceSync)
        {
            return false;
        }

        var available = anime.Sum(a => (a.Themes ?? []).Count);
        // The item's own anime come first, the related ones (later seasons) after: with "Single theme" a later
        // season only fills in when the item's own anime has no theme that passes the filters. OrderBy is stable,
        // so equally rated themes keep AnimeThemes' order (OP1 before ED1).
        var ownAniDbId = GetAniDbId(item);
        List<FlattenedTheme> Rated(bool allowTransitions) => anime
            .SelectMany(it => GetBestThemes(it, settings, allowTransitions).Select(theme => (Own: it.AniDbId == ownAniDbId, Theme: theme)))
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

        bool changesMade = false;
        bool downloadFailed = false;
        foreach (var (url, relativePath) in links)
        {
            // Download if needed
            var result = await Download(type, url, item, relativePath, ClampVolume(settings.Volume), cancellationToken).ConfigureAwait(false);
            changesMade |= result == DownloadResult.Downloaded;
            downloadFailed |= result == DownloadResult.Failed;
        }

        // Clean up only after the downloads, and only when all of them succeeded: a failed download must never
        // leave an item without the themes it had (for example an old version whose replacement failed).
        if (forceSync)
        {
            if (downloadFailed)
            {
                _logger.LogWarning("[{Id}] {Type}: a download failed, keeping the existing theme files until the next run", item.Id, type);
            }
            else
            {
                if (type == MediaType.Audio && links.Length > 0)
                {
                    // We don't need this file because we're using the directory variant.
                    changesMade |= RemoveFile(item, ThemeMusicFileName);
                }

                changesMade |= CleanDirectory(item, type, links.Select(it => Path.GetFileName(it.Filepath)));
            }
        }

        return changesMade;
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

    private bool RemoveFile(BaseItem series, string filename)
    {
        var path = Path.Combine(series.ContainingFolderPath, filename);
        return File.Exists(path) && TryDeleteFile(series, path);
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

            files = Directory.GetFiles(path, searchPattern);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("[{Id}] Cannot list {Path}: {Message}", series.Id, path, e.Message);
            return false;
        }

        var allowedNamesSet = allowedNames.ToHashSet();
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

        return removed;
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

    private static double ClampVolume(double volume) => double.IsNaN(volume) ? 1.0 : Math.Clamp(volume, 0.0, 1.0);

    private async ValueTask<DownloadResult> Download(MediaType type, string url, BaseItem item, string relativePath, double volume = 1.0, CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(item.ContainingFolderPath, relativePath);
        if (File.Exists(path))
        {
            // Nothing to download; files and folders written by older versions get the folder's permissions.
            AlignPermissions(item.ContainingFolderPath, path);
            return DownloadResult.Exists;
        }

        // Convert into a temporary file first, so a failed or cancelled conversion never leaves a partial file behind
        // that would be mistaken for a valid theme on the next run.
        var tempFile = Path.GetTempFileName();
        var tempOutput = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + Path.GetExtension(path));
        try
        {
            // Make sure directory exists
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            _logger.LogInformation("[{Id}] Downloading {Url} to {Path}", item.Id, url, path);
            using (var response = await _client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                var downloadStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using (downloadStream.ConfigureAwait(false))
                {
                    var fileStream = new FileStream(tempFile, FileMode.Create, FileAccess.Write);
                    await using (fileStream.ConfigureAwait(false))
                    {
                        await downloadStream.CopyToAsync(fileStream, cancellationToken).ConfigureAwait(false);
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
                var error = await process.StandardError.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);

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

            File.Move(tempOutput, path, overwrite: true);
            AlignPermissions(item.ContainingFolderPath, path);
            _logger.LogInformation("[{Id}] Successfully downloaded theme: {Path}", item.Id, path);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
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
            File.Delete(tempFile);
            File.Delete(tempOutput);
        }

        return DownloadResult.Downloaded;
    }

    /// <summary>
    /// Gives a theme folder the permissions of the item's folder, and a theme file the same without execute bits.
    /// </summary>
    /// <remarks>
    /// Jellyfin's container runs with umask 022, so a new theme-music or backdrops folder would be rwxr-xr-x even in a
    /// library whose folders are rwxrws--- for a shared group (the owner's NAS share): the group could not change or
    /// delete the themes. Only what this process owns can be changed; anything else is left alone. Not on Windows.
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
            if (File.GetUnixFileMode(path) != mode)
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
        var audioSatisfied = item.GetThemeSongs().Count > 0 || configuration.AudioSettings.FetchType == FetchType.None;
        var videoSatisfied = item.GetThemeVideos().Count > 0 || configuration.VideoSettings.FetchType == FetchType.None;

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
    /// <param name="anime">The anime in question.</param>
    /// <param name="settings">The configuration that sets the rules.</param>
    /// <param name="allowTransitions">Whether versions that fade into the episode pass "Ignore overlapping".</param>
    /// <returns>A filtered and sorted and flattened enumerable of themes.</returns>
    private IEnumerable<FlattenedTheme> GetBestThemes(Anime anime, MediaTypeConfiguration settings, bool allowTransitions)
    {
        return (anime.Themes ?? []).SelectMany(theme => theme.Entries.SelectMany(entry => entry.Videos.Select(video => Wrap(theme, entry, video))))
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
