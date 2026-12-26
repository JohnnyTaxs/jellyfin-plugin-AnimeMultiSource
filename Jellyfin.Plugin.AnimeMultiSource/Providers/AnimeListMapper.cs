using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using System.Globalization;

namespace Jellyfin.Plugin.AnimeMultiSource.Providers
{
    public class AnimeListMapper
    {
        private readonly HttpClient _httpClient;
        private readonly ILogger _logger;
        private static Dictionary<string, AnimeMapping> _mappingsByTvdb = new();
        private static Dictionary<string, AnimeMapping> _mappingsByImdb = new();
        private static Dictionary<long, AnimeMapping> _mappingsByAniList = new();
        private static HashSet<long> _sharedAniListIds = new();
        private static Dictionary<long, AnimeMapping> _mappingsByMal = new();
        private static Dictionary<long, AnimeMapping> _mappingsByKitsu = new();
        private static Dictionary<long, AnimeMapping> _mappingsByTmdb = new();
        private static Dictionary<long, AnimeMapping[]> _seriesRowsByTvdb = new();
        private static Dictionary<long, AnimeMapping> _mappingsByAniDb = new();
        private static Dictionary<long, AnimeMapping[]> _rowsByTmdbMovie = new();
        private static Dictionary<string, AnimeMapping[]> _rowsByImdb = new(StringComparer.OrdinalIgnoreCase);
        private static DateTime _lastUpdated = DateTime.MinValue;
        private static DateTimeOffset _lastFailure = DateTimeOffset.MinValue;
        private static readonly SemaphoreSlim LoadLock = new(1, 1);
        private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(Constants.AnimeListCacheHours);
        private static readonly TimeSpan FailureBackoff = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan DownloadTimeout = TimeSpan.FromSeconds(60);
        private const int MinimumFribbMappings = 1000;
        private static int _lastMappingCount;
        private static readonly JsonSerializerOptions MappingJsonOptions = new()
        {
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
            PropertyNameCaseInsensitive = true
        };

        private static readonly AnimeMapping[] ManualMappings =
        {
            // Fribb missing TVDB/IMDb: True Beauty (2024)
            new AnimeMapping
            {
                tvdb_id = 442363,
                imdb_id = ["tt33054444"],
                anilist_id = 152184,
                mal_id = 57192,
                type = "ONA"
            }
        };

        public AnimeListMapper(HttpClient httpClient, ILogger logger)
        {
            _httpClient = httpClient;
            _logger = logger;
        }

        /// <summary>False until Fribb's list was loaded once: "no row" then means "not known", not "Fribb has none".</summary>
        public bool HasMappings => _lastUpdated != DateTime.MinValue;

        public async Task LoadAnimeListsAsync(CancellationToken cancellationToken = default)
        {
            if (DateTime.UtcNow - _lastUpdated < CacheDuration)
            {
                return;
            }

            // A Fribb/GitHub outage must not make every episode retry a large download.
            if (DateTimeOffset.UtcNow - _lastFailure < FailureBackoff)
            {
                return;
            }

            await LoadLock.WaitAsync(cancellationToken);
            try
            {
                if (DateTime.UtcNow - _lastUpdated < CacheDuration)
                {
                    return;
                }

                // Another caller may have failed while this one waited for the lock; honor the
                // backoff instead of immediately retrying the download.
                if (DateTimeOffset.UtcNow - _lastFailure < FailureBackoff)
                {
                    return;
                }

                _logger.LogInformation("Loading anime lists from Fribb...");

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(DownloadTimeout);
                using var response = await _httpClient.GetAsync(Constants.FribbAnimeListsUrl, timeout.Token);
                response.EnsureSuccessStatusCode();
                var json = await response.Content.ReadAsStringAsync(timeout.Token);
                var mappings = ParseMappings(json, "Fribb anime list");

                // A truncated or badly-shaped download must not replace a good in-memory set.
                var usable = CountUsable(mappings);
                if (!IsCompleteDownload(usable, _lastMappingCount))
                {
                    throw new InvalidOperationException($"Fribb anime list had only {usable} usable mappings (previously {_lastMappingCount}); keeping the previous mapping set.");
                }

                // Handle duplicates by taking the first occurrence
                var mappingsByTvdb = mappings
                    .Where(x => x.TvdbId.HasValue)
                    .GroupBy(x => x.TvdbId!.Value.ToString(CultureInfo.InvariantCulture))
                    .ToDictionary(g => g.Key, g => SelectPreferredMapping(g)) // Prefer TV over OVA/OVA specials for duplicates
                    ?? new Dictionary<string, AnimeMapping>();

                var mappingsByImdb = mappings
                    .SelectMany(m => (m.imdb_id ?? Enumerable.Empty<string>()).Select(id => (id, m)))
                    .Where(x => !string.IsNullOrEmpty(x.id))
                    .GroupBy(x => x.id)
                    .ToDictionary(g => g.Key, g => SelectPreferredMapping(g.Select(x => x.m)))
                    ?? new Dictionary<string, AnimeMapping>();

                var mappingsByAniList = mappings
                    .Where(x => x.anilist_id.HasValue)
                    .GroupBy(x => x.anilist_id!.Value)
                    .ToDictionary(g => g.Key, g => SelectPreferredMapping(g))
                    ?? new Dictionary<long, AnimeMapping>();

                var mappingsByMal = mappings
                    .Where(x => x.mal_id.HasValue)
                    .GroupBy(x => x.mal_id!.Value)
                    .ToDictionary(g => g.Key, g => SelectPreferredMapping(g))
                    ?? new Dictionary<long, AnimeMapping>();

                // Only TV ids: this index identifies series, and TMDb's movie ids overlap with them.
                // TMDB TV ids are shared by every season of a show. Pick the preferred TV row
                // deterministically (lowest AniList id) as the root; the season provider walks
                // the sequel chain from there.
                var mappingsByTmdb = mappings
                    .SelectMany(m => m.TmdbSeriesIds.Distinct().Select(id => (Id: id, Mapping: m)))
                    .GroupBy(x => x.Id)
                    .ToDictionary(g => g.Key, g => SelectPreferredMapping(g.Select(x => x.Mapping)))
                    ?? new Dictionary<long, AnimeMapping>();

                // Every row of a TVDB series, for placing its seasons (GetSeasonMapping).
                var seriesRowsByTvdb = mappings
                    .Where(x => x.TvdbId.HasValue)
                    .GroupBy(x => x.TvdbId!.Value)
                    .ToDictionary(g => g.Key, g => g.ToArray());

                await BackfillFromOfflineDatabaseAsync(mappingsByAniList, cancellationToken);

                // Built after the backfill, which fills in missing Kitsu ids.
                var mappingsByKitsu = mappings
                    .Where(x => x.kitsu_id.HasValue)
                    .GroupBy(x => x.kitsu_id!.Value)
                    .ToDictionary(g => g.Key, g => SelectPreferredMapping(g));

                // Built after the backfill, which fills in missing AniDB ids. AniDB ids are unique in Fribb's list; a
                // duplicate still resolves deterministically.
                var mappingsByAniDb = mappings
                    .Where(x => x.anidb_id.HasValue)
                    .GroupBy(x => x.anidb_id!.Value)
                    .ToDictionary(g => g.Key, g => SelectPreferredMapping(g));

                // For identifying films: every row per TMDb movie id (Fribb's "movie" key only, never "tv": the two id
                // spaces overlap) and per IMDb id, so a lookup can refuse an id that several entries share.
                var rowsByTmdbMovie = mappings
                    .SelectMany(m => m.TmdbMovieIds.Distinct().Select(id => (Id: id, Mapping: m)))
                    .GroupBy(x => x.Id)
                    .ToDictionary(g => g.Key, g => g.Select(x => x.Mapping).ToArray());

                var rowsByImdb = mappings
                    .SelectMany(m => (m.imdb_id ?? Enumerable.Empty<string>())
                        .Where(id => !string.IsNullOrWhiteSpace(id))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Select(id => (Id: id, Mapping: m)))
                    .GroupBy(x => x.Id, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.Select(x => x.Mapping).ToArray(), StringComparer.OrdinalIgnoreCase);

                _seriesRowsByTvdb = seriesRowsByTvdb;
                _mappingsByAniDb = mappingsByAniDb;
                _rowsByTmdbMovie = rowsByTmdbMovie;
                _rowsByImdb = rowsByImdb;
                _mappingsByTvdb = mappingsByTvdb;
                _mappingsByImdb = mappingsByImdb;
                _mappingsByAniList = mappingsByAniList;
                _sharedAniListIds = mappings
                    .Where(x => x.anilist_id.HasValue)
                    .GroupBy(x => x.anilist_id!.Value)
                    .Where(g => g.Count() > 1)
                    .Select(g => g.Key)
                    .ToHashSet();
                _mappingsByMal = mappingsByMal;
                _mappingsByKitsu = mappingsByKitsu;
                _mappingsByTmdb = mappingsByTmdb;
                _lastMappingCount = usable;
                _lastUpdated = DateTime.UtcNow;
                _lastFailure = DateTimeOffset.MinValue;

                _logger.LogInformation("Loaded {Count} anime mappings with {TvdbCount} TVDB entries and {ImdbCount} IMDb entries",
                    mappings.Count, _mappingsByTvdb.Count, _mappingsByImdb.Count);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The caller gave up; that says nothing about Fribb, so the next caller tries again at once.
                throw;
            }
            catch (OperationCanceledException ex)
            {
                _lastFailure = DateTimeOffset.UtcNow;
                _logger.LogError("Loading the anime lists timed out; backing off for {Minutes} minutes", FailureBackoff.TotalMinutes);
                // Our own timeout, not the caller's cancellation: Jellyfin aborts an item's whole refresh on the latter.
                throw new TimeoutException("Loading the anime lists timed out", ex);
            }
            catch (Exception ex)
            {
                _lastFailure = DateTimeOffset.UtcNow;
                _logger.LogError(ex, "Failed to load anime lists; backing off for {Minutes} minutes", FailureBackoff.TotalMinutes);
                throw;
            }
            finally
            {
                LoadLock.Release();
            }
        }

        /// <summary>Pure: the rows that name an AniList or MAL entry; a row without either is of no use here.</summary>
        internal static int CountUsable(IEnumerable<AnimeMapping> mappings) =>
            mappings.Count(m => m.anilist_id.HasValue || m.mal_id.HasValue);

        /// <summary>Pure: at least 1,000 usable rows, and at least half of the last good download's.</summary>
        internal static bool IsCompleteDownload(int usable, int previous) =>
            usable >= MinimumFribbMappings && usable * 2L >= previous;

        internal List<AnimeMapping> ParseMappings(string json, string sourceName)
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new JsonException($"{sourceName} was not a JSON array.");
            }

            var mappings = new List<AnimeMapping>();
            var skipped = 0;
            foreach (var element in document.RootElement.EnumerateArray())
            {
                try
                {
                    var mapping = element.Deserialize<AnimeMapping>(MappingJsonOptions);
                    if (mapping == null)
                    {
                        skipped++;
                        continue;
                    }

                    // JsonElement values point into the JsonDocument above; clone the TMDB
                    // element so it stays readable after this method disposes the document.
                    if (mapping.themoviedb_id.HasValue)
                    {
                        mapping.themoviedb_id = mapping.themoviedb_id.Value.Clone();
                    }

                    if (mapping.season.HasValue)
                    {
                        mapping.season = mapping.season.Value.Clone();
                    }

                    if (mapping.episode_offset.HasValue)
                    {
                        mapping.episode_offset = mapping.episode_offset.Value.Clone();
                    }

                    mappings.Add(mapping);
                }
                catch (Exception ex) when (ex is JsonException or NotSupportedException)
                {
                    skipped++;
                    if (skipped <= 5)
                    {
                        _logger.LogDebug(ex, "Skipping malformed {SourceName} record", sourceName);
                    }
                }
            }

            if (skipped > 0)
            {
                _logger.LogWarning("Skipped {SkippedCount} malformed records while parsing {SourceName}", skipped, sourceName);
            }

            return mappings;
        }

        // Fribb's list sometimes lacks anidb/kitsu/anisearch/livechart ids for very new titles
        // it hasn't cross-referenced yet. Backfill those specific gaps (never overwrite what
        // Fribb already has) from Fribb's own copy of manami-project/anime-offline-database,
        // which shares this exact schema.
        private async Task BackfillFromOfflineDatabaseAsync(Dictionary<long, AnimeMapping> mappingsByAniList, CancellationToken cancellationToken)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(DownloadTimeout);
                using var response = await _httpClient.GetAsync(Constants.AnimeOfflineDatabaseUrl, timeout.Token);
                response.EnsureSuccessStatusCode();
                var json = await response.Content.ReadAsStringAsync(timeout.Token);
                var supplemental = ParseMappings(json, "Fribb offline database");

                var backfilled = 0;
                foreach (var entry in supplemental)
                {
                    if (!entry.anilist_id.HasValue || !mappingsByAniList.TryGetValue(entry.anilist_id.Value, out var existing))
                    {
                        continue;
                    }

                    var changed = false;
                    if (!existing.anidb_id.HasValue && entry.anidb_id.HasValue)
                    {
                        existing.anidb_id = entry.anidb_id;
                        changed = true;
                    }

                    if (!existing.kitsu_id.HasValue && entry.kitsu_id.HasValue)
                    {
                        existing.kitsu_id = entry.kitsu_id;
                        changed = true;
                    }

                    if (!existing.anisearch_id.HasValue && entry.anisearch_id.HasValue)
                    {
                        existing.anisearch_id = entry.anisearch_id;
                        changed = true;
                    }

                    if (!existing.livechart_id.HasValue && entry.livechart_id.HasValue)
                    {
                        existing.livechart_id = entry.livechart_id;
                        changed = true;
                    }

                    if (changed)
                    {
                        backfilled++;
                    }
                }

                _logger.LogInformation("Backfilled {Count} anime mappings from anime-offline-database", backfilled);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // Purely supplemental; Fribb's list alone is enough to keep working.
                _logger.LogWarning(ex, "Failed to load anime-offline-database backfill; continuing with Fribb data only");
            }
        }

        public AnimeMapping? GetMappingByTvdbId(string tvdbId)
        {
            return ManualMappings.FirstOrDefault(m => m.TvdbId?.ToString(CultureInfo.InvariantCulture) == tvdbId)
                ?? (_mappingsByTvdb.TryGetValue(tvdbId, out var mapping) ? mapping : null);
        }

        public AnimeMapping? GetMappingByImdbId(string imdbId)
        {
            return ManualMappings.FirstOrDefault(m => m.imdb_id.Contains(imdbId, StringComparer.OrdinalIgnoreCase))
                ?? (_mappingsByImdb.TryGetValue(imdbId, out var mapping) ? mapping : null);
        }

        public AnimeMapping? GetMappingByAniListId(long aniListId)
        {
            return _mappingsByAniList.TryGetValue(aniListId, out var mapping) ? mapping : null;
        }

        public AnimeMapping? GetMappingByMalId(long malId)
        {
            return _mappingsByMal.TryGetValue(malId, out var mapping) ? mapping : null;
        }

        public AnimeMapping? GetMappingByKitsuId(long kitsuId)
        {
            return _mappingsByKitsu.TryGetValue(kitsuId, out var mapping) ? mapping : null;
        }

        public AnimeMapping? GetMappingByTmdbId(long tmdbId)
        {
            return _mappingsByTmdb.TryGetValue(tmdbId, out var mapping) ? mapping : null;
        }

        public AnimeMapping? GetMappingByAniDbId(long aniDbId)
        {
            return _mappingsByAniDb.TryGetValue(aniDbId, out var mapping) ? mapping : null;
        }

        /// <summary>
        /// The entry of a series from the ids Jellyfin stored on it, most specific first. An id Fribb does not know does not
        /// end the search.
        /// </summary>
        public AnimeMapping? FindByProviderIds(IDictionary<string, string>? ids)
        {
            string? Text(string key) => ids?.FirstOrDefault(pair => string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase)).Value?.Trim();
            long? Number(string key) => long.TryParse(Text(key), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;

            return (Number(Constants.AniListProviderId) is long aniList ? GetMappingByAniListId(aniList) : null)
                ?? (Number(Constants.MalProviderId) is long mal ? GetMappingByMalId(mal) : null)
                ?? (Number(Constants.KitsuProviderId) is long kitsu ? GetMappingByKitsuId(kitsu) : null)
                ?? (Number("Tmdb") is long tmdb ? GetMappingByTmdbId(tmdb) : null)
                ?? (Number("Tvdb") is long tvdb ? GetMappingByTvdbId(tvdb.ToString(CultureInfo.InvariantCulture)) : null)
                ?? (Text("Imdb") is { Length: > 0 } imdb ? GetMappingByImdbId(imdb) : null);
        }

        /// <summary>
        /// The entry a .plexmatch file names. Its anilistid, malid and tmdbid are set by hand and win over the TVDB/IMDb ids
        /// Sonarr writes; an AniList or MAL id Fribb does not know still counts. Null when the file names no known entry.
        /// </summary>
        public AnimeMapping? FindByPlexMatch(PlexMatchData data)
        {
            if (data.AniListId is long aniList)
            {
                return GetMappingByAniListId(aniList) ?? new AnimeMapping { anilist_id = aniList };
            }

            if (data.MalId is long mal)
            {
                return GetMappingByMalId(mal) ?? new AnimeMapping { mal_id = mal };
            }

            return ChooseByTmdb(
                data.TmdbId is long tmdb ? GetMappingByTmdbId(tmdb) : null,
                (string.IsNullOrWhiteSpace(data.TvdbId) ? null : GetMappingByTvdbId(data.TvdbId))
                    ?? (string.IsNullOrWhiteSpace(data.ImdbId) ? null : GetMappingByImdbId(data.ImdbId)),
                data.TmdbId);
        }

        /// <summary>
        /// Pure: the series' TVDB and IMDb ids for a .plexmatch file and the entry it names. The file's own, except when its
        /// tmdbid chose an entry of another show than they name: then the entry's. An anilistid/malid leaves them alone: it may
        /// pick a spin-off that the files' numbering keeps under its parent's TVDB series.
        /// </summary>
        internal static (string? Tvdb, string? Imdb) ChooseSeriesIds(PlexMatchData data, AnimeMapping? mapping)
        {
            var mappedTvdb = mapping?.TvdbId?.ToString(CultureInfo.InvariantCulture);
            var mappedImdb = mapping?.imdb_id is { Length: 1 } imdb ? imdb[0] : null;
            var tvdb = string.IsNullOrWhiteSpace(data.TvdbId) ? null : data.TvdbId;
            var imdbId = string.IsNullOrWhiteSpace(data.ImdbId) ? null : data.ImdbId;
            var chosenByTmdb = data.AniListId == null && data.MalId == null
                && data.TmdbId is long tmdb && mapping?.TmdbSeriesIds.Contains(tmdb) == true;
            var conflict = tvdb != null
                ? mappedTvdb != null && tvdb != mappedTvdb
                : imdbId != null && mappedImdb != null && !string.Equals(imdbId, mappedImdb, StringComparison.OrdinalIgnoreCase);
            return chosenByTmdb && conflict ? (mappedTvdb, mappedImdb) : (tvdb ?? mappedTvdb, imdbId ?? mappedImdb);
        }

        /// <summary>Pure: the entry of a tmdbid, unless the TVDB/IMDb entry is of the same show: then that one is as good.</summary>
        internal static AnimeMapping? ChooseByTmdb(AnimeMapping? byTmdb, AnimeMapping? byTvdbOrImdb, long? tmdbId)
        {
            var sameShow = byTmdb != null && byTvdbOrImdb != null
                && ((tmdbId is long id && byTvdbOrImdb.TmdbSeriesIds.Contains(id))
                    || (byTmdb.TvdbId.HasValue && byTmdb.TvdbId == byTvdbOrImdb.TvdbId));
            return sameShow ? byTvdbOrImdb : byTmdb ?? byTvdbOrImdb;
        }

        /// <summary>
        /// The entry with this MAL id (each film has its own), else the only one with this AniList id. Null when Fribb files
        /// them under different entries, or several films under one AniList entry.
        /// </summary>
        public AnimeMapping? FindFilm(long? aniListId, long? malId)
        {
            var mapping = malId is long mal ? GetMappingByMalId(mal) : null;
            if (mapping == null && aniListId is long id && !_sharedAniListIds.Contains(id))
            {
                mapping = GetMappingByAniListId(id);
                if (malId.HasValue && mapping?.mal_id != null)
                {
                    return null;
                }
            }

            return aniListId.HasValue && mapping?.anilist_id != null && mapping.anilist_id != aniListId ? null : mapping;
        }

        /// <summary>The only entry Fribb gives this TMDb movie id (never a TMDb TV id), or null when none or several do.</summary>
        public AnimeMapping? GetSingleMappingByTmdbMovieId(long tmdbMovieId)
        {
            return _rowsByTmdbMovie.TryGetValue(tmdbMovieId, out var rows) && rows.Length == 1 ? rows[0] : null;
        }

        /// <summary>
        /// The only entry Fribb gives this IMDb id, or null when none or several do (seasons of a show, or a film series
        /// such as Initial D Legend 1-3, share one).
        /// </summary>
        public AnimeMapping? GetSingleMappingByImdbId(string imdbId)
        {
            return _rowsByImdb.TryGetValue(imdbId, out var rows) && rows.Length == 1 ? rows[0] : null;
        }

        /// <summary>Whether Fribb files two AniList entries under different TVDB series (false when it does not know one).</summary>
        /// <param name="firstAniListId">The entry of the series.</param>
        /// <param name="secondAniListId">The entry it is compared with.</param>
        /// <param name="firstTvdbId">The TVDB id Jellyfin has for the series, used when Fribb has none for its entry.</param>
        public bool AreInDifferentSeries(long firstAniListId, long secondAniListId, long? firstTvdbId = null)
        {
            var first = GetMappingByAniListId(firstAniListId);
            if (first?.TvdbId == null && firstTvdbId.HasValue)
            {
                first = new AnimeMapping { tvdb_id = firstTvdbId };
            }

            return AreInDifferentSeries(first, GetMappingByAniListId(secondAniListId));
        }

        /// <summary>Pure: see <see cref="AreInDifferentSeries(long, long, long?)"/>.</summary>
        internal static bool AreInDifferentSeries(AnimeMapping? first, AnimeMapping? second)
        {
            return first?.TvdbId is long a && second?.TvdbId is long b && a != b;
        }

        /// <summary>
        /// The entry Fribb places at the start of a TVDB season of a series, or null when Fribb does not place one there or
        /// the series' rows do not include its AniList id.
        /// </summary>
        public AnimeMapping? GetSeasonMapping(long tvdbSeriesId, int seasonNumber, long seriesAniListId)
        {
            return _seriesRowsByTvdb.TryGetValue(tvdbSeriesId, out var rows)
                ? SelectSeasonMapping(rows, seasonNumber, seriesAniListId)
                : null;
        }

        /// <summary>
        /// Pure: among the rows of one TVDB series, the entry that starts season <paramref name="seasonNumber"/>. When
        /// AniList splits a TVDB season into several entries (Mushoku Tensei II and its Part 2), the one with the smallest
        /// episode offset owns the season, as with the anime-lists API; at the same offset a TV entry wins over a film or OVA. The rows must include
        /// <paramref name="seriesAniListId"/>: a series identified by an AniList id (a .plexmatch hint) that Fribb files
        /// under another TVDB series is not placed from that series' layout. Season 0 holds unrelated specials and is never
        /// placed here.
        /// </summary>
        public static AnimeMapping? SelectSeasonMapping(IEnumerable<AnimeMapping> seriesRows, int seasonNumber, long seriesAniListId)
        {
            if (seasonNumber < 1 || seriesAniListId <= 0)
            {
                return null;
            }

            var rows = seriesRows as IReadOnlyCollection<AnimeMapping> ?? seriesRows.ToArray();
            if (!rows.Any(m => m.anilist_id == seriesAniListId))
            {
                return null;
            }

            return rows
                .Where(m => m.anilist_id.HasValue && m.TvdbSeason == seasonNumber)
                .OrderBy(m => m.TvdbEpisodeOffset)
                .ThenBy(m => GetTypePriority(m.type))
                .ThenBy(m => m.anilist_id)
                .FirstOrDefault();
        }

        private AnimeMapping SelectPreferredMapping(IEnumerable<AnimeMapping> group)
        {
            return group
                .OrderBy(m => GetTypePriority(m.type))
                .ThenBy(m => m.anilist_id ?? long.MaxValue) // deterministic fallback
                .First();
        }

        private static int GetTypePriority(string? type)
        {
            if (string.IsNullOrWhiteSpace(type))
            {
                return 1; // slightly below explicit TV
            }

            var normalized = type.Trim().ToUpperInvariant();

            // Prefer TV series mappings over OVA specials when IDs collide.
            return normalized switch
            {
                "TV" => 0,
                "TV SERIES" => 0,
                "ONA" => 2,
                "SPECIAL" => 3,
                "MOVIE" => 4,
                "OVA" => 5,
                _ => 6
            };
        }
    }

    public class AnimeMapping
    {
        // Support both legacy "thetvdb_id" and current "tvdb_id" keys.
        [JsonPropertyName("tvdb_id")]
        [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
        public long? tvdb_id { get; set; }

        [JsonPropertyName("thetvdb_id")]
        [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
        public long? thetvdb_id { get; set; }

        [JsonIgnore]
        public long? TvdbId => tvdb_id ?? thetvdb_id;

        public string[] imdb_id { get; set; } = [];

        [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
        public long? anisearch_id { get; set; }

        [JsonPropertyName("themoviedb_id")]
        public JsonElement? themoviedb_id { get; set; }

        /// <summary>
        /// The TMDb movie ids of the entry: only Fribb's {"movie": ...} form. A bare number does not say whether it is a
        /// movie or a TV id, and a {"tv": ...} id (a film filed under its parent show) is in another id space.
        /// </summary>
        [JsonIgnore]
        public IReadOnlyList<long> TmdbMovieIds
        {
            get
            {
                if (themoviedb_id is not { ValueKind: JsonValueKind.Object } value || !value.TryGetProperty("movie", out var movie))
                {
                    return Array.Empty<long>();
                }

                return ReadTmdbIds(movie).Where(id => id > 0).ToList();
            }
        }

        /// <summary>The TMDb TV ids of the entry: Fribb's {"tv": ...} form, or a bare number when the entry is not a movie.</summary>
        [JsonIgnore]
        public IReadOnlyList<long> TmdbSeriesIds
        {
            get
            {
                if (themoviedb_id is not { } value)
                {
                    return Array.Empty<long>();
                }

                if (value.ValueKind == JsonValueKind.Object)
                {
                    return value.TryGetProperty("tv", out var tv) ? ReadTmdbIds(tv).Where(id => id > 0).ToList() : Array.Empty<long>();
                }

                return string.Equals(type?.Trim(), "MOVIE", StringComparison.OrdinalIgnoreCase)
                    ? Array.Empty<long>()
                    : ReadTmdbIds(value).Where(id => id > 0).ToList();
            }
        }

        // Fribb has shipped TMDb ids as a bare number, a numeric string, and (current format for
        // movies) an array of numbers, e.g. {"movie": [372058]}; accept all three instead of throwing
        // on the array.
        private static List<long> ReadTmdbIds(JsonElement value)
        {
            var ids = new List<long>();
            switch (value.ValueKind)
            {
                case JsonValueKind.Number when value.TryGetInt64(out var number):
                    ids.Add(number);
                    break;
                case JsonValueKind.String when long.TryParse(value.GetString(), out var parsed):
                    ids.Add(parsed);
                    break;
                case JsonValueKind.Array:
                    foreach (var element in value.EnumerateArray())
                    {
                        ids.AddRange(ReadTmdbIds(element));
                    }

                    break;
            }

            return ids;
        }

        [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
        public long? kitsu_id { get; set; }

        [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
        public long? mal_id { get; set; }

        public string? type { get; set; }

        [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
        public long? anilist_id { get; set; }

        [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
        public long? anidb_id { get; set; }

        public string? animeplanet_id { get; set; }

        public string? notify_moe_id { get; set; }

        // Change this to numeric type too!
        [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
        public long? livechart_id { get; set; }

        // Where the entry sits in the TVDB/TMDb layout of its series: {"tvdb": 2, "tmdb": 2}. Kept as raw JSON so an
        // unexpected shape only loses the season placement, not the whole row.
        [JsonPropertyName("season")]
        public JsonElement? season { get; set; }

        [JsonPropertyName("episode_offset")]
        public JsonElement? episode_offset { get; set; }

        /// <summary>The TVDB season number this entry belongs to, when Fribb gives one.</summary>
        [JsonIgnore]
        public int? TvdbSeason => ReadTvdbNumber(season);

        /// <summary>The TVDB episode the entry starts after, within its season (0 when it starts the season).</summary>
        [JsonIgnore]
        public int TvdbEpisodeOffset => ReadTvdbNumber(episode_offset) ?? 0;

        private static int? ReadTvdbNumber(JsonElement? element)
        {
            if (element is not { ValueKind: JsonValueKind.Object } value || !value.TryGetProperty("tvdb", out var tvdb))
            {
                return null;
            }

            return tvdb.ValueKind switch
            {
                JsonValueKind.Number when tvdb.TryGetInt32(out var number) => number,
                JsonValueKind.String when int.TryParse(tvdb.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
                _ => null
            };
        }
    }
}
