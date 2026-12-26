using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.AnimeThemes.Configuration;
using Jellyfin.Plugin.AnimeThemes.Models;

namespace Jellyfin.Plugin.AnimeThemes;

/// <summary>
/// Picks, among the anime of the same AnimeThemes series, the later entries of the same show.
/// </summary>
/// <remarks>
/// An AnimeThemes series is a whole franchise: besides the seasons it holds spin-offs (Railgun next to Index,
/// Vigilantes next to My Hero Academia), crossovers (Isekai Quartet) and remakes. A related anime is kept only when
/// its romaji title starts with the base title of the library's anime (without season markers or subtitle), it
/// premiered the same year or later, and its format is wanted by the mode. This is a heuristic: a spin-off named like
/// "base title + something" passes it (Gundam Seed next to Gundam, Love Live! Sunshine!! next to Love Live!). On 217 series of a real library this kept
/// every later season and none of the spin-offs and crossovers listed above.
/// </remarks>
public static class RelatedAnimeSelector
{
    private static readonly TimeSpan _regexTimeout = TimeSpan.FromSeconds(1);

    // Season markers at the end of a title: "2nd Season", "Season 2", "Part 2", "II", "2", "Final Season"...
    private static readonly Regex _seasonMarker = new(
        @"\s+((1st|2nd|3rd|[4-9]th|first|second|third|final)\s+(season|cour)\b.*|season\s*\d+.*|part\s*\d+.*|(ii|iii|iv|v|vi|[1-9])\s*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        _regexTimeout);

    // A subtitle after ": ", "! " or "? ", and a trailing "!" or "?": "Mushoku Tensei: Isekai Ittara Honki Dasu".
    private static readonly Regex _subtitle = new(@"([:!?]\s.*|[!?]+)$", RegexOptions.CultureInvariant, _regexTimeout);

    private static readonly Regex _titleSuffix = new(@"\s+\((?:\d{4}|TV)\)(?=\s|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, _regexTimeout);

    // Apart from the suffix above: "Show (TV) (2024)" has both.
    private static readonly Regex _titleYear = new(@"\s\((?<year>\d{4})\)(?=\s|$)", RegexOptions.CultureInvariant, _regexTimeout);

    private static readonly Regex _spaces = new(@"\s+", RegexOptions.CultureInvariant, _regexTimeout);

    private static readonly HashSet<string> _seasonFormats = new(StringComparer.Ordinal) { "TV", "TV_SHORT" };

    /// <summary>
    /// Selects the members of the anime's series that are later entries of the same show.
    /// </summary>
    /// <param name="anime">The anime found for the library item.</param>
    /// <param name="members">The members of the anime's series.</param>
    /// <param name="mode">Which kinds of entries to keep.</param>
    /// <param name="libraryAniDbIds">AniDB IDs of all the library's items: those have their own themes already.</param>
    /// <returns>The related anime to add, each once.</returns>
    public static IEnumerable<SeriesMember> Select(Anime anime, IEnumerable<SeriesMember> members, RelatedAnimeMode mode, IReadOnlySet<int> libraryAniDbIds)
    {
        if (mode == RelatedAnimeMode.None)
        {
            return [];
        }

        var prefix = BaseTitle(anime.Name);
        var titleYear = GetTitleYear(anime.Name);
        if (prefix.Length == 0)
        {
            return [];
        }

        return members
            .Where(m => m.Id != anime.Id)
            .Where(m => m.AniDbId is { } id && !libraryAniDbIds.Contains(id) && m.AllAniDbIds?.Any(libraryAniDbIds.Contains) != true)
            .Where(m => mode == RelatedAnimeMode.LaterSeasonsAndSpecials || (m.Format is { } format && _seasonFormats.Contains(format)))
            .Where(m => anime.Year is not { } year || m.Year is not { } memberYear || memberYear >= year)
            .Where(m =>
            {
                if (titleYear is not { } year)
                {
                    return true;
                }

                return m.Year is { } memberYear && memberYear >= year;
            })
            .Where(m => GetTitleYear(m.Name) is not { } remake || remake == titleYear || remake == anime.Year)
            .Where(m => IsSameShow(Normalize(m.Name), prefix))
            .DistinctBy(m => m.Id);
    }

    /// <summary>
    /// Gets the part of a title shared by all the seasons of a show: lower case, without season marker and subtitle.
    /// </summary>
    /// <param name="title">A romaji title.</param>
    /// <returns>The base title.</returns>
    public static string BaseTitle(string title)
    {
        var withoutSeason = _seasonMarker.Replace(Normalize(title), string.Empty).Trim();
        var withoutSubtitle = _subtitle.Replace(withoutSeason, string.Empty).Trim();

        // "IS: Infinite Stratos" would become "is", a prefix of too many titles: keep the subtitle then.
        return withoutSubtitle.Length >= 4 || withoutSubtitle.Length == withoutSeason.Length ? withoutSubtitle : withoutSeason;
    }

    // The base title, alone or followed by something that is not the rest of a longer word ("Kanon", "Kanonball").
    private static bool IsSameShow(string title, string prefix)
        => title.StartsWith(prefix, StringComparison.Ordinal)
            && (title.Length == prefix.Length || !char.IsLetterOrDigit(title[prefix.Length]) || !char.IsLetterOrDigit(prefix[^1]));

    private static int? GetTitleYear(string title)
    {
        var match = _titleYear.Match(title);
        return match.Success && int.TryParse(match.Groups["year"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var year)
            ? year
            : null;
    }

    private static string Normalize(string title)
    {
        var normalized = _spaces.Replace(title.Replace("½", "1/2", StringComparison.Ordinal).Trim(), " ");
        return _titleSuffix.Replace(normalized, string.Empty).ToLowerInvariant();
    }
}
