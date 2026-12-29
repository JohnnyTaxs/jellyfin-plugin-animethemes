# jellyfin-plugin-animethemes

Fork of EusthEnoptEron's AnimeThemes plugin for Jellyfin, installed on the owner's Jellyfin. GitHub
`JohnnyTaxs/jellyfin-plugin-animethemes` (the local remote is named `main`, not `origin`: `git remote`), branch `main`.

This repository is public. Private facts (the owner's server, library, logs) are in the owner's workstation repository,
`~/workstation/agents/on-demand/jellyfin-anime-plugins.md`: read it first, and never copy an address, a host, a user name
or an id from there into this repository, a pull request or a release.

## Changes and releases

- Work on a branch, open a pull request to `main` (`gh pr create`); CI runs the official Jellyfin build
  (`build.yaml`, reusable workflow pinned) and `dotnet test` (`test.yaml`). Markdown-only changes run no CI.
- A release is a tag `vX.Y.Z` on `main`, pushed **only with the owner's ok**: `publish.yaml` builds, checks that the
  tag matches the built version, publishes the GitHub release (notes from the `## X.Y.Z` section of `CHANGELOG.md`)
  and commits the new entry to `manifest.json` on `main` ("Update manifest for X.Y.Z.0").
  The catalog's changelog of that version is the `changelog` of `build.yaml` (read from the artifact's `meta.json`).
- Before tagging, the version must be the same in `build.yaml` (`version: "X.Y.Z.0"`, plus its `changelog`) and
  `Directory.Build.props`, with a `CHANGELOG.md` section. The CI artifact (`gh run download <run> -n build-artifact`)
  holds `animethemes_X.Y.Z.0.zip` with `meta.json`: check its version there.
- Jellyfin installs it from the manifest (`https://raw.githubusercontent.com/JohnnyTaxs/jellyfin-plugin-animethemes/main/manifest.json`).
  Jellyfin updates plugins by itself (by default at startup and every 24 hours): the ok for the tag is the ok for
  the owner's server and everybody else's.
- `publish.yaml` refuses a tag that is not on `main`, failing tests, or a DLL whose version differs from `build.yaml`.
  Actions are pinned by commit; Dependabot (`.github/dependabot.yml`) proposes updates, but not Jellyfin's packages:
  their version is the oldest server supported (`targetAbi`).

## Building and testing on the MacBook Air

- CI builds with .NET 10.0.x. Use Homebrew's SDK 10 (`dotnet@10`, keg-only, since 2026-12-05) to get CI's analyzers:
  `export DOTNET_ROOT=/opt/homebrew/opt/dotnet@10/libexec; D=/opt/homebrew/opt/dotnet@10/bin/dotnet;
  $D test Jellyfin.Plugin.AnimeThemes.Tests/Jellyfin.Plugin.AnimeThemes.Tests.csproj`. The default `dotnet` is SDK 11:
  it needs `DOTNET_ROLL_FORWARD=Major` for the tests and its analyzers flag more than 10.0.x (fix those, they are
  valid on 10 too).
- A live check against the real API: a file-based app (`dotnet run live.cs`) in the scratchpad with
  `#:project <path of the plugin csproj>`, `#:property RollForward=Major`, `#:property PublishAot=false` and
  `#:property JsonSerializerIsReflectionEnabledByDefault=true` (file-based apps disable reflection JSON by default).

## Rules for the code

- Never save or refresh a library item loaded earlier in the run: Jellyfin saves the whole instance, so an old copy
  overwrites what another refresh wrote meanwhile (8.3.2, seen on 2026-12-05). Reload it with
  `ILibraryManager.GetItemById(item.Id)` right before, and register theme files with
  `RefreshMetadata(new MetadataRefreshOptions(new DirectoryService(fileSystem)) { MetadataRefreshMode = None,
  ImageRefreshMode = None })`: Jellyfin 12 re-reads the extras (`RefreshedOwnedItems`) whatever the mode, and saves
  the item only when they changed (`ForceSave`), without running a provider.

## The AnimeThemes API

- The JSON:API (`api.animethemes.moe`) is deprecated (2026-07-27) and answers 503 to everything since mid-November
  2026. Since 8.1.0 the plugin uses the GraphQL API documented at https://api-docs.animethemes.moe/graphql/ :
  `https://rs.animethemes.moe/graphql` (Rust backend), query `filterAnimeByExternalSite(site: ANIDB, id: [...])`,
  at most 100 ids per query, 90 requests per minute, depth limit 15, complexity 200. Fields are camelCase
  (`themes`, `entries`, `videos { nodes }`, `resourcesV2`); enums are upper case (`OP`/`ED`/`IN`, overlap
  `NONE`/`TRANS`/`OVER`). `https://graphql.animethemes.moe/` is the older PHP GraphQL server with another schema
  (`findAnimeByExternalSite`, `animethemes`, `animethemeentries`): not the one documented.
- Later seasons (8.2.0, option `RelatedAnime`): the main query also reads `format` and `series { nodes { slug } }`;
  `FindSeriesMembers` reads up to 20 series per request with aliases (`s0: series(slug: $s0)`, slugs as variables),
  then the chosen siblings' themes come from `filterAnimeByExternalSite` by their AniDB ids. `RelatedAnimeSelector`
  decides (prefix of the base title, year, format, not a library item); `series.anime` is not paginated (Gundam: 49).
- Themes per season (8.3.0, option `SeasonThemes`): seasons carry AniList and MAL ids, not AniDB (owner's library,
  2026-12-05: 391/398 AniList); `FindByExternalId(Sites.ANILIST, ...)`, `SeasonThemePlanner` skips season 1 (the
  series' own anime). Jellyfin 12.4 plays a season's own `theme-music`/`backdrops` on the season and its episodes
  (`/Items/{id}/ThemeSongs?inheritFromParent=false`, verified on Laid-Back Camp S2), the series' elsewhere.
- Overlap filter (8.4.0): with "Ignore themes that overlap with episode" an anime whose videos are all `TRANS` got
  no theme (The Iceblade Sorcerer Shall Rule the World); option `TransitionsAsFallback` lets such an item take them.
  The log says why an item got nothing: "none of the N themes on AnimeThemes matches the filters". The site's anime
  page (`https://animethemes.moe/anime/<slug>`) shows each video's labels (`TRANS`, `OVER`, `NSFW`) when the API
  cannot be read from the laptop.
- Another theme plugin, JellyTheme (`PeterSlijkhuis/JellyTheme`), writes `theme.mp3`/`theme.m4a` into the item folder and
  skips any item that has a `theme-music` folder (even an empty one) or a `theme.*` file. Since 8.5.0 this plugin never
  touches `theme.mp3`.
- Media: `https://v.animethemes.moe/<basename>.webm`, `https://a.animethemes.moe/<basename>.ogg`; a `HEAD` answers 403,
  a `GET` works.
- Upstream news: `AnimeThemes/animethemes-api-docs` (commits), `AnimeThemes/animethemes-server-rust`.
- The original plugin (`EusthEnoptEron/jellyfin-plugin-animethemes`, Jellyfin 10.11, still on the dead JSON:API) has
  had no maintainer activity since 2026-02; PRs from September are unanswered. Issue #50 there (2026-12-05) explains
  the 503s and points users to this fork; contributing more waits on a reply.
- Season ids come from the owner's AnimeMultiSource fork (`~/development/jellyfin-plugin-AnimeMultiSource`): with its
  anime-lists API off (owner's privacy choice), 1.2.0.2+ maps seasons from Fribb (TVDB id + TVDB season). Wrong
  season ids there mean wrong themes per season here; a check of all seasons against AniList air dates found 33 wrong
  on 2026-12-05, all fixed.
- Theme folders and files take the item folder's permissions (8.3.1): a shared library may be
  `rwxrws---` for a group, and Jellyfin's container writes with umask 022.

## Writing and deleting files

- The temp folder and the media are usually on different file systems, where `File.Move` is a copy onto the final name:
  copy next to the target under a temporary name (`.animethemes-*.tmp`), then rename (8.5.0).
- Under "Enforce conformity" delete only on certainty: every lookup of the item and every download of that media
  type succeeded, each anime had themes, and the name is the plugin's own. A media type switched off goes only when the
  other one is off too or really has files.
- The same for a season whose series' themes replace its own: `HandleAsync` returns a `ThemesOutcome` per media type, and
  a series that failed or did not run has none, so its seasons lose nothing (8.5.1).
- Only a real file that starts like a media file proves that a theme is there (`IsMediaFile`, `FindExisting`): never a link,
  an empty or an unreadable file (8.5.1). A new output format has to be added to `IsMediaFile`, or its downloads fail;
  fake media in the tests start with `ID3`.
- Publish with `File.Move(..., overwrite: true)` right after an existence check: it is a rename. `overwrite: false`
  falls back to a copy onto the final name when the rename fails.
- The scheduled task runs 12 hours after its last run ended, so its hours drift. An unavailable API is one warning per
  run, "AnimeThemes lookup stopped: ..."; a failed lookup of later seasons is one per chunk of 50 items.
