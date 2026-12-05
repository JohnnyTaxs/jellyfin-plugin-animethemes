using System;

namespace Jellyfin.Plugin.AnimeThemes.Models;

/// <summary>
/// A season of a series in the library, as far as season themes need it.
/// </summary>
/// <param name="Id">The season's item ID.</param>
/// <param name="SeriesId">The item ID of its series.</param>
/// <param name="IndexNumber">The season number (0 for specials), if known.</param>
/// <param name="AniListId">The season's AniList ID, if its metadata has one.</param>
public sealed record SeasonInfo(Guid Id, Guid SeriesId, int? IndexNumber, int? AniListId);
