using System.Collections.ObjectModel;
using MediaBrowser.Controller.Entities;

namespace Jellyfin.Plugin.AnimeThemes.Models;

/// <summary>
/// BaseItem and the corresponding anime object.
/// </summary>
/// <param name="Item">BaseItem object.</param>
/// <param name="Anime">Anime object.</param>
/// <param name="IsComplete">Whether every lookup for the item succeeded; when not, its existing themes must stay.</param>
public sealed record ItemWithAnime(BaseItem Item, ReadOnlyCollection<Anime> Anime, bool IsComplete = true);
