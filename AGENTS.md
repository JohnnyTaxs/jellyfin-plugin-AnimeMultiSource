# AGENTS.md

## What this repository is

A Jellyfin 12 plugin that supplies anime metadata, tags, artwork, people, episode stills, and upcoming episodes from AniList, AniDB, MyAnimeList (Tenrai), TVDB, Kitsu, TMDB, Fanart.tv, Fribb mappings, and `.plexmatch` files.

This is JohnnyTaxs' fork of `webbster64/jellyfin-plugin-AnimeMultiSource`. It targets Jellyfin `12.0.0.0` / `net10.0` only; the upstream `jellyfin-10.11` branch is not maintained here. Keep upstream-compatible behavior unless a fork-specific fix requires otherwise.

## Stack and compatibility

- C# / .NET 10 (`net10.0`), nullable enabled.
- Jellyfin ABI `12.0.0.0`.
- Jellyfin assemblies are compile-time references only and must never be shipped in the plugin zip.
- `global.json` pins an SDK version with `rollForward: latestMinor`.
- Unit tests: `Jellyfin.Plugin.AnimeMultiSource.Tests/` (xUnit, in the solution) covers pure logic: Fribb record parsing and season placement, `SeasonEntryResolver.FromMapping`/`FromFranchise`, `.plexmatch` parsing, `ImageUrlValidator`, description/season-folder/duration parsing, path exclusion. Tests make no network calls and need no Jellyfin server. The plugin exposes its internals to it (`InternalsVisibleTo` in the plugin csproj). Verification is build, tests, package validation, and GitHub Actions.

## Repository map

- `Jellyfin.Plugin.AnimeMultiSource/Plugin.cs`: plugin entry point, configuration, startup cleanup.
- `Jellyfin.Plugin.AnimeMultiSource/PluginServiceRegistrator.cs`: DI registration and hosted services.
- `Jellyfin.Plugin.AnimeMultiSource/Constants.cs`: provider IDs, URLs, cache names, plugin metadata.
- `Configuration/PluginConfiguration.cs`: persisted settings and defaults.
- `Configuration/configPage.html`: embedded configuration UI. Field IDs here must match the load/save code.
- `Providers/AnimeMultiSourceProvider.cs`: series metadata provider and manual search.
- `Providers/AnimeSeasonProvider.cs`: season metadata, season-number resolution, exclusions.
- `Providers/AnimeMultiSourceService.cs`: series metadata orchestration and title/overview fallbacks.
- `Providers/TvdbEpisodeProvider.cs`: episode metadata.
- `Providers/TvdbEpisodeImageProvider.cs`: episode stills: TVDB → Kitsu → TMDB.
- `Providers/ApiService.cs`: AniList/AniDB/MAL/Kitsu access, rate limiting, caching, people, tagging.
- `Providers/AnimeListMapper.cs`: Fribb mapping load, ID lookup, offline backfill.
- `Providers/TvdbApiClient.cs`, `FanartClient.cs`: TVDB and Fanart.tv clients.
- `Providers/AnimeScheduleClient.cs`: AnimeSchedule.net API client.
- `Providers/AnimeScheduleMissingEpisodeProvider.cs`: queues series after refresh.
- `Providers/AnimeScheduleRefreshTask.cs`: scheduled whole-library refresh.
- `Providers/AnimeScheduleUpcomingEpisodeUpdater.cs`: shared refresh logic and per-series gate.
- `Providers/AnimeTagRefreshTask.cs`: rechecks recently aired series and trims provider caches.
- `.github/workflows/build.yml`: build and package validation on pushes/PRs.
- `.github/workflows/release.yml`: tag-driven release, archive, checksum, manifest update.
- `.github/scripts/validate-metadata.sh`: version/GUID/ABI/framework/manifest consistency.
- `build.yaml`, `plugin.json`, `Directory.Build.props`: version and catalog metadata.
- `manifest.json`: plugin catalog. Updated by the release workflow, not by hand during normal releases.

## Build and validate

From the repository root:

```bash
dotnet restore jellyfin-plugin-AnimeMultiSource.sln
dotnet build jellyfin-plugin-AnimeMultiSource.sln -c Release --no-restore
dotnet test jellyfin-plugin-AnimeMultiSource.sln -c Release --no-build
bash .github/scripts/validate-metadata.sh
```

To reproduce the release package locally:

```bash
dotnet publish Jellyfin.Plugin.AnimeMultiSource/Jellyfin.Plugin.AnimeMultiSource.csproj \
  -c Release -o publish
bash .github/scripts/create-meta-json.sh
(cd publish && zip -q -r ../AnimeMultiSource_v<version>.zip .)
```

The publish output must contain the plugin DLL, `plugin.json`, `meta.json`, deps, and XML docs, and must not contain `MediaBrowser.*.dll`, `Emby.*.dll`, or other Jellyfin server assemblies, and no test assemblies (`*.Tests.dll`, `xunit*`, `testhost*`, `Microsoft.TestPlatform.*`); both workflows check this. Only the plugin csproj is published; the test project sets `IsPublishable=false` and references the Jellyfin packages with runtime assets so the tests can load the plugin's types. `publish/` is gitignored.

Always finish code changes with a clean Release build: zero warnings and zero errors.

## Required invariants

### Versioning

Version lives in five places and must match exactly:

- `Directory.Build.props`: `Version`, `AssemblyVersion`, `FileVersion`
- `build.yaml`: `version`
- `Jellyfin.Plugin.AnimeMultiSource/plugin.json`: `version`

Use four-part versions: `MAJOR.MINOR.PATCH.BUILD` (for example `1.1.0.4`). Do not bump versions for docs-only changes. Do not re-tag or replace an existing release; bump the patch version instead. GitHub enforces it: a ruleset forbids moving or deleting `v*` tags, and releases are immutable.

### Release process

1. Add a `## <version> - <date>` section to `CHANGELOG.md`.
2. Update all five version values.
3. Run the Release build and package checks.
4. Commit and push `main`.
5. Create and push an annotated tag such as `v1.1.0.4`.
6. Confirm Build and Release workflows succeed, the release asset exists, and `manifest.json` was updated by the workflow.

The matching `CHANGELOG.md` section (`.github/scripts/changelog-section.sh <version>`) is the single changelog source: the GitHub release notes, the `changelog` of the version in `manifest.json` (what Jellyfin's catalog shows on the plugin page), and `meta.json`. Write it for a reader of that page. A missing section fails the Build workflow (`create-meta-json.sh`) and the release. Do not manually edit `manifest.json` unless recovering a failed release.

### Dependencies

- Workflows use actions by commit SHA, with the version in a comment; Dependabot (`.github/dependabot.yml`) proposes updates monthly. It ignores `Jellyfin.*` and `Microsoft.Extensions.*`: those follow the server version the plugin supports.

### Provider behavior

- `.plexmatch` is authoritative when present. Explicit `anilistid`/`malid`/`tmdbid` hints, in that order, override conflicting TVDB/IMDb hints and the ids stored on the series. `AnimeListMapper.FindByPlexMatch` is the only place that decides this.
- Manual Identify without `.plexmatch` must keep working by resolving IDs Jellyfin stored on the series.
- The community rating of a series, season or movie is MAL's score, AniList's only without one: the two sites' averages are not comparable, so a series and its seasons must use the same one. A split season that shares its entry, and season 0, get no score.
- Episode stills order is TVDB → Kitsu → TMDB. MAL is not a source of stills: its thumbnails are about 10 KB and on Crunchyroll's host, which `ImageUrlValidator` refuses.
- TMDB accepts either a v3 API key or a v4 Read Access Token. Tokens beginning with `eyJ` must use `Authorization: Bearer`; v3 keys use `api_key`.
- Season metadata must use the selected season's own IDs, not blindly reuse the season-1 root.
- `SeasonEntryResolver` places a season (1+) in this order: the anime-lists API when enabled; then Fribb's mapping (rows with the series' TVDB id and `season.tvdb` = the season, smallest `episode_offset` first, only when those rows include the series' AniList id); AniList's sequel chain last. The chain loops on spin-offs (Tensura Nikki) and drifts by one where AniList splits a TVDB season into cours, so it must stay the last resort. Use the series' TVDB id only (`SeriesProviderIds`), never a season's or episode's own `Tvdb` id.
- Specials/Season 0 only gets its name: nothing (title, overview, dates, rating, genres, people, tags, IDs) comes from one OVA.
- A series' seasons start from AniList's first prequel only when Fribb files both under the same TVDB series (`AreInDifferentSeries`); otherwise from the series' own entry. A year that is not written in `.plexmatch` (Jellyfin's may be a leftover) never moves a series to an entry of another TVDB series either. Identify a series only by the series' ids (`FindByProviderIds`), never by a season's or episode's.
- While Fribb's list was never loaded (`HasMappings` false) a season with a TVDB id is not placed: AniList's chain would write guessed ids.
- MyAnimeList data comes from Tenrai (`Constants.MalApiUrl`), which answers with Jikan v4's JSON: Jikan's public API closed on 2026-10-01. Classes, methods and the saved setting values keep the name Jikan (renaming a value would lose the user's setting); what the user reads says MyAnimeList or MAL.
- Do not break localized season-folder parsing or exclusion handling for virtual seasons.

### Networking and caches

- All new external HTTP calls must accept and forward `CancellationToken` where the call site has one.
- A provider's own timeout must never leave it as an `OperationCanceledException`: Jellyfin aborts the item's whole refresh on one. Rethrow only when the caller's token is cancelled.
- Dispose `HttpResponseMessage` and request/content objects.
- Respect existing rate limits and backoff:
  - AniList: ~30 req/min.
  - AniDB: serialized requests, daily soft cap, slow mode, ban detection.
  - Tenrai (MAL): one request at a time (`JikanGate`), 1 s apart (its limit is 4/s and 120/min per address); `Retry-After` of a 429 or 503 holds back every later request, and a lookup that would wait more than 30 s in all (queue included) is skipped, not counted as a failure; 15-second timeout, 10-minute pause (doubling to 120) after repeated failures. A 403 counts as a failure: it means the address was blocked for up to a day, which many 429 answers cause.
  - TMDB: conservative spacing and HTTP 429 retries.
- Only return image URLs that pass `ImageUrlValidator`; do not add arbitrary remote image hosts. Download images only through `ImageHttpClient`, which checks each redirect too.
- Preserve TVDB continuation-host validation and incomplete-list handling.
- AniList caches are 30 days. AniDB answers are fresh for 5 days (the tag-refresh task's 7-day stage relies on that) and empty-tag answers for 24 h; the persistent file keeps entries up to 30 days, and an expired AniDB entry is the fallback while AniDB is paused or failing. Caps are:
  - AniList media/season/root: 5,000 each.
  - AniList people: 20,000.
  - AniDB: 5,000.
- Persistent cache is `provider-cache.json`; restore and store paths must enforce the same TTL and caps.
- Keep `ApiService.TrimCaches()` working from the scheduled tag-refresh task.
- AniDB bans: a `banned` answer pauses AniDB for 24 h (doubling up to 72 h on a repeat), because the ban decays only about a day after the last access and every access extends it; asking for the same anime twice in a day can itself ban. 429/503-style limits keep the short Retry-After/15-minute pause. The pause is stored in `provider-cache.json` (written atomically) so a restart does not forget it. Never fetch the same aid twice a day, a failed answer included (`_aniDbRetryAfter`, set before the request and removed only by a usable answer, stored on disk), and re-check the cache after the AniDB gate.

### Fribb mappings

- Parse records individually; one malformed row must not reject the whole download.
- Reject a download with fewer than 1,000 usable mappings, or less than half the previous successful count.
- Preserve the offline-database backfill behavior for missing AniDB/Kitsu/AniSearch/LiveChart IDs.
- Cache only complete, validated mappings.

### AnimeSchedule

- Do not block Jellyfin's refresh pipeline; queue work through `AnimeScheduleMissingEpisodeProvider`.
- Keep the per-series gate in `AnimeScheduleUpcomingEpisodeUpdater` so the queue and scheduled task cannot process the same series concurrently.
- Do not fabricate episode titles; AnimeSchedule entries use `TBA`.
- Keep upcoming refresh tolerant of schedule changes and cancellations.

## Upstream and other forks

- Upstream `webbster64/jellyfin-plugin-AnimeMultiSource` (remote `upstream`): `main` was still 1.1.0.5 on 2026-12-05, and the fixes on its `jellyfin-10.11` branch (Fribb TMDb movie arrays, Jikan "1 hr" runtimes, Jikan fail-fast, exclusions for virtual seasons) are all already here. Ideas from its open PRs are ported or declined: #21 (studios fallback, HTML stripping, atomic cache write) and #22 (AniList tags) went into 1.3.0.0, and #26 (movie ids, by tcz0g) was rewritten for movies only. #23 (its own log file), #24 (badge tag) and #25 (fill-missing task) were not taken. Other forks had nothing ahead of upstream except doogalbeez (the source of #21-#25) and tcz0g (`pr/tag-management`, not read). To look for news: `gh pr list -R webbster64/jellyfin-plugin-AnimeMultiSource --state all`, `git log HEAD..upstream/main`.

## Coding conventions

- Match the existing style: four-space indentation, braces on new lines, nullable annotations, and the block-namespace style used throughout the project.
- Prefer small, targeted changes over refactors.
- Keep public provider IDs and configuration names stable for upgrade compatibility.
- When adding configuration, update all of:
  - `PluginConfiguration.cs` default
  - `configPage.html` field, load, and save paths
  - any validation or migration logic
- Use `Plugin.GetConfigurationSafe(...)` in request paths so saved settings apply without a restart.
- Do not log API keys, tokens, or full URLs containing secrets.
- Keep provider ordering intentional; anime metadata/image providers run before Jellyfin core providers.

## Security and secrets

- This repository is public: no address, host, user name or library detail of the owner's server here, in pull requests or releases. Those notes are in the owner's private workstation repository, `~/workstation/agents/on-demand/jellyfin-anime-plugins.md`.
- Never commit Fanart.tv keys, AnimeSchedule keys, TMDB keys/tokens, or other credentials.
- Jellyfin persists plugin configuration in its XML configuration, which is not encrypted. Do not describe it as secure secret storage.
- Redact or omit query strings when logging external URLs.
- Be careful with image and continuation URLs from external APIs; use the existing validation helpers instead of trusting them directly.

## Verification checklist

Before considering work complete:

- [ ] `dotnet build jellyfin-plugin-AnimeMultiSource.sln -c Release` passes with 0 warnings and 0 errors.
- [ ] `dotnet test jellyfin-plugin-AnimeMultiSource.sln -c Release` passes; new pure logic gets a test in `Jellyfin.Plugin.AnimeMultiSource.Tests/`.
- [ ] `bash .github/scripts/validate-metadata.sh` passes.
- [ ] If packaging changed, inspect the zip for required files and no server assemblies.
- [ ] If settings changed, verify load/save and defaults in the config page.
- [ ] If provider behavior changed, check both `.plexmatch` and manual-Identify paths.
- [ ] If networking changed, check cancellation, timeout, rate limiting, and disposal.
- [ ] If release-related, confirm the tag matches all version fields and `CHANGELOG.md` has the matching section.
