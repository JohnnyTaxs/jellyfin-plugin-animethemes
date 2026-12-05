using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.AnimeThemes.Configuration;

/// <summary>
/// Plugin configuration.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Initializes a new instance of the <see cref="PluginConfiguration"/> class.
    /// </summary>
    public PluginConfiguration()
    {
        // set default options here
        DegreeOfParallelism = 1;
        ForceSync = false;
        RelatedAnime = RelatedAnimeMode.None;
        SeasonThemes = false;
        IncludeLibraries = "^.*$";
        ExcludeLibraries = string.Empty;

        AudioSettings = new MediaTypeConfiguration()
        {
            FetchType = FetchType.Single,
            IgnoreOverlapping = true,
            IgnoreThemesWithCredits = false,
            IgnoreOPs = false,
            IgnoreEDs = false,
            Volume = 0.5,
        };

        VideoSettings = new MediaTypeConfiguration()
        {
            FetchType = FetchType.None,
            IgnoreOverlapping = true,
            IgnoreThemesWithCredits = true,
            IgnoreOPs = false,
            IgnoreEDs = false,
            Volume = 0.0,
        };

        MovieSettings = new CollectionTypeConfiguration();
    }

    /// <summary>
    /// Gets or sets a string setting.
    /// </summary>
    public int DegreeOfParallelism { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the sync should enforce conformity.
    /// </summary>
    public bool ForceSync { get; set; }

    /// <summary>
    /// Gets or sets which other anime of the same AnimeThemes series (later seasons, movies...) add their themes to a
    /// series in the library.
    /// </summary>
    public RelatedAnimeMode RelatedAnime { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether each season gets its own themes in its folder, found by the season's
    /// AniList ID; Jellyfin plays them on the season and its episodes.
    /// </summary>
    public bool SeasonThemes { get; set; }

    /// <summary>
    /// Gets or sets a regex for libraries to consider.
    /// </summary>
    public string IncludeLibraries { get; set; }

    /// <summary>
    /// Gets or sets a regex for libraries to exclude from consideration.
    /// </summary>
    public string ExcludeLibraries { get; set; }

    /// <summary>
    /// Gets or sets the audio settings.
    /// </summary>
    public MediaTypeConfiguration AudioSettings { get; set; }

    /// <summary>
    /// Gets or sets the video settings.
    /// </summary>
    public MediaTypeConfiguration VideoSettings { get; set; }

    /// <summary>
    /// Gets or sets the download settings for the movie type.
    /// </summary>
    public CollectionTypeConfiguration MovieSettings { get; set; }
}
