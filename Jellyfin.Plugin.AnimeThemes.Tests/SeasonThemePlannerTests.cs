using System.Collections.ObjectModel;
using Jellyfin.Plugin.AnimeThemes.Models;
using Xunit;

namespace Jellyfin.Plugin.AnimeThemes.Tests;

public sealed class SeasonThemePlannerTests
{
    private static readonly Guid _series = Guid.NewGuid();

    private static Anime AnimeWithId(int id) => new(id, "A" + id, "a", 2000, [], new Collection<AnimeTheme>());

    private static SeasonInfo Season(int index, int? aniList) => new(Guid.NewGuid(), _series, index, aniList);

    [Fact]
    public void LaterSeasonsGetTheirAnimeAndSeasonOneKeepsTheSeriesThemes()
    {
        var s1 = Season(1, 100);
        var s2 = Season(2, 200);
        var s3 = Season(3, 300);
        var anime = new Dictionary<int, Anime[]> { [100] = [AnimeWithId(1)], [200] = [AnimeWithId(2)], [300] = [AnimeWithId(3)] };
        var own = new Dictionary<Guid, IReadOnlySet<int>> { [_series] = new HashSet<int> { 1 } };

        var plan = SeasonThemePlanner.Plan([s1, s2, s3], anime, own);

        Assert.Equal([s2.Id, s3.Id], plan.Select(p => p.SeasonId));
        Assert.Equal(2, plan[0].Anime.Single().Id);
    }

    [Fact]
    public void SeasonsWithoutAniListIdOrWithoutAnimeAreSkipped()
    {
        var noId = Season(2, null);
        var notFound = Season(3, 300);
        var anime = new Dictionary<int, Anime[]> { [300] = [] };

        Assert.Empty(SeasonThemePlanner.Plan([noId, notFound], anime, new Dictionary<Guid, IReadOnlySet<int>>()));
    }

    [Fact]
    public void WithoutTheSeriesLookupSeasonOneIsSkippedByNumber()
    {
        var s1 = Season(1, 100);
        var s2 = Season(2, 200);
        var anime = new Dictionary<int, Anime[]> { [100] = [AnimeWithId(1)], [200] = [AnimeWithId(2)] };

        var plan = SeasonThemePlanner.Plan([s1, s2], anime, new Dictionary<Guid, IReadOnlySet<int>>());

        Assert.Equal([s2.Id], plan.Select(p => p.SeasonId));
    }

    [Fact]
    public void ASeasonOneThatIsADifferentAnimeThanTheSeriesStillGetsItsThemes()
    {
        // Jellyfin's "Season 1" may be another AnimeThemes entry than the series' AniDB id (a split cour, a remake).
        var s1 = Season(1, 100);
        var anime = new Dictionary<int, Anime[]> { [100] = [AnimeWithId(7)] };
        var own = new Dictionary<Guid, IReadOnlySet<int>> { [_series] = new HashSet<int> { 1 } };

        Assert.Single(SeasonThemePlanner.Plan([s1], anime, own));
    }

    [Fact]
    public void ASeasonWhoseAnimeCameWithoutThemesIsNotCertainToPlayTheSeriesThemes()
    {
        var s1 = Season(1, 100);
        var own = new Dictionary<Guid, IReadOnlySet<int>> { [_series] = new HashSet<int> { 1 } };
        var withThemes = AnimeWithId(1) with { Themes = [new AnimeTheme(1, ThemeType.OP, 1, null, "OP1", [])] };

        Assert.Empty(SeasonThemePlanner.PlayingTheSeriesThemes([s1], new Dictionary<int, Anime[]> { [100] = [AnimeWithId(1)] }, own));
        Assert.Equal([s1.Id], SeasonThemePlanner.PlayingTheSeriesThemes([s1], new Dictionary<int, Anime[]> { [100] = [withThemes] }, own));
    }
}
