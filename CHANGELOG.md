# Changelog

## 8.5.1 - No theme deleted too early

All of this is about "Enforce conformity"; a run in which everything arrives cleans up as before.

- A season that plays its series' themes loses its own old ones only when the series' run was complete: with one of two
  downloads failed, a lookup unanswered or an anime without themes in the answer, they went all the same.
- With audio on and videos off, an old video of the series was enough to delete the season's videos although the audio had
  not arrived (and the other way round). Now the kind that is on has to be there.
- A link is never a replacement: with the series' `theme-music` linked to the season's folder, the only file there was
  deleted. A linked theme folder, or a link under the name of a wanted theme, stays, and nothing is deleted because of it.
  Nor is anything deleted for the series' themes in a season whose folder is a link; one linked to a series' folder is
  left out altogether.
- A theme counts as there only when it starts like a media file. An empty one is downloaded again; any other is left alone,
  with a warning in the log, and nothing is deleted because of it.
- A conversion that ends without an error but writes nothing is a failed download, not a theme.

## 8.5.0 - Safer files

What gets deleted ("Enforce conformity"):

- `theme.mp3` in an item's folder is never deleted any more: the README said only this plugin's own files are, but that
  one went too, whoever had made it.
- When the lookup of the later seasons fails or its answer lacks one of them, their themes stay (they were deleted and
  downloaded again at a later run). The same when an anime comes back without any theme. "Don't download" still removes.
- Videos are not removed because only audio is wanted now (or the other way round) until the wanted ones are there.
- Only `<name>__<0-100>.mp3/.webm` counts as this plugin's own: a file like `song__2026.mp3` is safe.
- When a season's AniList id is corrected to the series' own anime, the themes of the wrong anime are removed, once
  the series has its own to play instead.
- A `theme-music` or `backdrops` folder that is a link is left alone: nothing written, deleted or changed behind it.
- Movies that share one folder are skipped: Jellyfin reads no themes there, and they deleted each other's. So are any
  other items that end up in the same folder.

Downloads:

- A theme gets its name only when complete. Between two file systems (the temp folder and a NAS share) the old "move" was
  a copy, and one that stopped half way left a broken theme that counted as valid. A broken file from an older version
  must be deleted by hand; the next run downloads it again.
- A file that appears under the theme's name during the download is kept, not replaced.
- 30 minutes for a whole theme: the old limit ended with the response headers, and a stalled download blocked the task.
  (A network share that hangs can still block it: that is up to the operating system.)
- The theme folder is created only for a finished file, and an item's folder that disappeared is not created again.
- Themes written before a run is cancelled are registered.
- Audio: a video without audio no longer hides another video of the same theme that has it.

Lookups:

- Titles with `(TV)` or a year find their later seasons (Black Clover, the Ranma 1/2 remake), by Zenrac (#14). A remake
  with another year in its title is not a later season. The match is still a comparison of titles: a spin-off whose title
  starts with the show's (Gundam Seed next to Gundam) passes it.
- An anime with several AniDB ids is recognised by any of them.
- A chunk of items the API refuses no longer stops the others, unless a second one is refused.
- Season 1 gets its own themes when the series certainly has none.
- `Retry-After: 0` no longer turns the retries into a burst.

Settings and task:

- Without "Enforce conformity", movies are checked against the movie settings (they were against the series').
- The configuration page accepts regular expressions only .NET understands, after asking; one too slow is a logged error.
- The task's progress includes the seasons. Its description no longer promises a run after every library scan.

Releases: version 7.0.2 (built for .NET 10, offered to Jellyfin 10.11) is no longer in the catalog. A release now needs the
tests, a tag on `main` and the same version in the DLL; the workflow's actions are pinned.

## 8.4.0 - Transitions as a fallback

- New option per media type, "If nothing is left, use themes that fade into the episode" (off by default). With
  "Ignore themes that overlap with episode", an anime whose themes on AnimeThemes are all transitions (TRANS: a few
  seconds of the episode at the start or end) got no theme at all: The Iceblade Sorcerer Shall Rule the World has
  only TRANS versions. With the option on, such an item takes the transitions; versions with the episode over the
  theme (OVER) are still ignored, and an item with at least one theme that passes the filters keeps only those.

## 8.3.2 - No stale metadata after a run

- The task loads the series and seasons when it starts, and registered the new theme files by refreshing that copy,
  up to an hour later. Jellyfin saves the whole instance it refreshes, so the run wrote back metadata another refresh
  had replaced in the meantime: on 2026-12-05 AnimeMultiSource 1.3.0.0 removed HTML from 22 overviews at 14:01 and
  this task restored the old ones at 14:11-14:13. The item is now reloaded from the library right before, and only
  its extras (theme-music, backdrops) are re-read: no metadata provider and no image refresh runs any more.

## 8.3.1 - Permissions of theme folders

- Jellyfin's container writes with umask 022, so new `theme-music` and `backdrops` folders were `rwxr-xr-x` even in a
  library whose folders are `rwxrws---` for a shared group: the group could not change or delete the themes, and
  other users could read them. Theme folders now take the mode of the series' or season's folder (with its setgid
  bit) and theme files the same without execute bits. Every run aligns the folders and files this plugin owns;
  anything owned by someone else is left alone.

## 8.3.0 - Themes per season

- New option "Themes per season" (off by default): each season gets the themes of its own anime in its folder
  (`Season 02/theme-music`, `Season 02/backdrops`). Jellyfin plays a season's own themes on the season and its
  episodes, and the series' themes elsewhere (checked on Jellyfin 12.4). The anime is found by the season's AniList
  id, which the anime metadata providers set on seasons (391 of 398 seasons of a real library; none had an AniDB id),
  so Jellyfin's own season numbering decides (Re:ZERO "Season 3" is "2nd Season Part 2"). Season 1, whose anime is
  the series' own, keeps the series' themes. Specials (season 0) get themes when their AniList id matches.
- With "Enforce conformity", turning the option off removes the season themes again (only files this plugin wrote).
- The API client looks anime up by any external site (`filterAnimeByExternalSite` with the site as a variable).
- On a library of 398 seasons: 134 seasons get their own themes, 374 themes.

## 8.2.1 - Single theme picks

Seen on the first runs of 8.2.0 with "Single theme" for audio and video:

- With "Themes of other seasons" on, the single theme of a series could become a later season's (Laid-Back Camp got
  the season 2 OP, High School DxD the BorN OP). The series' own anime now come first; a later season only fills in
  when none of the series' own themes passes the filters.
- 8.2.0 added a small penalty per version to prefer v1; across themes it made an ED win over an OP that only has a
  v2 passing the filters (Black Bullet, Cautious Hero, Engage Kiss, Kemono Michi). The version now only breaks ties
  between versions of the same theme, so the choice is again the one of 8.1.0.
- With "Enforce conformity", the next run puts the previous themes back.

## 8.2.0 - Later seasons, safer cleanup, theme versions

Ideas taken from the fork by MrGameVlogger (GPL v3, like this one), rewritten for this code base.

- With "Enforce conformity", obsolete theme files are removed only after the new ones downloaded: a failed download
  (CDN error, ffmpeg error) keeps the existing themes until the next run, instead of leaving the item without themes.
- A file or folder that cannot be listed or deleted, or a failed metadata refresh, is a warning for that item, no
  longer an error that ends it; a failed download that was already retried is one line without stack trace.
- New option per media type, "Download every version of a theme": every version (v1, v2, ...) of each theme instead of
  the best one. Versions that share an audio track download it once. With the option off, ties now go to v1.
- The task logs the items it skips: without an AniDB id, already with themes (when "Enforce conformity" is off), not
  on AnimeThemes, and for each item when AnimeThemes has no theme or none matches the filters.
- New option "Themes of other seasons" (off by default): a series in Jellyfin usually carries the AniDB id of its
  first season; the themes of the same show's later TV seasons (and, if chosen, its movies, OVAs, ONAs and specials)
  are added from its AnimeThemes series. A related anime is kept when its romaji title starts with the base title
  (without season marker or subtitle), it premiered the same year or later, and it is not a library item of its own,
  so spin-offs and crossovers (Railgun next to Index, Isekai Quartet, Vigilantes next to My Hero Academia) stay out.
  Series only, not movies. On a library of 217 series: 85 gain later seasons, 462 themes (97 and 584 with specials).
- README: the licence is the GNU GPL v3 (it said MIT).

## 8.1.0 - AnimeThemes GraphQL API

The AnimeThemes JSON:API (`api.animethemes.moe`) was deprecated in July 2026 and has answered 503 to every request since
mid-November 2026, so no theme was found any more.

- Look up anime through the GraphQL API (`https://rs.animethemes.moe/graphql`, `filterAnimeByExternalSite`), still by
  AniDB ID in chunks of 50. Media are still downloaded from `v.animethemes.moe` and `a.animethemes.moe`.
- Stay within the API's rate limit (90 requests per minute): at most one query per second.
- Retry network errors, timeouts (30 s per attempt), 408, 429 and 5xx answers four times with exponential backoff and
  jitter, honouring `Retry-After` (capped at two minutes).
- When the API is unavailable or refuses the query, the scheduled task logs one warning for the run and skips the
  remaining lookups, instead of an error with stack trace for every chunk.
- Insert songs (`IN`) are ignored: the plugin fetches OPs and EDs.

## 8.0.0 - Jellyfin 12.2

**Breaking:** requires Jellyfin 12.2 or newer (.NET 10). Stay on 6.x for Jellyfin 10.11.

- Target Jellyfin 12.2 (`targetAbi` 12.2.0.0) and .NET 10.
- `ForceSync` now re-evaluates items that already have themes, so changing volume or fetch type takes effect.
- Failed or cancelled downloads no longer leave corrupt files that were treated as valid; ffmpeg output goes to a temp file and is moved into place on success, and ffmpeg is killed on cancellation.
- ForceSync cleanup only deletes files created by this plugin (`<name>__<volume>.mp3/.webm`).
- One failing item or API chunk no longer aborts the whole task.
- Every library item sharing an AniDB ID is processed, using themes from all matching anime.
- The AnimeThemes API is paginated; empty lookups skip the request; responses are disposed.
- Invalid library regexes, parallelism of 0 and out-of-range volumes are handled instead of crashing the task.
- Downloads use a dedicated HTTP client with a long timeout, retries and a User-Agent.
- Polly retries dispose failed responses and honor `Retry-After` dates.
- Config page: no crash on a missing movie configuration, regex validation, dark-theme friendly tabs.
- Release workflow: pinned build workflow, explicit target framework, tag validation, manifest version taken from the built artifact.
- Added unit tests for the API client.

## 7.0.2 / 7.0.1 / 7

Fork releases. **Do not use:** the 7.0.2 package was built for .NET 10 but advertised ABI 10.11.3 and its manifest version did not match the plugin version. Fixed in 8.0.0.

- Remove `System.Linq.Async` and process chunks with `await foreach`.
- Publish releases and manifest from this repository's GitHub Actions.

## 6.0.0 and earlier

Upstream releases by EusthEnoptEron: batched AnimeThemes requests, Polly retry handling, movie support, library include/exclude filters, ForceSync, audio and video downloads.
