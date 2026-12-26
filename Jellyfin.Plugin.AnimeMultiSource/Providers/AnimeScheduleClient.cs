using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AnimeMultiSource.Providers
{
    // Thin client for the AnimeSchedule.net v3 API (https://animeschedule.net/api/v3/documentation).
    // Every request requires a Bearer token the user generates themselves in their AnimeSchedule
    // account settings (API tab); this client is a no-op wherever that key hasn't been configured.
    public class AnimeScheduleClient
    {
        private const string BaseUrl = "https://animeschedule.net/api/v3";

        private static readonly TimeSpan AnimeDetailCacheDuration = TimeSpan.FromDays(7);
        private static readonly TimeSpan AnimeDetailNegativeCacheDuration = TimeSpan.FromMinutes(30);
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);
        private static readonly TimeSpan TimetableCacheDuration = TimeSpan.FromHours(6);
        private static readonly ConcurrentDictionary<long, CacheEntry<AnimeDetail?>> AnimeDetailCache = new();
        private static readonly ConcurrentDictionary<long, CacheEntry<AnimeDetail?>> AnimeDetailByAniDbCache = new();
        private static readonly ConcurrentDictionary<string, CacheEntry<List<TimetableEntry>>> TimetableCache = new();
        private const int FailuresBeforePause = 3;
        private static readonly object HealthLock = new();
        private static int _consecutiveFailures;
        private static DateTimeOffset _pausedUntil = DateTimeOffset.MinValue;
        private static string? _refusedKey; // set while the pause is only about this key: a new one is tried at once
        private static readonly object PersistentCacheLock = new();
        private static bool _persistentCacheLoaded;
        private static string? _persistentCachePath;

        private readonly HttpClient _httpClient;
        private readonly ILogger _logger;
        private readonly string _apiKey;
        private readonly JsonSerializerOptions _jsonOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        public AnimeScheduleClient(HttpClient httpClient, ILogger logger, string apiKey)
        {
            _httpClient = httpClient;
            _logger = logger;
            _apiKey = apiKey ?? string.Empty;
        }

        public bool IsConfigured => !string.IsNullOrWhiteSpace(_apiKey);

        // Resolves an AniList id to the AnimeSchedule "route" (URL slug) used to match timetable
        // entries, via GET /anime?anilist-ids={id} — a direct id lookup, no fuzzy title matching.
        public async Task<string?> GetRouteByAniListIdAsync(long aniListId, CancellationToken cancellationToken)
        {
            var detail = await GetAnimeDetailByAniListIdAsync(aniListId, cancellationToken);
            return detail?.Route;
        }

        // Same GET /anime?anilist-ids={id} lookup, but exposes the full anime record - AnimeSchedule
        // curates its own title translations and (often Crunchyroll-sourced) synopsis, which is a
        // useful third, independently-sourced fallback for title/overview resolution when both
        // AniList and Jikan/MAL come up empty (e.g. an outage on one or both of them).
        public Task<AnimeDetail?> GetAnimeDetailByAniListIdAsync(long aniListId, CancellationToken cancellationToken)
        {
            return FetchAnimeDetailAsync($"anilist-ids={aniListId}", AnimeDetailCache, aniListId, "AniList", aniListId, cancellationToken);
        }

        // GET /anime?anidb-ids={id} - AnimeSchedule maintains its own AniDB/AniList/MAL cross-links
        // (via the "websites" field on the result), independent of Fribb/anime-lists. Useful as an
        // ID backfill when a Fribb mapping has an anidb_id but is missing anilist_id/mal_id for a
        // title it hasn't fully cross-referenced yet.
        public Task<AnimeDetail?> GetAnimeDetailByAniDbIdAsync(long aniDbId, CancellationToken cancellationToken)
        {
            return FetchAnimeDetailAsync($"anidb-ids={aniDbId}", AnimeDetailByAniDbCache, aniDbId, "AniDB", aniDbId, cancellationToken);
        }

        private async Task<AnimeDetail?> FetchAnimeDetailAsync(
            string queryParam, ConcurrentDictionary<long, CacheEntry<AnimeDetail?>> cache, long cacheKey, string idKindForLogging, long idForLogging, CancellationToken cancellationToken)
        {
            if (!IsConfigured)
            {
                return null;
            }

            EnsurePersistentCacheLoaded();

            if (cache.TryGetValue(cacheKey, out var cached))
            {
                // A miss (id not in AnimeSchedule yet) is cached briefly, not for the full week:
                // a newly added title, or a transient empty response, must not stick for days.
                var ttl = cached.Data == null ? AnimeDetailNegativeCacheDuration : AnimeDetailCacheDuration;
                if (DateTimeOffset.UtcNow - cached.CachedAt < ttl)
                {
                    return cached.Data;
                }
            }

            try
            {
                var url = $"{BaseUrl}/anime?{queryParam}";
                var json = await GetJsonAsync(url, cancellationToken);
                if (json == null)
                {
                    return null;
                }

                var page = JsonSerializer.Deserialize<AnimeSearchResponse>(json, _jsonOptions);
                var detail = page?.Anime?.FirstOrDefault();

                cache[cacheKey] = new CacheEntry<AnimeDetail?>(DateTimeOffset.UtcNow, detail);
                PersistCacheToDiskSafe();
                return detail;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "AnimeSchedule: failed to resolve anime detail for {IdKind} id {Id}", idKindForLogging, idForLogging);
                return null;
            }
        }

        // GET /timetables/{sub|dub}?week=&year= — a single ISO week's airing schedule.
        public async Task<List<TimetableEntry>> GetTimetableAsync(string airType, int isoWeek, int year, CancellationToken cancellationToken)
        {
            if (!IsConfigured)
            {
                return new List<TimetableEntry>();
            }

            var cacheKey = $"{airType}:{year}-W{isoWeek}";
            EnsurePersistentCacheLoaded();

            if (TimetableCache.TryGetValue(cacheKey, out var cached) && DateTimeOffset.UtcNow - cached.CachedAt < TimetableCacheDuration)
            {
                return cached.Data;
            }

            try
            {
                var url = $"{BaseUrl}/timetables/{airType}?week={isoWeek}&year={year}";
                var json = await GetJsonAsync(url, cancellationToken);
                if (json == null)
                {
                    return new List<TimetableEntry>();
                }

                var entries = JsonSerializer.Deserialize<List<TimetableEntry>>(json, _jsonOptions) ?? new List<TimetableEntry>();

                TimetableCache[cacheKey] = new CacheEntry<List<TimetableEntry>>(DateTimeOffset.UtcNow, entries);
                PersistCacheToDiskSafe();
                return entries;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "AnimeSchedule: failed to fetch {AirType} timetable for {Year}-W{Week}", airType, year, isoWeek);
                return new List<TimetableEntry>();
            }
        }

        // The body of an answer, or null when there is none. A refused key, a rate limit or an outage is logged once and
        // pauses the calls, instead of failing again for every series.
        private async Task<string?> GetJsonAsync(string url, CancellationToken cancellationToken)
        {
            lock (HealthLock)
            {
                if (DateTimeOffset.UtcNow < _pausedUntil && (_refusedKey == null || _refusedKey == _apiKey))
                {
                    return null;
                }
            }

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(RequestTimeout);
                using var response = await _httpClient.SendAsync(request, timeout.Token);
                var status = (int)response.StatusCode;
                if (response.IsSuccessStatusCode || status == 404)
                {
                    lock (HealthLock)
                    {
                        _consecutiveFailures = 0;
                    }

                    return status == 404 ? null : await response.Content.ReadAsStringAsync(timeout.Token);
                }

                if (status is 401 or 403)
                {
                    Pause(TimeSpan.FromMinutes(30), $"it refused the API key (HTTP {status})", _apiKey);
                }
                else if (status == 429)
                {
                    Pause(ApiService.GetRetryAfterDelay(response, TimeSpan.FromMinutes(1)), "rate limit (HTTP 429)", null);
                }
                else
                {
                    RecordFailure($"HTTP {status}");
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                RecordFailure($"no answer within {RequestTimeout.TotalSeconds:F0} s");
            }
            catch (HttpRequestException ex)
            {
                RecordFailure(ex.Message);
            }

            return null;
        }

        private void RecordFailure(string reason)
        {
            lock (HealthLock)
            {
                if (++_consecutiveFailures < FailuresBeforePause)
                {
                    _logger.LogWarning("AnimeSchedule request failed ({Reason}); {Count}/{Max} before pausing it", reason, _consecutiveFailures, FailuresBeforePause);
                    return;
                }
            }

            Pause(TimeSpan.FromMinutes(10), reason, null);
        }

        private void Pause(TimeSpan duration, string reason, string? refusedKey)
        {
            lock (HealthLock)
            {
                _consecutiveFailures = 0;
                _refusedKey = refusedKey;
                _pausedUntil = DateTimeOffset.UtcNow + duration;
            }

            _logger.LogWarning("AnimeSchedule is paused for {Minutes:F0} minutes: {Reason}", Math.Ceiling(duration.TotalMinutes), reason);
        }

        private void EnsurePersistentCacheLoaded()
        {
            if (_persistentCacheLoaded)
            {
                return;
            }

            lock (PersistentCacheLock)
            {
                if (_persistentCacheLoaded)
                {
                    return;
                }

                try
                {
                    LoadCacheFromDisk();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to load AnimeSchedule cache from disk");
                }
                finally
                {
                    _persistentCacheLoaded = true;
                }
            }
        }

        private void LoadCacheFromDisk()
        {
            var path = GetPersistentCachePath();
            if (!File.Exists(path))
            {
                return;
            }

            var json = File.ReadAllText(path);
            var snapshot = JsonSerializer.Deserialize<CacheSnapshot>(json, _jsonOptions);
            if (snapshot == null)
            {
                return;
            }

            var now = DateTimeOffset.UtcNow;
            foreach (var kvp in snapshot.AnimeDetails ?? new Dictionary<long, CacheEntry<AnimeDetail?>>())
            {
                if (now - kvp.Value.CachedAt < AnimeDetailCacheDuration)
                {
                    AnimeDetailCache[kvp.Key] = kvp.Value;
                }
            }

            foreach (var kvp in snapshot.AnimeDetailsByAniDb ?? new Dictionary<long, CacheEntry<AnimeDetail?>>())
            {
                if (now - kvp.Value.CachedAt < AnimeDetailCacheDuration)
                {
                    AnimeDetailByAniDbCache[kvp.Key] = kvp.Value;
                }
            }

            foreach (var kvp in snapshot.Timetables ?? new Dictionary<string, CacheEntry<List<TimetableEntry>>>())
            {
                if (now - kvp.Value.CachedAt < TimetableCacheDuration)
                {
                    TimetableCache[kvp.Key] = kvp.Value;
                }
            }
        }

        private void PersistCacheToDiskSafe()
        {
            try
            {
                var snapshot = new CacheSnapshot
                {
                    AnimeDetails = AnimeDetailCache.ToDictionary(kvp => kvp.Key, kvp => kvp.Value),
                    AnimeDetailsByAniDb = AnimeDetailByAniDbCache.ToDictionary(kvp => kvp.Key, kvp => kvp.Value),
                    Timetables = TimetableCache.ToDictionary(kvp => kvp.Key, kvp => kvp.Value)
                };

                var path = GetPersistentCachePath();
                lock (PersistentCacheLock)
                {
                    var directory = Path.GetDirectoryName(path);
                    if (!string.IsNullOrWhiteSpace(directory))
                    {
                        Directory.CreateDirectory(directory);
                    }

                    File.WriteAllText(path, JsonSerializer.Serialize(snapshot, _jsonOptions));
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to persist AnimeSchedule cache to disk");
            }
        }

        private string GetPersistentCachePath()
        {
            if (!string.IsNullOrWhiteSpace(_persistentCachePath))
            {
                return _persistentCachePath!;
            }

            lock (PersistentCacheLock)
            {
                if (!string.IsNullOrWhiteSpace(_persistentCachePath))
                {
                    return _persistentCachePath!;
                }

                string folder;
                try
                {
                    var plugin = Plugin.Instance;
                    var dataFolderProperty = plugin?.GetType().GetProperty("DataFolderPath");
                    folder = dataFolderProperty?.GetValue(plugin) as string ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(folder))
                    {
                        throw new InvalidOperationException("DataFolderPath unavailable");
                    }

                    Directory.CreateDirectory(folder);
                }
                catch
                {
                    folder = Path.Combine(AppContext.BaseDirectory, "AnimeMultiSourceCache");
                    Directory.CreateDirectory(folder);
                }

                _persistentCachePath = Path.Combine(folder, "animeschedule-cache.json");
                return _persistentCachePath;
            }
        }

        private sealed record CacheEntry<T>(DateTimeOffset CachedAt, T Data);

        private sealed class CacheSnapshot
        {
            public Dictionary<long, CacheEntry<AnimeDetail?>>? AnimeDetails { get; set; }
            public Dictionary<long, CacheEntry<AnimeDetail?>>? AnimeDetailsByAniDb { get; set; }
            public Dictionary<string, CacheEntry<List<TimetableEntry>>>? Timetables { get; set; }
        }

        private sealed class AnimeSearchResponse
        {
            [JsonPropertyName("anime")]
            public List<AnimeDetail>? Anime { get; set; }
        }

        public sealed class AnimeDetail
        {
            [JsonPropertyName("route")]
            public string? Route { get; set; }

            [JsonPropertyName("names")]
            public AnimeNames? Names { get; set; }

            [JsonPropertyName("description")]
            public string? Description { get; set; }

            [JsonPropertyName("websites")]
            public AnimeWebsites? Websites { get; set; }

            // AnimeSchedule's website links are full URLs ("myanimelist.net/anime/61240/...",
            // "anidb.net/anime/19226", "anilist.co/anime/188139/..."), not raw ids - pull the
            // numeric id that follows "/anime/" out of each one.
            [JsonIgnore]
            public long? MalId => ExtractAnimeId(Websites?.Mal);

            [JsonIgnore]
            public long? AniListId => ExtractAnimeId(Websites?.AniList);

            [JsonIgnore]
            public long? AniDbId => ExtractAnimeId(Websites?.AniDb);

            private static readonly Regex AnimeIdPattern = new(@"/anime/(\d+)", RegexOptions.Compiled);

            private static long? ExtractAnimeId(string? url)
            {
                if (string.IsNullOrWhiteSpace(url))
                {
                    return null;
                }

                var match = AnimeIdPattern.Match(url);
                return match.Success && long.TryParse(match.Groups[1].Value, out var id) ? id : null;
            }
        }

        public sealed class AnimeWebsites
        {
            [JsonPropertyName("mal")]
            public string? Mal { get; set; }

            [JsonPropertyName("aniList")]
            public string? AniList { get; set; }

            [JsonPropertyName("anidb")]
            public string? AniDb { get; set; }
        }

        public sealed class AnimeNames
        {
            [JsonPropertyName("romaji")]
            public string? Romaji { get; set; }

            [JsonPropertyName("english")]
            public string? English { get; set; }

            [JsonPropertyName("native")]
            public string? Native { get; set; }
        }

        public sealed class TimetableEntry
        {
            [JsonPropertyName("title")]
            public string? Title { get; set; }

            [JsonPropertyName("route")]
            public string? Route { get; set; }

            [JsonPropertyName("episodeDate")]
            public DateTimeOffset? EpisodeDate { get; set; }

            [JsonPropertyName("episodeNumber")]
            public int? EpisodeNumber { get; set; }
        }
    }
}
