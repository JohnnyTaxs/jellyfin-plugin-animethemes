using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.AnimeThemes.Models;

namespace Jellyfin.Plugin.AnimeThemes;

/// <summary>
/// Decides which anime's themes go into which season folder.
/// </summary>
/// <remarks>
/// Jellyfin plays a season's own theme media on the season and its episodes, and the series' elsewhere. A season is
/// matched to AnimeThemes by its AniList ID, which the anime metadata providers set on every season (on a real library
/// 391 of 398 seasons had one, none an AniDB ID). A season whose anime are the series' own anime (season 1, usually)
/// gets no copy: it plays the series' themes already.
/// </remarks>
public static class SeasonThemePlanner
{
    /// <summary>
    /// Plans the themes of each season.
    /// </summary>
    /// <param name="seasons">The seasons of the library's series.</param>
    /// <param name="animeByAniList">The anime found on AnimeThemes for each AniList ID.</param>
    /// <param name="seriesOwnAnimeIds">For each series looked up in this run, the AnimeThemes IDs of its own anime.</param>
    /// <returns>Each season that gets themes of its own, with its anime.</returns>
    public static IReadOnlyList<(Guid SeasonId, Anime[] Anime)> Plan(
        IEnumerable<SeasonInfo> seasons,
        IReadOnlyDictionary<int, Anime[]> animeByAniList,
        IReadOnlyDictionary<Guid, IReadOnlySet<int>> seriesOwnAnimeIds)
    {
        var plan = new List<(Guid, Anime[])>();
        foreach (var season in seasons)
        {
            if (season.AniListId is not { } aniListId
                || animeByAniList.GetValueOrDefault(aniListId) is not { Length: > 0 } anime)
            {
                continue;
            }

            var isSeriesOwn = seriesOwnAnimeIds.TryGetValue(season.SeriesId, out var own)
                ? anime.All(a => own.Contains(a.Id))
                : season.IndexNumber == 1;
            if (isSeriesOwn)
            {
                continue;
            }

            plan.Add((season.Id, anime));
        }

        return plan;
    }
}
