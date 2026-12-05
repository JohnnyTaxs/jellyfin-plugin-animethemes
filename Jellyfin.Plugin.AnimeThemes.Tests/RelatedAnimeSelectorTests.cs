using System.Collections.ObjectModel;
using Jellyfin.Plugin.AnimeThemes.Configuration;
using Jellyfin.Plugin.AnimeThemes.Models;
using Xunit;

namespace Jellyfin.Plugin.AnimeThemes.Tests;

public sealed class RelatedAnimeSelectorTests
{
    private static Anime Main(int id, string name, int year, int aniDbId)
        => new(id, name, "s", year, new Collection<Resource>([new Resource(1, aniDbId, Sites.ANIDB)]), [], "TV");

    private static SeriesMember Member(int id, string name, string format, int year, int? aniDbId = null)
        => new(id, name, format, year, aniDbId ?? id + 1000);

    private static string[] Pick(Anime main, RelatedAnimeMode mode, int[] library, params SeriesMember[] members)
        => RelatedAnimeSelector.Select(main, members, mode, library.ToHashSet()).Select(m => m.Name).ToArray();

    [Theory]
    [InlineData("Shingeki no Kyojin", "shingeki no kyojin")]
    [InlineData("Shingeki no Kyojin Season 3 Part 2", "shingeki no kyojin")]
    [InlineData("Mushoku Tensei: Isekai Ittara Honki Dasu", "mushoku tensei")]
    [InlineData("Kono Subarashii Sekai ni Shukufuku wo!", "kono subarashii sekai ni shukufuku wo")]
    [InlineData("Boku no Hero Academia 2nd Season", "boku no hero academia")]
    [InlineData("Overlord IV", "overlord")]
    [InlineData("IS: Infinite Stratos", "is: infinite stratos")]
    [InlineData("86", "86")]
    [InlineData("Re:Zero kara Hajimeru Isekai Seikatsu", "re:zero kara hajimeru isekai seikatsu")]
    public void BaseTitleDropsSeasonMarkersAndSubtitles(string title, string expected)
    {
        Assert.Equal(expected, RelatedAnimeSelector.BaseTitle(title));
    }

    [Fact]
    public void LaterSeasonsKeepsTvSeasonsOfTheSameShowOnly()
    {
        var main = Main(1, "Shingeki no Kyojin", 2013, 9541);

        var picked = Pick(
            main,
            RelatedAnimeMode.LaterSeasons,
            [9541],
            Member(2, "Shingeki no Kyojin Season 2", "TV", 2017),
            Member(3, "Shingeki no Kyojin: The Final Season", "TV", 2020),
            Member(4, "Shingeki no Kyojin Movie 1: Guren no Yumiya", "MOVIE", 2014),
            Member(5, "Shingeki! Kyojin Chuugakkou", "TV", 2015),
            new SeriesMember(6, "Shingeki no Kyojin Season 2", "TV", 2017, null));

        Assert.Equal(["Shingeki no Kyojin Season 2", "Shingeki no Kyojin: The Final Season"], picked);
    }

    [Fact]
    public void SpecialsModeAddsMoviesAndOvasOfTheSameShow()
    {
        var main = Main(1, "Shingeki no Kyojin", 2013, 9541);

        var picked = Pick(
            main,
            RelatedAnimeMode.LaterSeasonsAndSpecials,
            [9541],
            Member(2, "Shingeki no Kyojin Season 2", "TV", 2017),
            Member(4, "Shingeki no Kyojin Movie 1: Guren no Yumiya", "MOVIE", 2014),
            Member(7, "Shingeki no Kyojin OVA", "OVA", 2013));

        Assert.Equal(["Shingeki no Kyojin Season 2", "Shingeki no Kyojin Movie 1: Guren no Yumiya", "Shingeki no Kyojin OVA"], picked);
    }

    [Fact]
    public void SpinOffsCrossoversAndEarlierRemakesStayOut()
    {
        var index = Main(1, "Toaru Majutsu no Index", 2008, 5975);

        var picked = Pick(
            index,
            RelatedAnimeMode.LaterSeasonsAndSpecials,
            [5975, 6460],
            Member(2, "Toaru Majutsu no Index II", "TV", 2010),
            Member(3, "Toaru Kagaku no Railgun S", "TV", 2013),
            Member(4, "Toaru Kagaku no Accelerator", "TV", 2019),
            Member(5, "Isekai Quartet", "TV", 2019),
            Member(6, "Toaru Majutsu no Index (Remake)", "TV", 2001));

        Assert.Equal(["Toaru Majutsu no Index II"], picked);
    }

    [Fact]
    public void RelatedAnimeThatAreLibraryItemsOfTheirOwnAreNotAddedTwice()
    {
        var main = Main(1, "Kono Subarashii Sekai ni Shukufuku wo!", 2016, 11261);

        var picked = Pick(
            main,
            RelatedAnimeMode.LaterSeasons,
            [11261, 2002],
            Member(2, "Kono Subarashii Sekai ni Shukufuku wo! 2", "TV", 2017, aniDbId: 2002),
            Member(3, "Kono Subarashii Sekai ni Shukufuku wo! 3", "TV", 2024));

        Assert.Equal(["Kono Subarashii Sekai ni Shukufuku wo! 3"], picked);
    }

    [Fact]
    public void NoneSelectsNothing()
    {
        var main = Main(1, "Overlord", 2015, 10816);

        Assert.Empty(Pick(main, RelatedAnimeMode.None, [10816], Member(2, "Overlord II", "TV", 2018)));
    }
}
