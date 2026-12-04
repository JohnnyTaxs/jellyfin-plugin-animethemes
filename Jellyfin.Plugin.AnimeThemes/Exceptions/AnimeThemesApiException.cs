using System;

namespace Jellyfin.Plugin.AnimeThemes.Exceptions;

/// <summary>
/// The AnimeThemes API could not answer a lookup: it is down or rate limited (<see cref="IsTransient"/>,
/// after the retries), or it refused the query.
/// </summary>
public class AnimeThemesApiException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="AnimeThemesApiException"/> class.
    /// </summary>
    public AnimeThemesApiException()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AnimeThemesApiException"/> class.
    /// </summary>
    /// <param name="message">The message.</param>
    public AnimeThemesApiException(string message)
        : base(message)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AnimeThemesApiException"/> class.
    /// </summary>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The inner exception.</param>
    public AnimeThemesApiException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AnimeThemesApiException"/> class.
    /// </summary>
    /// <param name="message">The message.</param>
    /// <param name="isTransient">Whether the API is unavailable (down, overloaded, rate limited) rather than refusing the query.</param>
    /// <param name="innerException">The inner exception.</param>
    public AnimeThemesApiException(string message, bool isTransient, Exception? innerException = null)
        : base(message, innerException)
    {
        IsTransient = isTransient;
    }

    /// <summary>
    /// Gets a value indicating whether the API is unavailable (down, overloaded, rate limited, timing out)
    /// rather than refusing the query; a later run may succeed.
    /// </summary>
    public bool IsTransient { get; }
}
