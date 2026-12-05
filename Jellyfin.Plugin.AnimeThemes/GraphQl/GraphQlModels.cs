using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.AnimeThemes.GraphQl;

// Wire format of the AnimeThemes GraphQL API (https://api-docs.animethemes.moe/graphql/).
// Enums are read as strings, so a value the plugin does not know yet (a new site, theme type or overlap)
// does not break the deserialization of a whole chunk; AnimeThemesApi maps them to the domain models.
// The records are small and only describe one JSON document, so they share this file.
#pragma warning disable SA1402, SA1649

/// <summary>A GraphQL request body.</summary>
internal sealed record GraphQlRequest(
    [property: JsonPropertyName("query")] string Query,
    [property: JsonPropertyName("variables")] IReadOnlyDictionary<string, object> Variables);

/// <summary>A GraphQL response.</summary>
/// <typeparam name="T">Type of the <c>data</c> member.</typeparam>
internal sealed record GraphQlResponse<T>(
    [property: JsonPropertyName("data")] T? Data,
    [property: JsonPropertyName("errors")] IReadOnlyList<GraphQlError>? Errors);

/// <summary>One error of a GraphQL response.</summary>
internal sealed record GraphQlError(
    [property: JsonPropertyName("message")] string? Message);

/// <summary>Data of the filterAnimeByExternalSite query.</summary>
internal sealed record FilterAnimeData(
    [property: JsonPropertyName("filterAnimeByExternalSite")] IReadOnlyList<GqlAnime>? Anime);

internal sealed record GqlAnime(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("slug")] string? Slug,
    [property: JsonPropertyName("year")] int? Year,
    [property: JsonPropertyName("title")] GqlTitle? Title,
    [property: JsonPropertyName("resourcesV2")] IReadOnlyList<GqlResource>? Resources,
    [property: JsonPropertyName("themes")] IReadOnlyList<GqlTheme>? Themes,
    [property: JsonPropertyName("format")] string? Format = null,
    [property: JsonPropertyName("series")] GqlSeriesConnection? Series = null);

internal sealed record GqlSeriesConnection(
    [property: JsonPropertyName("nodes")] IReadOnlyList<GqlSeries>? Nodes);

internal sealed record GqlSeries(
    [property: JsonPropertyName("slug")] string? Slug,
    [property: JsonPropertyName("anime")] GqlSeriesAnimeConnection? Anime);

internal sealed record GqlSeriesAnimeConnection(
    [property: JsonPropertyName("nodes")] IReadOnlyList<GqlAnime>? Nodes);

internal sealed record GqlTitle(
    [property: JsonPropertyName("romaji")] string? Romaji);

internal sealed record GqlResource(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("site")] string? Site,
    [property: JsonPropertyName("externalId")] int? ExternalId);

internal sealed record GqlTheme(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("type")] string? Type,
    [property: JsonPropertyName("sequence")] int? Sequence,
    [property: JsonPropertyName("slug")] string? Slug,
    [property: JsonPropertyName("group")] GqlThemeGroup? Group,
    [property: JsonPropertyName("entries")] IReadOnlyList<GqlEntry>? Entries);

internal sealed record GqlThemeGroup(
    [property: JsonPropertyName("name")] string? Name);

internal sealed record GqlEntry(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("version")] int? Version,
    [property: JsonPropertyName("episodes")] string? Episodes,
    [property: JsonPropertyName("nsfw")] bool Nsfw,
    [property: JsonPropertyName("spoiler")] bool Spoiler,
    [property: JsonPropertyName("videos")] GqlVideoConnection? Videos);

internal sealed record GqlVideoConnection(
    [property: JsonPropertyName("nodes")] IReadOnlyList<GqlVideo>? Nodes);

internal sealed record GqlVideo(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("basename")] string? Basename,
    [property: JsonPropertyName("filename")] string? Filename,
    [property: JsonPropertyName("source")] string? Source,
    [property: JsonPropertyName("overlap")] string? Overlap,
    [property: JsonPropertyName("nc")] bool Nc,
    [property: JsonPropertyName("link")] string? Link,
    [property: JsonPropertyName("audio")] GqlAudio? Audio);

internal sealed record GqlAudio(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("filename")] string? Filename,
    [property: JsonPropertyName("path")] string? Path,
    [property: JsonPropertyName("mimetype")] string? MimeType,
    [property: JsonPropertyName("link")] string? Link);
#pragma warning restore SA1402, SA1649
