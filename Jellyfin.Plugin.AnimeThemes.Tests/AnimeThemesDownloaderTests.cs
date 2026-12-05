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

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string SeriesFolder => Path.Combine(_root, "series");

    private string MusicFolder => Path.Combine(SeriesFolder, "theme-music");

    private string VideoFolder => Path.Combine(SeriesFolder, "backdrops");

    private static Anime OneAnime(params AnimeTheme[] themes)
        => new(1, "Show", "show", 2000, new Collection<Resource>([new Resource(1, 10, Sites.ANIDB)]), new Collection<AnimeTheme>(themes));

    private static AnimeTheme Theme(int id, ThemeType type, params AnimeThemeEntry[] entries)
        => new(id, type, id, null, $"{type}{id}", new Collection<AnimeThemeEntry>(entries));

    private static AnimeThemeEntry Entry(int id, int version, string videoName, string audioName)
        => new(id, version, null, false, false, new Collection<Video>([
            new Video(id, videoName + ".webm", videoName, VideoSource.BD, OverlapType.None, $"https://v.test/{videoName}.webm", true,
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
        return (new AnimeThemesDownloader(encoder, factory, NullLogger<AnimeThemesDownloader>.Instance), requests);
    }

    private Series CreateSeries()
    {
        Directory.CreateDirectory(SeriesFolder);
        return new Series { Id = Guid.NewGuid(), Name = "Show", Path = SeriesFolder };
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

                return Task.FromResult(new HttpResponseMessage(status) { Content = new ByteArrayContent([1, 2, 3]) });
            }
        }
    }
}
