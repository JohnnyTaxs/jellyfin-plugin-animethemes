namespace Jellyfin.Plugin.AnimeThemes.Models;

/// <summary>
/// Represents an external resource of an anime, such as its AniDB entry.
///
/// For site types, see <see cref="Sites"/>.
/// </summary>
/// <param name="Id">The primary key of the resource.</param>
/// <param name="ExternalId">The ID of the anime on the external site.</param>
/// <param name="Site">The external site, as named by the API's <c>ResourceSite</c> enum.</param>
public record Resource(
    int Id,
    int ExternalId,
    string Site
);
