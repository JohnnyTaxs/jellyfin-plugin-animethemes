namespace Jellyfin.Plugin.AnimeThemes.Configuration;

/// <summary>
/// Which other anime of the same AnimeThemes series add their themes to a series in the library.
/// </summary>
public enum RelatedAnimeMode
{
    /// <summary>
    /// Only the anime with the series' own AniDB ID.
    /// </summary>
    None,

    /// <summary>
    /// Also the later TV seasons of the same show (season 2, Part 2, II...).
    /// </summary>
    LaterSeasons,

    /// <summary>
    /// Also the later seasons, movies, OVAs, ONAs and specials of the same show.
    /// </summary>
    LaterSeasonsAndSpecials
}
