namespace Jellyfin.Plugin.AnimeThemes.Models;

/// <summary>
/// An anime that belongs to an AnimeThemes series (a franchise: its seasons, movies, spin-offs...).
/// </summary>
/// <param name="Id">The primary key of the anime.</param>
/// <param name="Name">The romaji title of the anime.</param>
/// <param name="Format">The format (TV, TV_SHORT, MOVIE, OVA, ONA, SPECIAL), if known.</param>
/// <param name="Year">The premiere year, if known.</param>
/// <param name="AniDbId">The anime's AniDB ID, if AnimeThemes links one.</param>
public record SeriesMember(int Id, string Name, string? Format, int? Year, int? AniDbId);
