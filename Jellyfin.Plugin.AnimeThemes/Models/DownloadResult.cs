namespace Jellyfin.Plugin.AnimeThemes.Models;

/// <summary>
/// Outcome of downloading one theme file.
/// </summary>
internal enum DownloadResult
{
    /// <summary>
    /// The file was already there and looks like a media file.
    /// </summary>
    Exists,

    /// <summary>
    /// The file was downloaded and converted.
    /// </summary>
    Downloaded,

    /// <summary>
    /// The theme is not there for certain: the download or the conversion failed, or what has its name is a link or no
    /// media file. Nothing was written.
    /// </summary>
    Failed
}
