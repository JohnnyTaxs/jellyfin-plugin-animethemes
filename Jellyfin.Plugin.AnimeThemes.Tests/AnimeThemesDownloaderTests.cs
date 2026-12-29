using System.Collections.ObjectModel;
using System.Net;
using System.Reflection;
using Jellyfin.Plugin.AnimeThemes.Configuration;
using Jellyfin.Plugin.AnimeThemes.Models;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.AnimeThemes.Tests;

/// <summary>
/// Runs the downloader against a temporary series folder, a fake CDN and a fake ffmpeg that copies its input.
/// </summary>
public sealed class AnimeThemesDownloaderTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("animethemes-test-").FullName;

    // What the library returns for an id (the item's current state), and the items whose themes were registered.
    private readonly Dictionary<Guid, MediaBrowser.Controller.Entities.BaseItem> _library = [];
    private readonly List<MediaBrowser.Controller.Entities.BaseItem> _refreshed = [];

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string SeriesFolder => Path.Combine(_root, "series");

    private string MusicFolder => Path.Combine(SeriesFolder, "theme-music");

    private string VideoFolder => Path.Combine(SeriesFolder, "backdrops");

    private static Anime OneAnime(params AnimeTheme[] themes) => AnimeWith(1, 10, themes);

    private static Anime AnimeWith(int id, int aniDbId, params AnimeTheme[] themes)
        => new(id, "Show", "show", 2000, new Collection<Resource>([new Resource(id, aniDbId, Sites.ANIDB)]), new Collection<AnimeTheme>(themes));

    private static AnimeTheme Theme(int id, ThemeType type, params AnimeThemeEntry[] entries)
        => new(id, type, id, null, $"{type}{id}", new Collection<AnimeThemeEntry>(entries));

    private static AnimeThemeEntry Entry(int id, int version, string videoName, string audioName, VideoSource source = VideoSource.BD, OverlapType overlap = OverlapType.None)
        => new(id, version, null, false, false, new Collection<Video>([
            new Video(id, videoName + ".webm", videoName, source, overlap, $"https://v.test/{videoName}.webm", true,
                new Audio(id, audioName + ".ogg", audioName, "audio/ogg", $"https://a.test/{audioName}.ogg"))
        ]));

    private (AnimeThemesDownloader Downloader, List<string> Requests) CreateDownloader(HttpStatusCode mediaStatus)
    {
        // A stand-in for ffmpeg: "-hide_banner -nostdin -y -i <input> ... <output>" copies input to output.
        var ffmpeg = Path.Combine(_root, "fake-ffmpeg.sh");
        File.WriteAllText(ffmpeg, "#!/bin/sh\nfor last; do :; done\ncp \"$5\" \"$last\"\n");
        File.SetUnixFileMode(ffmpeg, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var requests = new List<string>();
        var factory = new MediaFactory(requests, mediaStatus);
        var encoder = DispatchProxy.Create<IMediaEncoder, EncoderProxy>();
        ((EncoderProxy)(object)encoder).EncoderPath = ffmpeg;
        var downloader = new AnimeThemesDownloader(
            encoder,
            factory,
            NullLogger<AnimeThemesDownloader>.Instance,
            id => _library.GetValueOrDefault(id),
            (item, _) =>
            {
                _refreshed.Add(item);
                return Task.CompletedTask;
            });
        return (downloader, requests);
    }

    private Series CreateSeries(int? aniDbId = null)
    {
        Directory.CreateDirectory(SeriesFolder);
        var series = new Series { Id = Guid.NewGuid(), Name = "Show", Path = SeriesFolder };
        if (aniDbId is { } id)
        {
            series.ProviderIds["AniDB"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        _library[series.Id] = series;
        return series;
    }

    private static PluginConfiguration Config(bool forceSync, FetchType audio, FetchType video, bool allVersions = false)
    {
        var config = new PluginConfiguration { ForceSync = forceSync };
        config.AudioSettings.FetchType = audio;
        config.AudioSettings.Volume = 0.4;
        config.AudioSettings.AllVersions = allVersions;
        config.VideoSettings.FetchType = video;
        config.VideoSettings.Volume = 0.4;
        config.VideoSettings.IgnoreThemesWithCredits = false;
        config.VideoSettings.AllVersions = allVersions;
        return config;
    }

    private static string[] Names(string folder) => Directory.Exists(folder)
        ? Directory.GetFiles(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray()!
        : [];

    [Fact]
    public async Task FailedDownloadKeepsTheExistingThemes()
    {
        var (downloader, _) = CreateDownloader(HttpStatusCode.NotFound);
        using var _d = downloader;
        var series = CreateSeries();
        Directory.CreateDirectory(MusicFolder);
        await File.WriteAllTextAsync(Path.Combine(MusicFolder, "Show-OP1__40.mp3"), "old");

        // The API now names the theme differently, so the old file is obsolete -- but its replacement fails.
        var anime = OneAnime(Theme(1, ThemeType.OP, Entry(11, 1, "Show-OP1-NCBD1080", "Show-OP1-NCBD1080")));
        await downloader.HandleAsync(series, [anime], Config(forceSync: true, FetchType.All, FetchType.None), CancellationToken.None);

        Assert.Equal(["Show-OP1__40.mp3"], Names(MusicFolder));
    }

    [Fact]
    public async Task SuccessfulDownloadReplacesObsoleteThemesButNotForeignFiles()
    {
        var (downloader, _) = CreateDownloader(HttpStatusCode.OK);
        using var _d = downloader;
        var series = CreateSeries();
        Directory.CreateDirectory(MusicFolder);
        await File.WriteAllTextAsync(Path.Combine(MusicFolder, "Show-OP1__40.mp3"), "old");
        await File.WriteAllTextAsync(Path.Combine(MusicFolder, "my-own.mp3"), "user's");

        var anime = OneAnime(Theme(1, ThemeType.OP, Entry(11, 1, "Show-OP1-NCBD1080", "Show-OP1-NCBD1080")));
        await downloader.HandleAsync(series, [anime], Config(forceSync: true, FetchType.All, FetchType.None), CancellationToken.None);

        Assert.Equal(["Show-OP1-NCBD1080__40.mp3", "my-own.mp3"], Names(MusicFolder));
    }

    [Fact]
    public async Task WithoutAllVersionsOnlyTheFirstVersionOfEachThemeIsDownloaded()
    {
        var (downloader, requests) = CreateDownloader(HttpStatusCode.OK);
        using var _d = downloader;
        var series = CreateSeries();

        var anime = OneAnime(
            Theme(1, ThemeType.OP, Entry(11, 1, "Show-OP1", "Show-OP1"), Entry(12, 2, "Show-OP1v2", "Show-OP1")),
            Theme(2, ThemeType.ED, Entry(21, 1, "Show-ED1", "Show-ED1")));
        await downloader.HandleAsync(series, [anime], Config(forceSync: false, FetchType.All, FetchType.All), CancellationToken.None);

        Assert.Equal(["Show-ED1__40.webm", "Show-OP1__40.webm"], Names(VideoFolder));
        Assert.Equal(["Show-ED1__40.mp3", "Show-OP1__40.mp3"], Names(MusicFolder));
    }

    [Fact]
    public async Task AllVersionsDownloadsEveryVideoAndASharedAudioTrackOnce()
    {
        var (downloader, requests) = CreateDownloader(HttpStatusCode.OK);
        using var _d = downloader;
        var series = CreateSeries();

        var anime = OneAnime(
            Theme(1, ThemeType.OP, Entry(11, 1, "Show-OP1", "Show-OP1"), Entry(12, 2, "Show-OP1v2", "Show-OP1")));
        await downloader.HandleAsync(series, [anime], Config(forceSync: true, FetchType.All, FetchType.All, allVersions: true), CancellationToken.None);

        Assert.Equal(["Show-OP1__40.webm", "Show-OP1v2__40.webm"], Names(VideoFolder));
        Assert.Equal(["Show-OP1__40.mp3"], Names(MusicFolder));
        Assert.Single(requests, r => r.EndsWith(".ogg", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SingleFetchPrefersTheFirstVersion()
    {
        var (downloader, _) = CreateDownloader(HttpStatusCode.OK);
        using var _d = downloader;
        var series = CreateSeries();

        var anime = OneAnime(Theme(1, ThemeType.OP, Entry(12, 2, "Show-OP1v2", "Show-OP1v2"), Entry(11, 1, "Show-OP1", "Show-OP1")));
        await downloader.HandleAsync(series, [anime], Config(forceSync: false, FetchType.None, FetchType.Single, allVersions: true), CancellationToken.None);

        Assert.Equal(["Show-OP1__40.webm"], Names(VideoFolder));
    }

    [Fact]
    public async Task SingleKeepsTheSeriesOwnThemeOverABetterRatedLaterSeason()
    {
        var (downloader, _) = CreateDownloader(HttpStatusCode.OK);
        using var _d = downloader;
        var series = CreateSeries(aniDbId: 10);

        var own = AnimeWith(1, 10, Theme(1, ThemeType.OP, Entry(11, 1, "Show-OP1", "Show-OP1", VideoSource.WEB)));
        var season2 = AnimeWith(2, 20, Theme(2, ThemeType.OP, Entry(21, 1, "ShowS2-OP1", "ShowS2-OP1")));
        await downloader.HandleAsync(series, [own, season2], Config(forceSync: false, FetchType.Single, FetchType.None), CancellationToken.None);

        Assert.Equal(["Show-OP1__40.mp3"], Names(MusicFolder));
    }

    [Fact]
    public async Task SingleFallsBackToALaterSeasonWhenTheSeriesOwnThemesAreFilteredOut()
    {
        var (downloader, _) = CreateDownloader(HttpStatusCode.OK);
        using var _d = downloader;
        var series = CreateSeries(aniDbId: 10);

        var config = Config(forceSync: false, FetchType.Single, FetchType.None);
        config.AudioSettings.IgnoreOPs = true;
        var own = AnimeWith(1, 10, Theme(1, ThemeType.OP, Entry(11, 1, "Show-OP1", "Show-OP1")));
        var season2 = AnimeWith(2, 20, Theme(2, ThemeType.ED, Entry(21, 1, "ShowS2-ED1", "ShowS2-ED1")));
        await downloader.HandleAsync(series, [own, season2], config, CancellationToken.None);

        Assert.Equal(["ShowS2-ED1__40.mp3"], Names(MusicFolder));
    }

    [Fact]
    public async Task VersionsOnlyBreakTiesInsideATheme()
    {
        var (downloader, _) = CreateDownloader(HttpStatusCode.OK);
        using var _d = downloader;
        var series = CreateSeries();

        // Only a v2 of the OP passes the filters; it must still come before the ED, as AnimeThemes lists it.
        var anime = OneAnime(
            Theme(1, ThemeType.OP, Entry(12, 2, "Show-OP1v2", "Show-OP1v2")),
            Theme(2, ThemeType.ED, Entry(21, 1, "Show-ED1", "Show-ED1")));
        await downloader.HandleAsync(series, [anime], Config(forceSync: false, FetchType.None, FetchType.Single), CancellationToken.None);

        Assert.Equal(["Show-OP1v2__40.webm"], Names(VideoFolder));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransitionsFillInOnlyWhenAskedAndNothingElseIsLeft(bool fallback)
    {
        var (downloader, _) = CreateDownloader(HttpStatusCode.OK);
        using var _d = downloader;
        var series = CreateSeries();

        var config = Config(forceSync: true, FetchType.All, FetchType.None);
        config.AudioSettings.IgnoreOverlapping = true;
        config.AudioSettings.TransitionsAsFallback = fallback;
        var anime = OneAnime(
            Theme(1, ThemeType.OP, Entry(11, 1, "Show-OP1", "Show-OP1", overlap: OverlapType.Transition)),
            Theme(2, ThemeType.ED, Entry(21, 1, "Show-ED1", "Show-ED1", overlap: OverlapType.Over)));
        await downloader.HandleAsync(series, [anime], config, CancellationToken.None);

        Assert.Equal(fallback ? ["Show-OP1__40.mp3"] : [], Names(MusicFolder));
    }

    [Fact]
    public async Task TransitionsDoNotFillInWhenAThemeWithoutOverlapIsThere()
    {
        var (downloader, _) = CreateDownloader(HttpStatusCode.OK);
        using var _d = downloader;
        var series = CreateSeries();

        var config = Config(forceSync: true, FetchType.All, FetchType.None);
        config.AudioSettings.IgnoreOverlapping = true;
        config.AudioSettings.TransitionsAsFallback = true;
        var anime = OneAnime(
            Theme(1, ThemeType.OP, Entry(11, 1, "Show-OP1", "Show-OP1")),
            Theme(2, ThemeType.ED, Entry(21, 1, "Show-ED1", "Show-ED1", overlap: OverlapType.Transition)));
        await downloader.HandleAsync(series, [anime], config, CancellationToken.None);

        Assert.Equal(["Show-OP1__40.mp3"], Names(MusicFolder));
    }

    [Fact]
    public async Task ASeasonGetsItsThemesInItsOwnFolderAndLosesThemWhenTheOptionIsOff()
    {
        var (downloader, _) = CreateDownloader(HttpStatusCode.OK);
        using var _d = downloader;
        var seasonFolder = Path.Combine(SeriesFolder, "Season 02");
        Directory.CreateDirectory(seasonFolder);
        var season = new Season { Id = Guid.NewGuid(), Name = "Season 2", Path = seasonFolder, IndexNumber = 2 };
        _library[season.Id] = season;

        var anime = AnimeWith(2, 20, Theme(2, ThemeType.OP, Entry(21, 1, "ShowS2-OP1", "ShowS2-OP1")));
        await downloader.HandleAsync(season, [anime], Config(forceSync: true, FetchType.All, FetchType.All), CancellationToken.None);

        Assert.Equal(["ShowS2-OP1__40.mp3"], Names(Path.Combine(seasonFolder, "theme-music")));
        Assert.Equal(["ShowS2-OP1__40.webm"], Names(Path.Combine(seasonFolder, "backdrops")));
        Assert.Empty(Names(MusicFolder));

        await File.WriteAllTextAsync(Path.Combine(seasonFolder, "theme-music", "my-own.mp3"), "user's");
        Assert.True(await downloader.RemoveManagedThemes(season, CancellationToken.None));

        Assert.Equal(["my-own.mp3"], Names(Path.Combine(seasonFolder, "theme-music")));
        Assert.Empty(Names(Path.Combine(seasonFolder, "backdrops")));
    }

    [Fact]
    public async Task ThemeFoldersAndFilesTakeThePermissionsOfTheItemFolder()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var (downloader, _) = CreateDownloader(HttpStatusCode.OK);
        using var _d = downloader;
        var series = CreateSeries();
        File.SetUnixFileMode(SeriesFolder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute);

        var anime = OneAnime(Theme(1, ThemeType.OP, Entry(11, 1, "Show-OP1", "Show-OP1")));
        await downloader.HandleAsync(series, [anime], Config(forceSync: false, FetchType.All, FetchType.None), CancellationToken.None);

        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute,
            File.GetUnixFileMode(MusicFolder));
        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite,
            File.GetUnixFileMode(Path.Combine(MusicFolder, "Show-OP1__40.mp3")));

        // A file of an older version, with the umask's 644, is aligned on the next run.
        var file = Path.Combine(MusicFolder, "Show-OP1__40.mp3");
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        await downloader.HandleAsync(series, [anime], Config(forceSync: false, FetchType.All, FetchType.None), CancellationToken.None);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite, File.GetUnixFileMode(file));
    }

    [Fact]
    public async Task ThemesAreRegisteredOnTheItemAsTheLibraryHasItNowNotOnTheCopyLoadedAtTheStart()
    {
        var (downloader, _) = CreateDownloader(HttpStatusCode.OK);
        using var _d = downloader;
        var series = CreateSeries();

        // Another refresh replaced the item while the run was downloading.
        var current = new Series { Id = series.Id, Name = "Show", Path = SeriesFolder, Overview = "new overview" };
        _library[series.Id] = current;

        var anime = OneAnime(Theme(1, ThemeType.OP, Entry(11, 1, "Show-OP1", "Show-OP1")));
        await downloader.HandleAsync(series, [anime], Config(forceSync: false, FetchType.All, FetchType.None), CancellationToken.None);

        Assert.Same(current, Assert.Single(_refreshed));
    }

    [Fact]
    public async Task AnItemGoneFromTheLibraryIsNotRefreshed()
    {
        var (downloader, _) = CreateDownloader(HttpStatusCode.OK);
        using var _d = downloader;
        var series = CreateSeries();
        _library.Remove(series.Id);

        var anime = OneAnime(Theme(1, ThemeType.OP, Entry(11, 1, "Show-OP1", "Show-OP1")));
        await downloader.HandleAsync(series, [anime], Config(forceSync: false, FetchType.All, FetchType.None), CancellationToken.None);

        Assert.Empty(_refreshed);
        Assert.Equal(["Show-OP1__40.mp3"], Names(MusicFolder));
    }

    [Fact]
    public async Task NothingIsRefreshedWhenNothingChanged()
    {
        var (downloader, _) = CreateDownloader(HttpStatusCode.OK);
        using var _d = downloader;
        var series = CreateSeries();
        var anime = OneAnime(Theme(1, ThemeType.OP, Entry(11, 1, "Show-OP1", "Show-OP1")));
        var config = Config(forceSync: false, FetchType.All, FetchType.None);

        await downloader.HandleAsync(series, [anime], config, CancellationToken.None);
        await downloader.HandleAsync(series, [anime], config, CancellationToken.None);

        Assert.Single(_refreshed);
    }

    public class EncoderProxy : DispatchProxy
    {
        public string EncoderPath { get; set; } = string.Empty;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod?.Name == "get_EncoderPath" ? EncoderPath : throw new NotSupportedException(targetMethod?.Name);
    }

    private sealed class MediaFactory(List<string> requests, HttpStatusCode status) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(requests, status));

        private sealed class Handler(List<string> requests, HttpStatusCode status) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                lock (requests)
                {
                    requests.Add(request.RequestUri!.ToString());
                }

                return Task.FromResult(new HttpResponseMessage(status) { Content = new ByteArrayContent("ID3"u8.ToArray()) });
            }
        }
    }
}
