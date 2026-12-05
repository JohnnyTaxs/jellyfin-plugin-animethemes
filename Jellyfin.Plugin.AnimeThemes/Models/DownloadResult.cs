namespace Jellyfin.Plugin.AnimeThemes.Models;

/// <summary>
/// Outcome of downloading one theme file.
/// </summary>
internal enum DownloadResult
{
    /// <summary>
    /// The file was already there.
    /// </summary>
    Exists,

    /// <summary>
    /// The file was downloaded and converted.
    /// </summary>
    Downloaded,

    /// <summary>
    /// The download or the conversion failed; nothing was written.
    /// </summary>
    Failed
}
