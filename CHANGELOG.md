# Changelog

## 1.3.5.0 - 2026-12-27
- Overviews from MyAnimeList no longer end with "[Written by MAL Rewrite]". Use "Replace all metadata" to clean the ones already saved.

## 1.3.4.0 - 2026-12-27
- A season's community rating now comes from MyAnimeList, with AniList's as the fallback, as the series' rating already did: before, the two came from different sites and could not be compared. Use "Replace all metadata" to update the ratings already saved.

## 1.3.3.0 - 2026-12-26
- MyAnimeList data (ratings, descriptions, genres, studios, people, search) works again: it now comes from Tenrai (tenrai.org), a free unofficial API that needs no key. The previous source, Jikan, closed its public API on 1 October 2026, which also made refreshes slow. Your settings are kept; the settings page now says "MyAnimeList" instead of "Jikan".
- Tenrai's request limits are respected: when it asks to wait, every later request waits, and refusals are not retried but pause it after three in a row.
- When AniList has fewer than five people for a title, those added from MyAnimeList are the Japanese voice actors only, of up to 50 characters (main roles first, then the most liked on MyAnimeList), with their picture and the given name first as on AniList. Before, every dub's cast was added, without pictures.
- Episode stills no longer look at MyAnimeList: its thumbnails were very small and were never accepted. The order is TVDB, Kitsu, TMDB, and the separate "Jikan Episode Images" provider is gone.
- Specials (season 0) that still show the people or ids of a single special after the update to 1.3.2.0: Jellyfin keeps those also with "Replace all metadata", so remove them with "Edit metadata" on the season.

## 1.3.2.0 - 2026-12-26
- Specials (season 0) only get their name: they no longer take one special's dates, rating, genres, studios, people and tags. Values an earlier version wrote stay until a "Replace all metadata" refresh; people and ids stay even then (see 1.3.3.0).
- A corrected `.plexmatch` wins over the ids stored on the series for its seasons too, and its `tmdbid` now really wins over conflicting TVDB/IMDb ids.
- At the same place in a season, a TV entry is chosen before a film or OVA. AniList's sequel links, the last resort, no longer lead into side stories or count a short film as a season.
- Movies keep their AniDB, TMDb and IMDb ids after the first refresh with the anime-lists API off, so their tags come from AniDB again; a Kitsu, AniDB or TMDb id of a TV entry no longer identifies a movie.
- Series no longer get a TMDb movie id, and an episode's own TMDb, MAL or Kitsu id is no longer taken for its show's.
- Upcoming episodes: a number in the title ("Mob Psycho 100", "Kaiju No. 8") is not read as the season, the second half of a season continues its episode numbers, a special with the same number no longer hides an episode, and AnimeSchedule errors are logged and pause the requests.
- Episode titles and overviews fall back to English each on its own when TVDB's translation is incomplete.
- "MAL (Jikan) only" season overviews no longer fall back to AniList.
- AniList requests for series are retried when it asks to slow down, as for movies; cancelling a refresh stops the remaining requests and is no longer logged as an error.
- Artwork without a language is marked as such, the "Artwork Languages" setting is readable while typing, and changes to the movie artwork settings or to the anime-lists API apply without a restart.
- The plugin's series, season and episode providers come before Jellyfin's TMDb ones in libraries without a saved order.
- Image downloads only follow redirects to the allowed image hosts.

## 1.3.1.0 - 2026-12-26
- Series without a `.plexmatch` are identified again from the TVDB, TMDb, IMDb or Kitsu id Jellyfin stored on them, with the anime-lists API off too.
- Spin-offs that have their own TVDB series (Boruto, Naruto Shippuden) keep their own seasons and ids instead of taking the parent show's, also with a `.plexmatch` that only has an `anilistid`.
- Slow or failing sources: an AniList timeout no longer aborts the refresh of a season or episode, a failed AniList answer is no longer remembered as the show's first season, seasons are left alone while the Fribb list was never loaded, and TVDB or Fanart.tv being down no longer costs the other pictures.
- AniDB is not asked again for a day about an anime it gave no usable answer for.
- Jikan episode stills use the endpoint that has them, and one answer serves many episodes instead of one request each.
- "Refresh Recently-Aired Anime Tags" runs again for later seasons and reads fresh AniList data; its description now says that genres and status already set are kept.
- Episodes of a series without a TVDB id no longer look up an unrelated series.
- AnimeSchedule requests no longer grow with every refreshed series.

## 1.3.0.0 - 2026-12-05
- AniDB bans are waited out: a "banned" answer pauses AniDB for 24 hours (doubling up to 72 hours on a repeat ban) instead of 15 minutes, because asking again during a ban extends it. The pause survives a Jellyfin restart, logs one warning instead of one per item, and the last cached tags are used meanwhile. The same anime is never asked twice in a day, and the series and season providers no longer fetch it at the same time.
- Tags fall back to AniList (rank 60 or higher, no spoilers, same filter) when AniDB has none, and studios fall back to AniList's main studios when Jikan has none.
- Movies without a `.plexmatch` are identified from the Kitsu, AniDB, TMDb movie or IMDb id Jellyfin stored on them, through the Fribb mapping, with the anime-lists API off too; the movie Identify dialog accepts an AniDB id.
- Jikan pauses grow (10, 20, 40, 80, up to 120 minutes) while Jikan stays down, and an episode-image timeout is logged once, without a stack trace.
- Season overviews from AniList no longer show raw HTML.
- TVDB images given as a root-relative path (`/banners/...`) are no longer dropped on Linux.
- The plugin catalog now shows each version's changes instead of a link.

## 1.2.0.2 - 2026-12-05
- Without the anime-lists API, season AniList ids now come from Fribb's TVDB mapping (series TVDB id + TVDB season) before AniList's sequel chain, which looped on spin-offs (Slime, SAO, KONOSUBA…) and drifted by one where AniList splits a season into cours (Re:ZERO, Mushoku Tensei, Seven Deadly Sins…). A refresh with "replace all metadata" of the affected seasons rewrites their ids.

## 1.2.0.1 - 2026-10-27
- Movie artwork now goes through the image-host allowlist: AniList cover/banner and Fanart.tv movie URLs are filtered before they are returned, and AniList movie images download through the validating client.
- The Kitsu parental-rating fallback and the per-episode rating lookup now honor cancellation, and a cancelled request no longer counts as a Kitsu failure.

## 1.2.0.0 - 2026-10-27
- Merged upstream 1.1.0.5. Anime movies now have metadata from AniList/Jikan and images from Fanart.tv with the AniList cover/banner as fallback.
- Identification without a `.plexmatch` through the opt-in anime-lists API, plus an Identify button on series and movie pages that accepts AniList, MAL, TVDB, or TMDB ids. Off by default; a `.plexmatch` and ids already on the item still win.
- Series layout follows the API when enabled (Dragon Ball family, seasons split out of one long entry), and show/season/episode cards fill missing dates, runtime, original title, parental rating, genres, studios, people, and AniDB tags.
- Parental rating now falls back from Jikan to Kitsu.
- Settings survive catalog updates: the plugin reads and writes its own settings file, keeps a backup, and deletes stale version folders after startup.
- Upstream fixes: cast saving no longer fails on `UNIQUE constraint failed: Peoples.Id`, the season provider no longer crashes for virtual seasons of unidentified series, AniDB's empty tag answers are re-asked after 6 hours, AniList 429s on movie lookups are retried, and series TVDB/IMDb ids fall back to the mapping.
- Fork work kept: the TVDB → Jikan/MAL → Kitsu → TMDB episode-still chain with the standalone Jikan provider, TMDB v3 key or v4 Bearer token and `.plexmatch` `tmdbid`, AniList → Jikan/MAL → Kitsu Identify fallbacks without the API, 30-day bounded caches, per-record Fribb parsing with truncation guards, cancellation, image-host allowlisting, per-series AnimeSchedule gating, and release validation.

## 1.1.0.4 - 2026-10-20
- TMDB now accepts a v4 Read Access Token (starts with `eyJ`) and sends it as an `Authorization: Bearer` header; existing v3 API keys still use the query string.
- AniList media/season/root caches are capped at 5,000 entries and people at 20,000, with the same caps applied when restoring the persistent cache; AniDB is capped at 5,000. The AniList cache lifetime is now 30 days, and the weekly tag-refresh task also trims the caches.
- Fribb mappings are parsed record by record, so one malformed row no longer rejects the whole list. A download with fewer than 1,000 usable mappings, or less than half the previous count, is rejected so a truncated response cannot replace a good mapping set.
- Cancellation now flows through AniDB and AniList requests (including rate-limit waits and response reads) from series/season metadata, artwork, and AnimeSchedule refreshes.
- AnimeSchedule upcoming-episode refreshes are gated per series, so the post-refresh queue and the scheduled task cannot process the same series concurrently; the second run skips instead of duplicating virtual episodes.

## 1.1.0.3 - 2026-10-20
- Fixed episode stills for seasons after the first: season-specific MAL/Kitsu IDs are resolved instead of the season 1 root ID, and TVDB episode-image failures now fall through to Jikan/MAL, Kitsu, and TMDB.
- Manual Identify now works for series without a `.plexmatch`: selected AniList, MAL, Kitsu, or TMDB IDs resolve to the matching series and season metadata.
- Explicit `anilistid`/`malid` hints in `.plexmatch` now override conflicting TVDB/IMDb/TMDB hints.
- Specials no longer inherit one OVA's season IDs, name, or overview; season overview/image fallbacks are limited to the seasons they actually describe.
- Configuration fixes: unsupported title data sources are removed, the default backdrop aspect ratio accepts exact 16:9 images, clearing the AniDB rate limit no longer fails the save, and Fanart key/language changes apply without a restart.
- Exclusion handling now works for case-insensitive macOS paths and for virtual seasons matched by any provider ID.
- External API hardening: bounded season walks and AniDB request serialization, TVDB continuation-host validation, image-host allowlists, Jikan 429 handling, retry-after clamping, and incomplete TVDB lists are no longer cached.
- Provider ordering is explicit so anime providers run before Jellyfin's core providers; AnimeSchedule updates no longer block the refresh pipeline.
- Release engineering: validates all version fields plus GUID/ABI/framework consistency, generates `meta.json`, uses CHANGELOG notes, rejects re-tagging an existing release, and validates the manifest before publishing it.

## 1.1.0.2 - 2026-10-20
- Fixed remote-search artwork: the AniList covers in Jellyfin's Identify dialog could fail to load because the metadata providers threw `NotImplementedException` from `GetImageResponse`. They now proxy the image with a 30-second timeout.
- Dispose HTTP responses and request content in the AniList, AniDB, and TVDB clients and in the Jikan episode lookup, avoiding socket/handle leaks during long scans and image refreshes.
- Fribb TMDb mapping now falls through to the `movie` id when the `tv` array is present but empty.

## 1.1.0.1 - 2026-10-20
- Merged upstream v1.1.0.0 (webbster64): Jikan outage handling, Fribb TMDb movie-id parsing, runtime parsing, folder exclusions, and the English original-title option. Thanks to @doogalbeez, @Soitora, and @CommanderBubble for the upstream work.
- Jikan requests now time out after 15 seconds; after 3 failures in a row Jikan is skipped for 10 minutes and AniList data is used instead. Manual search and episode-still lookups share the same timeout, rate limit, and pause state.
- Fribb mappings that store TMDb movie ids as arrays (for example `{"movie": [372058]}`) no longer crash metadata lookup.
- Jikan runtimes such as `1 hr 46 min` are read as 106 minutes instead of 46.
- New **Excluded folders** setting: skips metadata, artwork, upcoming episodes, and automatic tag refreshes for the listed folders, including virtual seasons.
- New **English** option for the Original Title field.
- Kept the standalone Jikan episode-image provider and brought it under the same Jikan timeout, rate limit, pause state, and folder exclusions as the TVDB fallback chain.
- Fixed swapped labels in the Title Field dropdown.
- Kept the fork's multi-provider episode stills (`TVDB -> Jikan/MAL -> Kitsu -> TMDB`), manual search fallbacks, TMDB API key, and `.plexmatch` `tmdbid` support.
- Release engineering: version is defined once, packages are validated to exclude Jellyfin server assemblies, and the catalog manifest now keeps older versions instead of replacing them.

## 1.0.7.6 - 2026-09-14
- Resolve episode IDs and season/episode numbers from the episode path and series `.plexmatch` when Jellyfin does not attach provider IDs during image refresh.

## 1.0.7.4 - 2026-09-12
- Exclude Jellyfin server assemblies from the release archive so `IHasWebPages` and other plugin interfaces resolve against the server's assemblies.

## 1.0.7.3 - 2026-09-12
- Keep the legacy `AnimeMultiSource` configuration-page route while displaying the friendly `Anime Multi Source` name, restoring Jellyfin v12 configuration-page discovery.

## 1.0.7.2 - 2026-09-12
- Align runtime plugin and configuration-page names with the Jellyfin catalog identity so the Configure button is exposed.

## 1.0.7.1 - 2026-09-12
- Preserve compatible Anime Multi Source settings when upgrading from a package with a legacy configuration filename.

## 1.0.7.0 - 2026-09-12
- Fork release targeting Jellyfin 12 / net10.0.
- Added robust manual search fallbacks through Jikan/MAL and Kitsu when AniList is unavailable.
- Added TVDB, Jikan/MAL, Kitsu, and optional TMDB episode image fallback ordering.
- Added optional TMDB API key support with conservative rate limiting and HTTP 429 retries.
- Made `.plexmatch` ID resolution explicit for TVDB, IMDb, TMDB, AniList, and MAL identifiers.

## 1.0.6.14 - 2026-08-10
- Fixed AnimeSchedule Upcoming skipping multi-season anime with a newer season not yet foldered locally (e.g. Re:Zero's part 4): now detects a confirmed next season via AniList's strict `SEQUEL` relation and creates the missing season/episodes for it.
- Fixed a duplicate/`TBA`-episode bug caused by an unreliable episode lookup (`season.Children` instead of a real `GetEpisodes()` query).
- Fixed a compounding bug where a wrongly-created virtual season got reused as "the current season" on the next run, building an even-more-wrong one on top of it each time.
- Fixed wrong season numbers for franchises where AniList's sequel-relation hop count doesn't match real-world season numbering (e.g. a "Part 2" cour split that doesn't get its own season number) - the season number is now derived from AnimeSchedule's own route naming instead, handling both `-4` and `-2nd-season` style routes.
- Fixed episodes landing in the wrong season for franchises where AniList doesn't split seasons the same way local folders do - a real, already-foldered season is now always preferred over a guessed number.
- Stopped gating AnimeSchedule checks on `Series.Status == Ended`: that field is TVDB/Jikan-sourced and unreliable for anime, and was observed skipping a currently-airing show entirely.
- Fixed `Series.Status` defaulting to "Not yet released" for a title already in the library whenever Jikan/MAL had no usable status data; now falls back to AniList's own status, with a safer "Continuing" default if both come up empty.
- Fixed `Series.Status` showing "Ended" for a franchise whose first season finished years ago while a later season is currently airing - now checks AniList's latest known season in the sequel chain before settling on Ended.
- New scheduled task, "Refresh Recently-Aired Anime Tags": re-checks tags/genres/status about a week, then again about 3 months, after a series' last episode was added, since AniDB/MAL community tagging takes time to catch up after a new season starts airing.

## 1.0.6.5 - 2026-08-10
- Self-heals stale plugin version folders: Jellyfin's plugin updater installs a new version alongside the old one instead of replacing it ([jellyfin/jellyfin#12959](https://github.com/jellyfin/jellyfin/issues/12959)), which can cause both to load at once and break configuration load/save, requiring a manual SSH cleanup after every update. This plugin now deletes its own stale version folders automatically on startup.
- Recovers your configuration directly from disk instead of silently resetting it to defaults if it ever does hit that type-cast conflict.
- README updated to cover AnimeSchedule.net setup, `.plexmatch` `anilistid`/`malid` overrides, localized season folders, the scheduled task, and this fix.

## 1.0.6.4 - 2026-08-10
- Fixed the actual reason AnimeSchedule virtual episodes never showed up in Upcoming: they were never persisted (`AddChild` alone only updates the in-memory tree) and had no explicit `Id`. Fixed to match `jellyfin-plugin-tvdb`'s own approach.
- Stopped TVDB from immediately overwriting the correct air date on new virtual episodes (the previous persistence fix used `QueueRefresh`, which re-triggers the full metadata-provider pipeline including TVDB - now persisted directly instead).
- Creates a virtual Season 1 when a series has no season yet (Sonarr doesn't create a season folder until its first episode airs - exactly when Upcoming is most useful).
- Episode names are now `TBA` instead of a fabricated `Episode N`; extended the timetable lookahead from 2 to 4 weeks.
- New scheduled task ("Refresh AnimeSchedule Upcoming Episodes", every 8 hours by default) that walks the whole library independent of series refreshes, to catch schedule delays/reschedules between refreshes.
- Fixed `AnimeMultiSourceProvider` caching plugin configuration once at startup instead of re-reading it on every call.

## 1.0.6.1 - 2026-08-09
- Merged PR #15 (fix malformed TMDB provider IDs from Fribb mappings), PR #12 (Romaji original title option), and PR #13 (README clarification) - thanks @Soitora!
- `.plexmatch` now accepts `anilistid`/`malid` overrides so titles Fribb hasn't cross-referenced to a TVDB/IMDb id yet can still resolve.
- Backfill missing AniDB/Kitsu/AniSearch/LiveChart ids from `manami-project/anime-offline-database` when Fribb's own list doesn't have them yet.
- Season folders named in other languages (e.g. French "Saison 1") now resolve instead of being skipped; numbered season titles follow Jellyfin's configured display language; TVDB episode translations follow the library's metadata language instead of always English.
- New optional AnimeSchedule.net integration: populates Jellyfin's "Upcoming" tab with real sub/dub-aware air dates (Sub/Dub/Combined), and serves as an extra title/overview/id fallback when Jikan/AniList/Fribb come up short. Fully opt-in via a personal API key in plugin settings.
- Fixed a bug where the plugin cached its configuration once at startup and silently ignored settings changes made afterward without a full process restart.

## 1.0.4.9 - 2026-06-16
- Enhanced `AnimeMapping` to robustly handle `themoviedb_id` field from Fribb anime-lists (supports numbers, strings, and nested `{"tv": ..., "movie": ...}` objects) via new `PreferredTmdbId` property.
- Fixed title fallback to respect configured language preference (PR #6 by @theflanman). Thanks for the contribution!
- Cleaned up tag filtering by adding deprecated/low-quality tags to be ignored

## 1.0.4.8 - 2026-01-27
- Accept Fribb anime-lists `tvdb_id` field (with legacy `thetvdb_id` fallback) so TVDB mappings load again and .plexmatch lookups resolve.

## 1.0.4.7 - 2025-12-30
- Rebuild with the True Beauty manual mapping included and assembly/file versions at 1.0.4.7.

## 1.0.4.6 - 2025-12-30
- Add a manual mapping override for "True Beauty (2024)" (AniList 152184 / MAL 57192) to cover missing TVDB/IMDb in Fribb.

## 1.0.4.5 - 2025-12-29
- Rebuild with corrected manifest checksum so Jellyfin auto-update installs cleanly.

## 1.0.4.4 - 2025-12-28
- Walk backwards through AniList PREQUEL relations (using year proximity and duration heuristics, with long-episode exceptions) to pick the correct starting AniList ID when Fribb maps to a later sequel (fixes Initial D being labeled as "Fourth Stage").

## 1.0.4.3 - 2025-12-28
- When mapping points to a sequel/spin-off, prefer the root AniList media for titles/overview only if it’s not on the override list and its year is closer to the .plexmatch year (keeps Ranking of Kings/Dragon Ball overrides and year-sensitive matches like FM Ghost intact).

## 1.0.4.2 - 2025-12-27
- Force-refresh AniList season details (relations + duration) when a sequel link is missing, and refresh non-TV nodes during traversal to ensure movie hops lead to the next TV season. This should resolve KonoSuba S3 IDs without manual intervention.

## 1.0.4.1 - 2025-12-27
- Include AniList duration on relation nodes to strengthen movie-to-season traversal and keep AniList/MAL IDs on downstream seasons (e.g., KonoSuba S3).

## 1.0.4.0 - 2025-12-27
- Refine AniList relation traversal: score sequel/side-story/alternative links and formats (TV/TV_SHORT/ONA/OVA/MOVIE) and walk through movies using duration heuristics to reach the next TV season, keeping AniList/MAL IDs instead of falling back.
- Ensure season traversal build matches release version to avoid mixed-version loads.

## 1.0.3.9 - 2025-12-27
- Treat AniList entries with duration <= 60 minutes (or known long-episode exceptions like Initial D Third Stage) as season candidates when walking sequel chains, so season provider keeps AniList/MAL IDs even when a movie sits between TV seasons.

## 1.0.3.8 - 2025-12-27
- Follow AniList sequel chains through movies/OVAs to find the next TV season, preventing season-name fallback when a film sits between seasons (e.g., KonoSuba S3).
- Keep numbered season titles even if AniList has no season detail, avoiding TVDB names when using "Season {number}".

## 1.0.3.7 - 2025-12-27
- Version bump to publish the latest fixes.

## 1.0.3.6 - 2025-12-22
- Defer all Dragon Ball seasons to TVDB/other providers to avoid broken AniList chains and incorrect season names.

## 1.0.3.5 - 2025-12-22
- When a title is in the override list, skip AniList root realignment entirely (keeps per-show IDs/names for overrides like Dragon Ball Daima).

## 1.0.3.4 - 2025-12-22
- Add mapping overrides for Dragon Ball entries and Ranking of Kings: Treasure Chest of Courage to prevent ID swaps.

## 1.0.3.3 - 2025-12-22
- Keep season-specific mappings when AniList root differs (prevents ID swaps on sequels like Treasure Chest of Courage).

## 1.0.3.2 - 2025-12-22
- Allow ONA titles to use Jikan data (fixes missing rating/title for Japan Sinks: 2020).

## 1.0.3.1 - 2025-12-22
- Aggregate AniDB tags across all mapped TV seasons for the series.
- Populate season tags from AniDB per season mapping (no genre fallback).

## 1.0.3.0 - 2025-12-21
- Append an AMS rating label to the displayed rating line.

## 1.0.2.2 - 2025-12-21
- Skip processing when .plexmatch is missing; log a clear banner and exit.

## 1.0.2.1 - 2025-12-18
- Avoid false-positive AniDB ban detection on valid XML responses.

## 1.0.2.0 - 2025-12-18
- Set assembly version to match plugin version.
- Use cached AniDB tags even when AniDB is rate-limited.

## 1.0.1.6 - 2025-12-18
- Use cached AniDB tags even when AniDB is rate-limited.

## 1.0.1.5 - 2025-12-18
- Fix season artwork lookups by prioritizing series TVDB IDs for seasons.

## 1.0.1.4 - 2025-12-18
- Guard against configuration load failures during multi-version plugin updates.

## 1.0.1.3 - 2025-12-18
- Fix external URL labels by splitting providers per service.
- Ensure season sort title is always set and enforce sort ordering.
- Set season index number for consistent season artwork lookups.
- Add Fanart.tv language tagging, optional language override, and size probing.

## 1.0.1.1 - 2025-11-29
- Prefer TV mappings over OVA duplicates in Fribb anime lists to avoid mis-linking (e.g., Future Diary now maps to the TV entry).

## 1.0.1.0 - 2025-11-29
- Add TVDB poster/banner/logo/clearart fallback when Fanart.tv has no series art.
- Reuse the TVDB series payload across season lookups to avoid duplicate API calls.
- Fix TVDB backdrop type handling so backgrounds are detected correctly.

## 1.0.0.0 - 2025-11-28
- Initial release targeting Jellyfin 10.11.2 ABI.
