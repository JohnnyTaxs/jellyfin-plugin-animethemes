using System.Collections.ObjectModel;
using System.Net;
using System.Reflection;
using System.Text;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.AnimeThemes.Configuration;
using Jellyfin.Plugin.AnimeThemes.Models;
using Jellyfin.Plugin.AnimeThemes.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Audio = Jellyfin.Plugin.AnimeThemes.Models.Audio;
using Video = Jellyfin.Plugin.AnimeThemes.Models.Video;

namespace Jellyfin.Plugin.AnimeThemes.Tests;

/// <summary>
/// What may be deleted and what a failure leaves behind, up to whole runs of the task against a fake API and library.
/// </summary>
public sealed class FileSafetyTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("animethemes-safety-").FullName;
    private readonly List<BaseItem> _registered = [];
    private readonly Dictionary<int, string> _anime = [];

    // Answers of the fake API: null means HTTP 503, otherwise the body.
    private Func<string, string?>? _apiOverride;
    private Func<string, HttpContent?> _media = _ => new StringContent("media");
    private string _ffmpeg = "cp \"$5\" \"$last\"";

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Folder(string name) => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    private AnimeThemesDownloader CreateDownloader(TimeSpan? timeout = null)
    {
        var script = Path.Combine(_root, "fake-ffmpeg.sh");
        File.WriteAllText(script, "#!/bin/sh\nfor last; do :; done\n" + _ffmpeg + "\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var encoder = DispatchProxy.Create<IMediaEncoder, Stub>();
        ((Stub)(object)encoder).Answer = (m, _) => m.Name == "get_EncoderPath" ? script : null;
        return new AnimeThemesDownloader(
            encoder,
            new Factory(Send),
            NullLogger<AnimeThemesDownloader>.Instance,
            id => new Series { Id = id },
            (item, _) =>
            {
                _registered.Add(item);
                return Task.CompletedTask;
            },
            timeout);
    }

    private async Task<HttpResponseMessage> Send(HttpRequestMessage request)
    {
        if (request.Method == HttpMethod.Get)
        {
            return _media(request.RequestUri!.ToString()) is { } content
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = content }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        var body = await request.Content!.ReadAsStringAsync();
        var answer = _apiOverride is null ? Api(body) : _apiOverride(body);
        return answer is null
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
    }

    private string Api(string body)
    {
        var all = string.Join(",", _anime.Values);
        return body.Contains("series(slug", StringComparison.Ordinal)
            ? "{\"data\":{\"s0\":{\"slug\":\"fr\",\"anime\":{\"nodes\":[" + all + "]}}}}"
            : "{\"data\":{\"filterAnimeByExternalSite\":[" + all + "]}}";
    }

    // Anime n has AniDB id 10n, AniList id 100n and one opening, "Show<n>".
    private void AddAnime(int n, string title, bool withThemes = true)
    {
        var theme = "{\"id\":N,\"type\":\"OP\",\"entries\":[{\"id\":N,\"version\":1,\"nsfw\":false,\"spoiler\":false,\"videos\":{\"nodes\":[{\"id\":N,\"basename\":\"b\",\"filename\":\"ShowN\",\"source\":\"BD\",\"overlap\":\"NONE\",\"nc\":true,\"link\":\"https://v.test/N\",\"audio\":{\"id\":N,\"filename\":\"ShowN\",\"path\":\"p\",\"mimetype\":\"m\",\"link\":\"https://a.test/N\"}}]}}]}";
        var json = "{\"id\":N,\"slug\":\"aN\",\"year\":200N,\"format\":\"TV\",\"title\":{\"romaji\":\"TITLE\"},\"resourcesV2\":[{\"id\":1,\"site\":\"ANIDB\",\"externalId\":N0},{\"id\":2,\"site\":\"ANILIST\",\"externalId\":N00}],\"series\":{\"nodes\":[{\"slug\":\"fr\"}]},\"themes\":[THEMES]}";
        _anime[n] = json.Replace("THEMES", withThemes ? theme : string.Empty, StringComparison.Ordinal)
            .Replace("TITLE", title, StringComparison.Ordinal)
            .Replace("N", n.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("A" + n + "IDB", "ANIDB", StringComparison.Ordinal)
            .Replace("A" + n + "ILIST", "ANILIST", StringComparison.Ordinal)
            .Replace(n + "ONE", "NONE", StringComparison.Ordinal);
    }

    private static PluginConfiguration Config(bool forceSync = true) => new()
    {
        ForceSync = forceSync,
        AudioSettings = new MediaTypeConfiguration { FetchType = FetchType.All, Volume = 0.4 },
        VideoSettings = new MediaTypeConfiguration { FetchType = FetchType.None },
    };

    private Series CreateSeries(string name, int? aniDbId)
    {
        var series = new Series { Id = Guid.NewGuid(), Name = name, Path = Folder(name), PreferredMetadataLanguage = "en", PreferredMetadataCountryCode = "US" };
        if (aniDbId is { } id)
        {
            series.ProviderIds["AniDB"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return series;
    }

    private Season CreateSeason(Series series, int index, int aniListId)
    {
        var season = new Season { Id = Guid.NewGuid(), Name = "Season " + index, SeriesId = series.Id, IndexNumber = index, Path = Folder(Path.Combine(series.Name, "Season " + index)) };
        season.ProviderIds["AniList"] = aniListId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return season;
    }

    private static string[] Files(BaseItem item) => Directory.Exists(Path.Combine(item.ContainingFolderPath, "theme-music"))
        ? Directory.GetFiles(Path.Combine(item.ContainingFolderPath, "theme-music")).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal).ToArray()
        : [];

    private static void Put(BaseItem item, string name)
    {
        var folder = Directory.CreateDirectory(Path.Combine(item.ContainingFolderPath, "theme-music")).FullName;
        File.WriteAllText(Path.Combine(folder, name), "old");
    }

    private async Task<List<double>> Run(AnimeThemesDownloader downloader, PluginConfiguration configuration, params BaseItem[] items)
    {
        var library = DispatchProxy.Create<ILibraryManager, Stub>();
        ((Stub)(object)library).Answer = (method, args) =>
        {
            switch (method.Name)
            {
                case "Sort":
                    return args![0];
                case "GetLibraryOptions":
                    return new MediaBrowser.Model.Configuration.LibraryOptions();
                case "GetLinkedAlternateVersions":
                    return Array.Empty<MediaBrowser.Controller.Entities.Video>();
                case "GetCollectionFolders":
                    return new List<Folder>();
                case "GetItemList":
                    break;
                default:
                    return method.ReturnType.IsAssignableFrom(typeof(Guid[])) ? Array.Empty<Guid>() : null;
            }

            var types = args?.OfType<InternalItemsQuery>().FirstOrDefault()?.IncludeItemTypes ?? [];
            return types.Contains(BaseItemKind.CollectionFolder)
                ? new List<BaseItem> { new CollectionFolder { Name = "Anime" } }
                : items.Where(i => types.Contains(i.GetBaseItemKind())).ToList();
        };
        BaseItem.LibraryManager = library;
        var progress = new List<double>();
        var task = new ScheduledThemeSearchTask(downloader, library, NullLogger<ScheduledThemeSearchTask>.Instance);
        await task.FindAndProcessAsync(configuration, new Progress(progress), CancellationToken.None);
        return progress;
    }

    [Fact]
    public async Task AFailedLookupOfLaterSeasonsKeepsTheirThemes()
    {
        AddAnime(1, "Show");
        AddAnime(2, "Show 2nd Season");
        var series = CreateSeries("Show", 10);
        var config = Config();
        config.RelatedAnime = RelatedAnimeMode.LaterSeasons;
        using var downloader = CreateDownloader();

        await Run(downloader, config, series);
        Assert.Equal(["Show1__40.mp3", "Show2__40.mp3"], Files(series));

        _apiOverride = body => body.Contains("series(slug", StringComparison.Ordinal) ? null : Api(body);
        await Run(downloader, config, series);
        Assert.Equal(["Show1__40.mp3", "Show2__40.mp3"], Files(series));

        // A successful lookup that no longer has the later season still cleans up.
        _apiOverride = null;
        _anime.Remove(2);
        await Run(downloader, config, series);
        Assert.Equal(["Show1__40.mp3"], Files(series));
    }

    [Fact]
    public async Task OnlyThePluginsOwnNamesAreDeletedAndThemeMp3Stays()
    {
        AddAnime(1, "Show");
        var series = CreateSeries("Show", 10);
        await File.WriteAllTextAsync(Path.Combine(series.Path, "theme.mp3"), "user's");
        foreach (var name in new[] { "Show1__50.mp3", "Show1__100.mp3", "Show1__5.mp3", "song__2026.mp3", "song__101.mp3", "song__07.mp3" })
        {
            Put(series, name);
        }

        using var downloader = CreateDownloader();
        await Run(downloader, Config(), series);

        Assert.True(File.Exists(Path.Combine(series.Path, "theme.mp3")));
        Assert.Equal(["Show1__40.mp3", "song__07.mp3", "song__101.mp3", "song__2026.mp3"], Files(series));
    }

    [Fact]
    public async Task AnAnswerWithoutThemesDeletesNothingButDontDownloadDoes()
    {
        AddAnime(1, "Show", withThemes: false);
        var series = CreateSeries("Show", 10);
        Put(series, "Show1__40.mp3");
        using var downloader = CreateDownloader();

        await Run(downloader, Config(), series);
        Assert.Single(Files(series));

        var none = Config();
        none.AudioSettings.FetchType = FetchType.None;
        await Run(downloader, none, series);
        Assert.False(Directory.Exists(Path.Combine(series.Path, "theme-music")));
    }

    [Fact]
    public async Task ASeasonCorrectedToTheSeriesOwnAnimeLosesTheWrongThemesOthersKeepThem()
    {
        AddAnime(1, "Show");
        AddAnime(2, "Other");
        var series = CreateSeries("Show", 10);
        var corrected = CreateSeason(series, 1, 100);
        var unknown = CreateSeason(series, 3, 999);
        var other = CreateSeason(series, 2, 200);
        Put(corrected, "Wrong__40.mp3");
        Put(unknown, "Maybe__40.mp3");
        var config = Config();
        config.SeasonThemes = true;
        using var downloader = CreateDownloader();

        var progress = await Run(downloader, config, series, corrected, other, unknown);

        Assert.Empty(Files(corrected));
        Assert.Equal(["Maybe__40.mp3"], Files(unknown));
        Assert.Equal(["Show2__40.mp3"], Files(other));
        Assert.Equal([50, 100, 100], progress);
    }

    [Fact]
    public async Task SeasonOneGetsItsThemesWhenTheSeriesHasNone()
    {
        AddAnime(1, "Show");
        var series = CreateSeries("Show", null);
        var other = CreateSeries("Other", 10);
        var season = CreateSeason(series, 1, 100);
        var config = Config();
        config.SeasonThemes = true;
        using var downloader = CreateDownloader();

        await Run(downloader, config, series, other, season);

        Assert.Equal(["Show1__40.mp3"], Files(season));
    }

    [Fact]
    public async Task ARefusedChunkDoesNotStopTheOthers()
    {
        AddAnime(1, "Show");
        var items = Enumerable.Range(1000, 50).Select(id => (BaseItem)new Series { Id = Guid.NewGuid(), Name = "x" + id, Path = _root, ProviderIds = { ["AniDB"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture) } }).ToList();
        var last = CreateSeries("Show", 10);
        items.Add(last);
        _apiOverride = body => body.Contains("1000", StringComparison.Ordinal) ? "{\"data\":null,\"errors\":[{\"message\":\"bad\"}]}" : Api(body);
        using var downloader = CreateDownloader();

        await Run(downloader, Config(), [.. items]);

        Assert.Equal(["Show1__40.mp3"], Files(last));
    }

    [Fact]
    public async Task MoviesFollowTheMovieSettingsAndSharedFoldersAreSkipped()
    {
        AddAnime(1, "Show");
        var own = new Movie { Id = Guid.NewGuid(), Name = "Own", Path = Path.Combine(Folder("Own"), "Own.mkv") };
        var shared = new Movie { Id = Guid.NewGuid(), Name = "Shared", Path = Path.Combine(Folder("all"), "Shared.mkv"), IsInMixedFolder = true };
        own.ProviderIds["AniDB"] = shared.ProviderIds["AniDB"] = "10";
        var config = Config(forceSync: false);
        config.AudioSettings.FetchType = FetchType.None;
        config.MovieSettings.AudioSettings = new MediaTypeConfiguration { FetchType = FetchType.All, Volume = 0.4 };
        using var downloader = CreateDownloader();

        await Run(downloader, config, own, shared);

        Assert.Equal(["Show1__40.mp3"], Files(own));
        Assert.Empty(Files(shared));
    }

    [Fact]
    public async Task ATooSlowLibraryExpressionEndsTheRunWithoutAnException()
    {
        var config = Config();
        config.IncludeLibraries = "^(.|A|.)*(.|n|.)*(.|i|.)*(.*)*(.*)*(.*)*(.*)*(.*)*(.*)*(.*)*(.*)*(.*)*(.*)*#$";
        using var downloader = CreateDownloader();

        await Run(downloader, config);
    }

    [Fact]
    public async Task AStalledDownloadGivesUp()
    {
        _media = _ => new StreamContent(new StalledStream());
        var series = CreateSeries("Show", 10);
        Put(series, "Old__40.mp3");
        using var downloader = CreateDownloader(TimeSpan.FromMilliseconds(200));

        await downloader.HandleAsync(series, [OneTheme("Show1")], Config(), CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(["Old__40.mp3"], Files(series));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailureLeavesNoFolderAndNoFile(bool conversionFails)
    {
        _ffmpeg = conversionFails ? "echo half > \"$last\"; exit 1" : _ffmpeg;
        _media = conversionFails ? _media : _ => null;
        var series = CreateSeries("Show", 10);
        using var downloader = CreateDownloader();

        await downloader.HandleAsync(series, [OneTheme("Show1")], Config(), CancellationToken.None);

        Assert.Empty(Directory.GetFileSystemEntries(series.Path));
        Assert.Empty(_registered);
    }

    [Fact]
    public async Task AMissingItemFolderIsNotCreatedAgain()
    {
        var series = CreateSeries("Show", 10);
        Directory.Delete(series.Path);
        using var downloader = CreateDownloader();

        await downloader.HandleAsync(series, [OneTheme("Show1")], Config(), CancellationToken.None);

        Assert.False(Directory.Exists(series.Path));
    }

    [Fact]
    public async Task ALinkedThemeFolderIsLeftAlone()
    {
        var series = CreateSeries("Show", 10);
        var elsewhere = Folder("elsewhere");
        await File.WriteAllTextAsync(Path.Combine(elsewhere, "Old__40.mp3"), "old");
        File.SetUnixFileMode(elsewhere, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Directory.CreateSymbolicLink(Path.Combine(series.Path, "theme-music"), elsewhere);
        using var downloader = CreateDownloader();

        await downloader.HandleAsync(series, [OneTheme("Show1")], Config(), CancellationToken.None);
        await downloader.RemoveManagedThemes(series, CancellationToken.None);

        Assert.Equal(["Old__40.mp3"], Files(series));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(elsewhere));
    }

    [Fact]
    public async Task ThemesWrittenBeforeACancellationAreRegistered()
    {
        using var source = new CancellationTokenSource();
        _media = url =>
        {
            if (url.EndsWith("Show2", StringComparison.Ordinal))
            {
                source.Cancel();
            }

            return new StringContent("media");
        };
        var series = CreateSeries("Show", 10);
        using var downloader = CreateDownloader();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await downloader.HandleAsync(series, [OneTheme("Show1", "Show2")], Config(), source.Token));

        Assert.Equal(["Show1__40.mp3"], Files(series));
        Assert.Single(_registered);
    }

    [Fact]
    public async Task AVideoWithoutAudioDoesNotHideAnotherOne()
    {
        var silent = new Video(1, "a", "a", VideoSource.BD, OverlapType.None, "https://v.test/a", true, null);
        var withAudio = new Video(2, "b", "b", VideoSource.WEB, OverlapType.None, "https://v.test/b", true, new Audio(2, "b", "b", "m", "https://a.test/b"));
        var anime = new Anime(1, "Show", "show", 2000, [], new Collection<AnimeTheme>([
            new AnimeTheme(1, ThemeType.OP, 1, null, "OP1", new Collection<AnimeThemeEntry>([new AnimeThemeEntry(1, 1, null, false, false, new Collection<Video>([silent, withAudio]))]))]));
        var series = CreateSeries("Show", 10);
        using var downloader = CreateDownloader();

        await downloader.HandleAsync(series, [anime], Config(), CancellationToken.None);

        Assert.Equal(["b__40.mp3"], Files(series));
    }

    [Fact]
    public void AnAnimeIsRecognisedByAnyOfItsAniDbIds()
    {
        var anime = new Anime(1, "Show", "show", 2000, new Collection<Resource>([new Resource(1, 10, Sites.ANIDB), new Resource(2, 11, Sites.ANIDB), new Resource(3, 12, Sites.ANILIST)]), []);

        Assert.True(anime.HasAniDbId(11));
        Assert.False(anime.HasAniDbId(12));
        var member = new SeriesMember(2, "Show 2", "TV", 2001, 20, [20, 21]);
        Assert.Empty(RelatedAnimeSelector.Select(anime, [member], RelatedAnimeMode.LaterSeasons, new HashSet<int> { 21 }));
    }

    // Only where another small file system is given: ANIMETHEMES_SMALL_VOLUME, with less than 12 MB free.
    [Fact]
    public async Task AFullVolumeLeavesNoTheme()
    {
        if (Environment.GetEnvironmentVariable("ANIMETHEMES_SMALL_VOLUME") is not { Length: > 0 } volume)
        {
            return;
        }

        var series = new Series { Id = Guid.NewGuid(), Name = "Show", Path = Directory.CreateDirectory(Path.Combine(volume, "Show")).FullName };
        _media = _ => new ByteArrayContent(new byte[12_000_000]);
        using var downloader = CreateDownloader();

        await downloader.HandleAsync(series, [OneTheme("Show1")], Config(), CancellationToken.None);
        Assert.Empty(Directory.GetFileSystemEntries(series.Path));

        _media = _ => new StringContent("media");
        await downloader.HandleAsync(series, [OneTheme("Show1")], Config(), CancellationToken.None);
        Assert.Equal(["Show1__40.mp3"], Files(series));
    }

    private static Anime OneTheme(params string[] names) => new(1, "Show", "show", 2000, [], new Collection<AnimeTheme>(names.Select((name, i) =>
        new AnimeTheme(i, ThemeType.OP, i, null, name, new Collection<AnimeThemeEntry>([new AnimeThemeEntry(i, 1, null, false, false, new Collection<Video>([
            new Video(i, name, name, VideoSource.BD, OverlapType.None, "https://v.test/" + name, true, new Audio(i, name, name, "m", "https://a.test/" + name))]))]))).ToList()));

    public class Stub : DispatchProxy
    {
        public Func<MethodInfo, object?[]?, object?> Answer { get; set; } = (_, _) => null;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Answer(targetMethod!, args);
    }

    private sealed class Progress(List<double> values) : IProgress<double>
    {
        public void Report(double value) => values.Add(value);
    }

    private sealed class Factory(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(send)) { BaseAddress = new Uri("https://api.test") };

        private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
        }
    }

    // Sends headers, then nothing.
    private sealed class StalledStream : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
            => Task.Delay(Timeout.Infinite, cancellationToken);
    }
}
