using System.Collections.ObjectModel;
using System.Linq;

namespace Jellyfin.Plugin.AnimeThemes.Models;

/// <summary>
/// Represents an anime, as returned by the AnimeThemes GraphQL API.
/// </summary>
/// <param name="Id">The primary key of the anime.</param>
/// <param name="Name">The romaji title of the anime.</param>
/// <param name="Slug">The URL slug of the anime.</param>
/// <param name="Year">The premiere year of the anime.</param>
/// <param name="Resources">External resources (AniDB, MAL, ...) linked to the anime.</param>
/// <param name="Themes">OP and ED themes of the anime.</param>
/// <param name="Format">The format (TV, TV_SHORT, MOVIE, OVA, ONA, SPECIAL), if known.</param>
/// <param name="SeriesSlugs">Slugs of the AnimeThemes series (franchises) the anime belongs to.</param>
public record Anime(
    int Id,
    string Name,
    string Slug,
    int? Year,
    Collection<Resource> Resources,
    Collection<AnimeTheme> Themes,
    string? Format = null,
    ReadOnlyCollection<string>? SeriesSlugs = null
)
{
    /// <summary>
    /// Gets the AniDB ID of this anime if available in payload.
    /// </summary>
    public int? AniDbId => Resources?.FirstOrDefault(it => it.Site == Sites.ANIDB)?.ExternalId;

    /// <summary>
    /// Checks if an AniDB ID belongs to this anime; AnimeThemes may link several.
    /// </summary>
    /// <param name="id">The AniDB ID.</param>
    /// <returns>Whether one of the anime's AniDB resources has this ID.</returns>
    public bool HasAniDbId(int id) => Resources?.Any(it => it.Site == Sites.ANIDB && it.ExternalId == id) == true;
}
