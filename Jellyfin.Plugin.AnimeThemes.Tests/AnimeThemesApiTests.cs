using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.AnimeThemes.Exceptions;
using Jellyfin.Plugin.AnimeThemes.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.AnimeThemes.Tests;

public sealed class AnimeThemesApiTests
{
    private static string AnimeJson(int id, int? aniDbId, string themes = "[]")
    {
        var resources = aniDbId is null
            ? "[{\"id\":99,\"site\":\"MAL\",\"externalId\":1}]"
            : $"[{{\"id\":{id},\"site\":\"ANIDB\",\"externalId\":{aniDbId}}},{{\"id\":98,\"site\":\"X\",\"externalId\":null}}]";
        return $"{{\"id\":{id},\"slug\":\"s{id}\",\"year\":2000,\"title\":{{\"romaji\":\"n{id}\"}},\"resourcesV2\":{resources},\"themes\":{themes}}}";
    }

    private static string Data(params string[] anime) => "{\"data\":{\"filterAnimeByExternalSite\":[" + string.Join(",", anime) + "]}}";

    private static AnimeThemesApi CreateApi(FakeFactory factory, TimeSpan? minInterval = null)
        => new(factory, NullLogger.Instance, minInterval ?? TimeSpan.Zero, TimeProvider.System);

    private sealed class FakeFactory(Func<HttpRequestMessage, string, HttpResponseMessage> responder) : IHttpClientFactory
    {
        public FakeFactory(Func<string, string> body)
            : this((_, request) => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body(request), Encoding.UTF8, "application/json")
            })
        {
        }

        public List<(HttpMethod Method, string Path, string Body)> Requests { get; } = [];

        public HttpClient CreateClient(string name) => new(new FakeHandler(this, responder)) { BaseAddress = new Uri("https://example.test") };

        private sealed class FakeHandler(FakeFactory owner, Func<HttpRequestMessage, string, HttpResponseMessage> responder) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
                owner.Requests.Add((request.Method, request.RequestUri!.PathAndQuery, body));
                return responder(request, body);
            }
        }
    }

    [Fact]
    public async Task EmptyIdListDoesNotCallApi()
    {
        var factory = new FakeFactory(_ => Data());
        using var api = CreateApi(factory);

        var result = await api.FindByAniDbId([]);

        Assert.Empty(result);
        Assert.Empty(factory.Requests);
    }

    [Fact]
    public async Task PostsOneGraphQlQueryWithTheIdsAsVariables()
    {
        var factory = new FakeFactory(_ => Data());
        using var api = CreateApi(factory);

        await api.FindByAniDbId([10, 20, 10]);

        var request = Assert.Single(factory.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/graphql", request.Path);
        using var body = JsonDocument.Parse(request.Body);
        Assert.Contains("filterAnimeByExternalSite(site: $site, id: $ids)", body.RootElement.GetProperty("query").GetString(), StringComparison.Ordinal);
        Assert.Equal([10, 20], body.RootElement.GetProperty("variables").GetProperty("ids").EnumerateArray().Select(e => e.GetInt32()));
        Assert.Equal("ANIDB", body.RootElement.GetProperty("variables").GetProperty("site").GetString());
    }

    [Fact]
    public async Task RefusesMoreIdsThanTheApiAccepts()
    {
        using var api = CreateApi(new FakeFactory(_ => Data()));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await api.FindByAniDbId(Enumerable.Range(1, AnimeThemesApi.MaxIdsPerRequest + 1)));
    }

    [Fact]
    public async Task ReturnsEntryForEveryRequestedIdAndGroupsDuplicates()
    {
        var factory = new FakeFactory(_ => Data(AnimeJson(1, 10), AnimeJson(2, 10), AnimeJson(3, null)));
        using var api = CreateApi(factory);

        var result = await api.FindByAniDbId([10, 20]);

        Assert.Equal(2, result[10].Length);
        Assert.Empty(result[20]);
    }

    [Fact]
    public async Task MapsThemesEntriesVideosAndAudio()
    {
        const string Themes = """
            [
              {"id":1,"type":"OP","sequence":1,"slug":"OP1","group":null,"entries":[
                {"id":11,"version":1,"episodes":"1-12","nsfw":false,"spoiler":true,"videos":{"nodes":[
                  {"id":111,"basename":"Show-OP1.webm","filename":"Show-OP1","source":"BD","overlap":"TRANS","nc":true,
                   "link":"https://v.animethemes.moe/Show-OP1.webm",
                   "audio":{"id":1111,"filename":"Show-OP1","path":"2009/Summer/Show-OP1.ogg","mimetype":"audio/ogg","link":"https://a.animethemes.moe/Show-OP1.ogg"}},
                  {"id":112,"basename":"Show-OP1-NCBD.webm","filename":"Show-OP1-NCBD","source":"SOMETHING_NEW","overlap":"SOMETHING_NEW","nc":false,
                   "link":"https://v.animethemes.moe/Show-OP1-NCBD.webm","audio":null},
                  {"id":113,"basename":"broken.webm","filename":"broken","source":"BD","overlap":"NONE","nc":true,"link":null,"audio":null}
                ]}}
              ]},
              {"id":2,"type":"ED","sequence":null,"slug":"ED","group":{"name":"English Dub"},"entries":[
                {"id":21,"version":2,"episodes":null,"nsfw":true,"spoiler":false,"videos":{"nodes":[]}}
              ]},
              {"id":3,"type":"IN","sequence":1,"slug":"IN1","group":null,"entries":[]}
            ]
            """;
        using var api = CreateApi(new FakeFactory(_ => Data(AnimeJson(7, 10, Themes))));

        var anime = Assert.Single((await api.FindByAniDbId([10]))[10]);

        Assert.Equal("n7", anime.Name);
        Assert.Equal(10, anime.AniDbId);
        Assert.Equal([ThemeType.OP, ThemeType.ED], anime.Themes.Select(t => t.Type));

        var op = anime.Themes[0];
        Assert.Equal(1, op.Sequence);
        var entry = Assert.Single(op.Entries);
        Assert.True(entry.Spoiler);
        Assert.Equal(2, entry.Videos.Count);

        var video = entry.Videos[0];
        Assert.Equal("Show-OP1", video.Filename);
        Assert.Equal(VideoSource.BD, video.Source);
        Assert.Equal(OverlapType.Transition, video.Overlap);
        Assert.True(video.Creditless);
        Assert.Equal("https://v.animethemes.moe/Show-OP1.webm", video.Link);
        Assert.Equal("https://a.animethemes.moe/Show-OP1.ogg", video.Audio!.Link);
        Assert.Equal("Show-OP1", video.Audio.Filename);

        var unknown = entry.Videos[1];
        Assert.Null(unknown.Source);
        Assert.Equal(OverlapType.Over, unknown.Overlap);
        Assert.Null(unknown.Audio);

        var ed = anime.Themes[1];
        Assert.Equal("English Dub", ed.Group);
        Assert.True(Assert.Single(ed.Entries).Nsfw);
    }

    [Fact]
    public async Task ToleratesMissingFields()
    {
        using var api = CreateApi(new FakeFactory(_ => "{\"data\":{\"filterAnimeByExternalSite\":[{\"id\":1,\"slug\":\"a\"}]}}"));

        var result = await api.FindByAniDbId([10]);

        Assert.Empty(result[10]);
    }

    [Fact]
    public async Task GraphQlErrorsAreNotTransient()
    {
        using var api = CreateApi(new FakeFactory(_ => "{\"data\":null,\"errors\":[{\"message\":\"Query is too complex.\"}]}"));

        var e = await Assert.ThrowsAsync<AnimeThemesApiException>(async () => await api.FindByAniDbId([10]));

        Assert.False(e.IsTransient);
        Assert.Contains("Query is too complex.", e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.BadGateway, true)]
    [InlineData(HttpStatusCode.NotFound, false)]
    public async Task HttpErrorsSayWhetherTheyAreTransient(HttpStatusCode status, bool transient)
    {
        using var api = CreateApi(new FakeFactory((_, _) => new HttpResponseMessage(status) { Content = new StringContent("<html>nginx</html>") }));

        var e = await Assert.ThrowsAsync<AnimeThemesApiException>(async () => await api.FindByAniDbId([10]));

        Assert.Equal(transient, e.IsTransient);
        Assert.Contains($"HTTP {(int)status}", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NetworkErrorsAreTransient()
    {
        using var api = CreateApi(new FakeFactory((_, _) => throw new HttpRequestException("Connection refused")));

        var e = await Assert.ThrowsAsync<AnimeThemesApiException>(async () => await api.FindByAniDbId([10]));

        Assert.True(e.IsTransient);
    }

    [Fact]
    public async Task HtmlInsteadOfJsonIsNotTransient()
    {
        using var api = CreateApi(new FakeFactory(_ => "<html>maintenance</html>"));

        var e = await Assert.ThrowsAsync<AnimeThemesApiException>(async () => await api.FindByAniDbId([10]));

        Assert.False(e.IsTransient);
    }

    [Fact]
    public async Task MapsFormatAndSeriesOfTheAnime()
    {
        const string Anime = """{"id":1,"slug":"a","year":2013,"format":"TV","title":{"romaji":"A"},"resourcesV2":[{"id":1,"site":"ANIDB","externalId":10}],"series":{"nodes":[{"slug":"franchise"}]},"themes":[]}""";
        using var api = CreateApi(new FakeFactory(_ => Data(Anime)));

        var anime = Assert.Single((await api.FindByAniDbId([10]))[10]);

        Assert.Equal("TV", anime.Format);
        Assert.Equal(["franchise"], anime.SeriesSlugs!);
    }

    [Fact]
    public async Task FindsSeriesMembersInBatchesWithSlugsAsVariables()
    {
        var factory = new FakeFactory(body =>
        {
            using var doc = JsonDocument.Parse(body);
            var parts = doc.RootElement.GetProperty("variables").EnumerateObject().Select(v =>
                $"\"{v.Name}\":{{\"slug\":\"{v.Value.GetString()}\",\"anime\":{{\"nodes\":[" +
                $"{{\"id\":1,\"slug\":\"m\",\"format\":\"TV\",\"year\":2017,\"title\":{{\"romaji\":\"{v.Value.GetString()} 2\"}},\"resourcesV2\":[{{\"id\":5,\"site\":\"ANIDB\",\"externalId\":42}}]}}]}}}}");
            return "{\"data\":{" + string.Join(",", parts) + "}}";
        });
        using var api = CreateApi(factory);

        var slugs = Enumerable.Range(0, AnimeThemesApi.MaxSeriesPerRequest + 1).Select(i => $"slug-{i}").ToArray();
        var members = await api.FindSeriesMembers(slugs);

        Assert.Equal(2, factory.Requests.Count);
        Assert.DoesNotContain("slug-0", JsonDocument.Parse(factory.Requests[0].Body).RootElement.GetProperty("query").GetString(), StringComparison.Ordinal);
        Assert.Equal(slugs.Length, members.Count);
        var member = Assert.Single(members["slug-3"]);
        Assert.Equal(new SeriesMember(1, "slug-3 2", "TV", 2017, 42), member);
    }

    [Fact]
    public async Task FindsAnimeByAniListIdAndGroupsByThatId()
    {
        const string Anime = """{"id":7,"slug":"s2","year":2021,"title":{"romaji":"Show 2"},"resourcesV2":[{"id":1,"site":"ANIDB","externalId":15000},{"id":2,"site":"ANILIST","externalId":104459}],"themes":[]}""";
        var factory = new FakeFactory(_ => Data(Anime));
        using var api = CreateApi(factory);

        var result = await api.FindByExternalId(Sites.ANILIST, [104459, 1]);

        using var body = JsonDocument.Parse(Assert.Single(factory.Requests).Body);
        Assert.Equal("ANILIST", body.RootElement.GetProperty("variables").GetProperty("site").GetString());
        Assert.Equal(7, Assert.Single(result[104459]).Id);
        Assert.Empty(result[1]);
    }

    [Fact]
    public async Task SpacesConsecutiveRequests()
    {
        var interval = TimeSpan.FromMilliseconds(300);
        using var api = CreateApi(new FakeFactory(_ => Data()), interval);

        var watch = Stopwatch.StartNew();
        await api.FindByAniDbId([1]);
        await api.FindByAniDbId([2]);
        await api.FindByAniDbId([3]);

        Assert.True(watch.Elapsed >= 2 * interval - TimeSpan.FromMilliseconds(20), $"took {watch.Elapsed}");
    }
}
