namespace Jellyfin.Plugin.AnimeThemes.Models;

/// <summary>
/// What a run did for one item: a media type is complete when every lookup answered and every theme wanted is there.
/// </summary>
/// <param name="AudioComplete">Whether the theme songs are complete.</param>
/// <param name="VideoComplete">Whether the theme videos are complete.</param>
public sealed record ThemesOutcome(bool AudioComplete, bool VideoComplete);
