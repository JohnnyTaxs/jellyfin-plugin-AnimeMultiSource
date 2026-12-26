using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Serialization;
using MediaBrowser.Controller.Entities; // For PersonInfo
using Microsoft.Extensions.Logging;
using Jellyfin.Plugin.AnimeMultiSource;

namespace Jellyfin.Plugin.AnimeMultiSource.Providers
{
    public class ApiService
    {
        private readonly HttpClient _httpClient;
        private readonly ILogger _logger;
        private readonly TagFilterService _tagFilterService;
        private static DateTime _lastAniDbRequest = DateTime.MinValue;
        private static readonly ConcurrentDictionary<long, AniDbCacheEntry> _aniDbCache = new();
        private static readonly TimeSpan AniDbCacheDuration = TimeSpan.FromDays(5);
        // AniDB often has no tags yet for a newly released show; that empty answer must not hide the tags for days once they appear.
        // Still at least a day: AniDB may ban a client that asks for the same anime more than once a day.
        private static readonly TimeSpan AniDbEmptyTagsCacheDuration = TimeSpan.FromHours(24);
        // When an anime AniDB failed to answer for may be asked again. AniDB may ban a client that asks for the same anime
        // twice in a day, and a failed question counts too.
        private static readonly ConcurrentDictionary<long, DateTimeOffset> _aniDbRetryAfter = new();
        private static readonly TimeSpan AniDbFailedLookupPause = TimeSpan.FromHours(24);
        // No answer at all (name lookup or connection failed): the request never reached AniDB.
        private static readonly TimeSpan AniDbUnreachablePause = TimeSpan.FromHours(1);
        private static readonly TimeSpan AniDbRequestTimeout = TimeSpan.FromSeconds(30);
        private static readonly object AniDbRateLock = new();
        // AniDB counts requests globally. Serialize the whole request so concurrent metadata and
        // episode-image lookups can't both observe the same "last request" timestamp and burst.
        private static readonly SemaphoreSlim AniDbRequestGate = new(1, 1);
        private static DateTime _aniDbDailyCountDate = DateTime.UtcNow.Date;
        private static int _aniDbDailyRequestCount;
        private const int MaxSeasonWalk = 100;
        private const int AniListMaxCacheEntries = 5000;
        private const int AniListMaxPeopleCacheEntries = 20000;
        private const int AniDbMaxCacheEntries = 5000;
        private const int AniDbDailySoftCap = 5;
        private const int AniDbSlowRateLimitMs = 8000;
        private static readonly object AniListRateLock = new();
        private static DateTimeOffset _lastAniListRequest = DateTimeOffset.MinValue;
        private static int _aniListWindowCount;
        private static DateTimeOffset _aniListWindowStart = DateTimeOffset.UtcNow;
        private const int AniListMaxPerMinute = 30;
        private const int AniListTagMinRank = 60;
        private static readonly TimeSpan AniListCacheDuration = TimeSpan.FromDays(30);
        private static readonly ConcurrentDictionary<int, AniListCacheEntry<AniListMedia>> _aniListMediaCache = new();
        private static readonly ConcurrentDictionary<int, AniListCacheEntry<AniListSeasonDetail>> _aniListSeasonCache = new();
        private static readonly ConcurrentDictionary<int, AniListCacheEntry<int>> _aniListRootCache = new();
        private static readonly ConcurrentDictionary<int, AniListCacheEntry<List<PersonInfo>>> _aniListPeopleCache = new();
        private static readonly TimeSpan PersistentCacheMaxAge = TimeSpan.FromDays(30);
        private static readonly object PersistentCacheLock = new();
        private static bool _persistentCacheLoaded;
        private static string? _persistentCachePath;
        private static readonly JsonSerializerOptions CacheSerializerOptions = new()
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = false,
            Converters = { new JsonStringEnumConverter() }
        };
        private static readonly object JikanRateLock = new();
        private static DateTimeOffset _lastJikanRequest = DateTimeOffset.MinValue;
        private const int JikanMinSpacingMs = 2500;
        private static readonly TimeSpan ExternalRequestTimeout = TimeSpan.FromSeconds(15);
        private static readonly object AniDbBanLock = new();
        private static DateTimeOffset _aniDbBanUntil = DateTimeOffset.MinValue;
        private static string _aniDbBanReason = string.Empty;
        private static TimeSpan _aniDbPauseLength = TimeSpan.Zero;
        private static bool _aniDbPauseIsBan;
        private static bool _aniDbPauseLogged;
        // The last real ban, kept after it ends so that a new ban soon after it doubles the pause.
        private static DateTimeOffset _aniDbLastBanUntil = DateTimeOffset.MinValue;
        private static TimeSpan _aniDbLastBanLength = TimeSpan.Zero;
        // HTTP 403/429/503 or a "slow down"-style notice: a short pause (or the server's Retry-After).
        private static readonly TimeSpan AniDbRateLimitBackoff = TimeSpan.FromMinutes(15);
        // AniDB's "banned" answer: the ban decays about 24 h after the LAST access, and any access
        // while banned extends it, so stay away a full day, doubling (up to 72 h) on a repeat ban.
        private static readonly TimeSpan AniDbBanInitialPause = TimeSpan.FromHours(24);
        private static readonly TimeSpan AniDbBanMaxPause = TimeSpan.FromHours(72);
        private static readonly TimeSpan AniDbBanRepeatWindow = TimeSpan.FromHours(24);
        // Derived from the running assembly so it can never go stale like the old hardcoded
        // "v0.0.1.3" did - a quick way to confirm which build's code is actually executing.
        private static readonly string VersionTag = $"v{System.Reflection.Assembly.GetExecutingAssembly().GetName().Version}";

        public ApiService(HttpClient httpClient, ILogger logger)
        {
            _httpClient = httpClient;
            _logger = logger;
            _tagFilterService = new TagFilterService();

            // Set user agent to be respectful to the APIs
            // Only when the client has none: adding it again to a shared client makes the header grow with every ApiService.
            if (_httpClient.DefaultRequestHeaders.UserAgent.Count == 0)
            {
                _httpClient.DefaultRequestHeaders.Add("User-Agent", "Jellyfin-AnimeMultiSource-Plugin/1.0");
            }
        }

        public async Task<JikanAnime?> GetJikanAnimeAsync(long malId, CancellationToken cancellationToken = default)
        {
            try
            {
                // Convert long to int for API call (MAL IDs should fit in int)
                if (malId > int.MaxValue)
                {
                    _logger.LogWarning("MAL ID {MalId} is too large for Jikan API", malId);
                    return null;
                }

                var intMalId = (int)malId;

                // Jikan API v4
                var url = $"https://api.jikan.moe/v4/anime/{intMalId}";
                _logger.LogDebug("Fetching Jikan data from: {Url}", url);

                using var response = await SendJikanRequestAsync(url, "anime", cancellationToken);
                if (response == null)
                {
                    return null;
                }

                if (response.IsSuccessStatusCode)
                {
                    var json = await response.Content.ReadAsStringAsync();
                    var jikanResponse = JsonSerializer.Deserialize<JikanResponse>(json);
                    return jikanResponse?.Data;
                }
                else
                {
                    _logger.LogWarning("Jikan API returned status code: {StatusCode}", response.StatusCode);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error fetching Jikan data for MAL ID {MalId}", malId);
            }

            return null;
        }

        // ---- Parental rating fallback ------------------------------------------------------------------------------
        // The parental rating comes from Jikan (MAL). When Jikan is down, paused, or has no rating for the title, Kitsu's
        // age rating (looked up by Kitsu id) is used instead, written in Jikan's wording so the two look the same.
        private static readonly ConcurrentDictionary<long, (DateTimeOffset At, string? Rating)> _kitsuRatingCache = new();
        private static readonly TimeSpan KitsuRatingCacheDuration = TimeSpan.FromDays(1);
        private static readonly TimeSpan KitsuRequestTimeout = TimeSpan.FromSeconds(10);
        private static readonly object KitsuHealthLock = new();
        private static int _kitsuConsecutiveFailures;
        private static DateTimeOffset _kitsuPausedUntil = DateTimeOffset.MinValue;

        public async Task<string?> GetKitsuParentalRatingAsync(long? kitsuId, CancellationToken cancellationToken = default)
        {
            if (kitsuId is not > 0)
            {
                return null;
            }

            if (_kitsuRatingCache.TryGetValue(kitsuId.Value, out var cached) && DateTimeOffset.UtcNow - cached.At < KitsuRatingCacheDuration)
            {
                return cached.Rating;
            }

            lock (KitsuHealthLock)
            {
                if (DateTimeOffset.UtcNow < _kitsuPausedUntil)
                {
                    return null;
                }
            }

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"https://kitsu.app/api/edge/anime/{kitsuId}?fields%5Banime%5D=ageRating,ageRatingGuide");
                request.Headers.Accept.ParseAdd("application/vnd.api+json");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(KitsuRequestTimeout);
                using var response = await _httpClient.SendAsync(request, timeout.Token);

                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    RecordKitsuResult(true, string.Empty);
                    _kitsuRatingCache[kitsuId.Value] = (DateTimeOffset.UtcNow, null);
                    return null;
                }

                if (!response.IsSuccessStatusCode)
                {
                    RecordKitsuResult(false, $"HTTP {(int)response.StatusCode}");
                    return null;
                }

                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
                string? ageRating = null, guide = null;
                if (document.RootElement.TryGetProperty("data", out var data)
                    && data.TryGetProperty("attributes", out var attributes))
                {
                    ageRating = attributes.TryGetProperty("ageRating", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
                    guide = attributes.TryGetProperty("ageRatingGuide", out var g) && g.ValueKind == JsonValueKind.String ? g.GetString() : null;
                }

                RecordKitsuResult(true, string.Empty);
                var rating = KitsuAgeRating.ToJikanStyle(ageRating, guide);
                _kitsuRatingCache[kitsuId.Value] = (DateTimeOffset.UtcNow, rating);
                return rating;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is TaskCanceledException or HttpRequestException or JsonException)
            {
                RecordKitsuResult(false, ex is TaskCanceledException ? $"no response within {KitsuRequestTimeout.TotalSeconds:F0} s" : ex.Message);
                return null;
            }
        }

        private void RecordKitsuResult(bool success, string reason)
        {
            lock (KitsuHealthLock)
            {
                if (success)
                {
                    _kitsuConsecutiveFailures = 0;
                    return;
                }

                _kitsuConsecutiveFailures++;
                if (_kitsuConsecutiveFailures < 3)
                {
                    _logger.LogWarning("Kitsu age-rating request failed ({Reason}); {Count}/3 before pausing Kitsu", reason, _kitsuConsecutiveFailures);
                    return;
                }

                _kitsuPausedUntil = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(10);
                _kitsuConsecutiveFailures = 0;
                _logger.LogWarning("Kitsu failed 3 times in a row (last: {Reason}); skipping the Kitsu age-rating fallback until {Until:HH:mm}", reason, _kitsuPausedUntil.ToLocalTime());
            }
        }

        // ---- Movies ------------------------------------------------------------------------------------------------
        // Movies use their own AniList query/model (synonyms + artwork) and in-memory caches, so the series query and
        // its persisted cache are unaffected.
        private static readonly ConcurrentDictionary<int, (DateTimeOffset At, AniListMovieMedia Media)> _movieMediaCache = new();

        // AniList can still answer 429 when other software shares the IP: wait as long as it asks and try again.
        private async Task<HttpResponseMessage> PostAniListWithRetryAsync(StringContent content, string what, CancellationToken cancellationToken)
        {
            const int maxAttempts = 3;
            for (var attempt = 1; ; attempt++)
            {
                await EnforceAniListRateLimitAsync(cancellationToken);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(ExternalRequestTimeout);
                var response = await _httpClient.PostAsync("https://graphql.anilist.co", content, timeout.Token);
                if (response.StatusCode != HttpStatusCode.TooManyRequests || attempt == maxAttempts)
                {
                    return response;
                }

                var wait = GetRetryAfterDelay(response, TimeSpan.FromSeconds(10 * attempt));
                wait = AddJitter(wait > TimeSpan.FromSeconds(60) ? TimeSpan.FromSeconds(60) : wait);
                _logger.LogWarning("AniList rate limited the {What}; retrying in {DelayMs} ms (attempt {Attempt})", what, wait.TotalMilliseconds, attempt);
                response.Dispose();
                await Task.Delay(wait, cancellationToken);
            }
        }

        public async Task<AniListMovieMedia?> GetAniListMovieMediaAsync(long anilistId, CancellationToken cancellationToken = default)
        {
            if (anilistId <= 0 || anilistId > int.MaxValue)
            {
                return null;
            }

            var id = (int)anilistId;
            if (_movieMediaCache.TryGetValue(id, out var cached) && DateTimeOffset.UtcNow - cached.At < AniListCacheDuration)
            {
                return cached.Media;
            }

            const string query = @"
                query ($id: Int) {
                    Media(id: $id, type: ANIME) {
                        id idMal format duration averageScore genres description status
                        title { romaji english native }
                        synonyms
                        startDate { year month day }
                        endDate { year month day }
                        coverImage { extraLarge large }
                        bannerImage
                        studios(isMain: true) { nodes { name } }
                        tags { name rank isMediaSpoiler isGeneralSpoiler }
                    }
                }";

            try
            {
                var content = new StringContent(JsonSerializer.Serialize(new { query, variables = new { id } }), System.Text.Encoding.UTF8, "application/json");

                using var response = await PostAniListWithRetryAsync(content, $"movie fetch for {anilistId}", cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning("AniList movie fetch for {AniListId} returned {StatusCode}", anilistId, response.StatusCode);
                    return null;
                }

                var parsed = JsonSerializer.Deserialize<AniListMovieResponse>(await response.Content.ReadAsStringAsync(cancellationToken));
                var media = parsed?.Data?.Media;
                if (media != null)
                {
                    _movieMediaCache[id] = (DateTimeOffset.UtcNow, media);
                }

                return media;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error fetching AniList movie data for AniList ID {AniListId}", anilistId);
                return null;
            }
        }


        public async Task<AniListMedia?> GetAniListAnimeAsync(long anilistId, CancellationToken cancellationToken = default)
        {
            try
            {
                // Convert long to int for API call (AniList IDs should fit in int)
                if (anilistId > int.MaxValue)
                {
                    _logger.LogWarning("AniList ID {AniListId} is too large for AniList API", anilistId);
                    return null;
                }

                var intAniListId = (int)anilistId;
                if (TryGetAniListCache(_aniListMediaCache, intAniListId, "media", out AniListMedia cachedMedia))
                {
                    return cachedMedia;
                }

                var query = @"
                    query ($id: Int) {
                        Media(id: $id) {
                            id
                            idMal
                            title {
                                romaji
                                english
                                native
                            }
                            coverImage { large }
                            description
                            genres
                            duration
                            averageScore
                            startDate {
                                year
                                month
                                day
                            }
                            endDate {
                                year
                                month
                                day
                            }
                            status
                            studios(isMain: true) { nodes { name } }
                            tags { name rank isMediaSpoiler isGeneralSpoiler }
                            relations {
                                edges {
                                    relationType
                                    node {
                                        id
                                        type
                                        title {
                                            romaji
                                            english
                                        }
                                        format
                                        type
                                        episodes
                                        season
                                        seasonYear
                                    }
                                }
                            }
                        }
                    }";

                var variables = new { id = intAniListId };
                var request = new { query, variables };

                var jsonRequest = JsonSerializer.Serialize(request);
                using var content = new StringContent(jsonRequest, System.Text.Encoding.UTF8, "application/json");

                await EnforceAniListRateLimitAsync(cancellationToken);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(ExternalRequestTimeout);
                using var response = await _httpClient.PostAsync("https://graphql.anilist.co", content, timeout.Token);
                if (response.IsSuccessStatusCode)
                {
                    var json = await response.Content.ReadAsStringAsync(timeout.Token);
                    var aniListResponse = JsonSerializer.Deserialize<AniListResponse>(json);
                    var media = aniListResponse?.Data?.Media;
                    if (media != null)
                    {
                        StoreAniListCache(_aniListMediaCache, intAniListId, media, "media");
                    }
                    return media;
                }
                else
                {
                    _logger.LogWarning("AniList API returned status code: {StatusCode}", response.StatusCode);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error fetching AniList data for AniList ID {AniListId}", anilistId);
            }

            return null;
        }

        public async Task<int?> GetAniListIdByMalIdAsync(long malId, CancellationToken cancellationToken = default)
        {
            if (malId <= 0 || malId > int.MaxValue)
            {
                return null;
            }

            try
            {
                const string query = @"
                    query ($idMal: Int) {
                        Media(idMal: $idMal, type: ANIME) {
                            id
                        }
                    }";

                var request = new
                {
                    query,
                    variables = new { idMal = (int)malId }
                };

                using var content = new StringContent(
                    JsonSerializer.Serialize(request),
                    System.Text.Encoding.UTF8,
                    "application/json");
                await EnforceAniListRateLimitAsync(cancellationToken);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(ExternalRequestTimeout);
                using var response = await _httpClient.PostAsync("https://graphql.anilist.co", content, timeout.Token);
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogDebug("AniList idMal lookup returned status code: {StatusCode}", response.StatusCode);
                    return null;
                }

                var json = await response.Content.ReadAsStringAsync(timeout.Token);
                var media = JsonSerializer.Deserialize<AniListResponse>(json)?.Data?.Media;
                return media?.Id > 0 ? media.Id : null;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to resolve MAL ID {MalId} to AniList", malId);
                return null;
            }
        }

        public async Task<List<AniListMedia>> SearchAniListAnimeAsync(string query, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return new List<AniListMedia>();
            }

            try
            {
                const string searchQuery = @"
                    query ($search: String) {
                        Page(perPage: 20) {
                            media(search: $search, type: ANIME, sort: SEARCH_MATCH) {
                                id
                                idMal
                                title { romaji english native }
                                coverImage { large }
                                startDate { year }
                            }
                        }
                    }";

                var request = new
                {
                    query = searchQuery,
                    variables = new { search = query }
                };

                await EnforceAniListRateLimitAsync(cancellationToken);
                using var content = new StringContent(
                    JsonSerializer.Serialize(request),
                    System.Text.Encoding.UTF8,
                    "application/json");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(ExternalRequestTimeout);
                using var response = await _httpClient.PostAsync("https://graphql.anilist.co", content, timeout.Token);
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning("AniList search returned status code: {StatusCode}; trying Jikan/MAL", response.StatusCode);
                }
                else
                {
                    var json = await response.Content.ReadAsStringAsync(cancellationToken);
                    var aniListResults = JsonSerializer.Deserialize<AniListResponse>(json)?.Data?.Page?.Media;
                    if (aniListResults?.Count > 0)
                    {
                        return aniListResults;
                    }

                    _logger.LogWarning("AniList search returned no results for {Query}; trying Jikan/MAL", query);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error searching AniList for {Query}", query);
            }

            return await SearchJikanAnimeAsync(query, cancellationToken);

        }

        private async Task<List<AniListMedia>> SearchJikanAnimeAsync(string query, CancellationToken cancellationToken)
        {
            try
            {
                var url = $"https://api.jikan.moe/v4/anime?q={Uri.EscapeDataString(query)}&limit=20&sfw=true";

                // Route manual search through the same timeout/circuit breaker as metadata lookups.
                using var response = await SendJikanRequestAsync(url, "search", cancellationToken);
                if (response == null)
                {
                    _logger.LogWarning("Jikan search unavailable for {Query}; trying Kitsu", query);
                }
                else if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning("Jikan search returned status code: {StatusCode}; trying Kitsu", response.StatusCode);
                }
                else
                {
                    var json = await response.Content.ReadAsStringAsync(cancellationToken);
                    var data = JsonSerializer.Deserialize<JikanSearchResponse>(json)?.Data;
                    var results = data?.Select(anime => new AniListMedia
                    {
                        IdMal = anime.MalId,
                        Title = new AniListTitle
                        {
                            English = anime.TitleEnglish,
                            Romaji = anime.Title,
                            Native = anime.TitleJapanese
                        },
                        StartDate = anime.Aired?.From.HasValue == true
                            ? new AniListDate { Year = anime.Aired.From.Value.Year }
                            : anime.Year.HasValue
                                ? new AniListDate { Year = anime.Year.Value }
                                : null,
                        CoverImage = new AniListImage
                        {
                            Large = anime.Images?.WebP?.ImageUrl ?? anime.Images?.Jpg?.ImageUrl
                        }
                    }).ToList();

                    if (results?.Count > 0)
                    {
                        return results;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error searching Jikan for {Query}", query);
            }

            return await SearchKitsuAnimeAsync(query, cancellationToken);
        }

        private async Task<List<AniListMedia>> SearchKitsuAnimeAsync(string query, CancellationToken cancellationToken)
        {
            try
            {
                var encodedQuery = Uri.EscapeDataString(query);
                var url = $"https://kitsu.io/api/edge/anime?filter%5Btext%5D={encodedQuery}&page%5Blimit%5D=20";
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.TryAddWithoutValidation("User-Agent", "Jellyfin-AnimeMultiSource-Plugin/1.0");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(ExternalRequestTimeout);
                using var response = await _httpClient.SendAsync(request, timeout.Token);
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning("Kitsu search returned status code: {StatusCode}", response.StatusCode);
                    return new List<AniListMedia>();
                }

                var json = await response.Content.ReadAsStringAsync(cancellationToken);
                var data = JsonSerializer.Deserialize<KitsuSearchResponse>(json)?.Data;
                return data?.Select(anime =>
                {
                    var attributes = anime.Attributes;
                    var title = attributes?.CanonicalTitle
                        ?? (attributes?.Titles?.TryGetValue("en", out var englishTitle) == true ? englishTitle : null)
                        ?? (attributes?.Titles?.TryGetValue("ja_jp", out var nativeTitle) == true ? nativeTitle : null);
                    var year = DateTime.TryParse(attributes?.StartDate, out var startDate)
                        ? startDate.Year
                        : (int?)null;

                    return new AniListMedia
                    {
                        KitsuId = anime.Id,
                        Title = new AniListTitle { English = title },
                        StartDate = year.HasValue ? new AniListDate { Year = year } : null,
                        CoverImage = new AniListImage { Large = attributes?.PosterImage?.Original }
                    };
                }).ToList() ?? new List<AniListMedia>();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error searching Kitsu for {Query}", query);
                return new List<AniListMedia>();
            }
        }

        // A franchise's root AniList entry (season 1) reports its OWN status - almost always
        // "FINISHED" for anything but a brand new show, even when a much later season is
        // currently airing. Walks the strict, direct SEQUEL-relation-only chain (never the fuzzy
        // side-story/alternative-format fallback used elsewhere) to whatever the latest known
        // entry is, so callers that need "is this franchise actually still going" - like the
        // series-level Status field - aren't stuck reading season 1's own long-stale verdict.
        public async Task<AniListSeasonDetail?> GetLatestSeasonDetailAsync(int rootAniListId, CancellationToken cancellationToken = default)
        {
            var visited = new HashSet<int> { rootAniListId };
            var current = await GetAniListSeasonDetailAsync(rootAniListId, cancellationToken: cancellationToken);

            while (current?.SequelAniListId is int nextId && visited.Add(nextId))
            {
                var next = await GetAniListSeasonDetailAsync(nextId, cancellationToken: cancellationToken);
                if (next == null)
                {
                    break;
                }

                current = next;
            }

            return current;
        }

        public async Task<AniListSeasonDetail?> GetAniListSeasonDetailAsync(int aniListId, bool forceRefresh = false, CancellationToken cancellationToken = default)
        {
            try
            {
                return await FetchAniListSeasonDetailAsync(aniListId, forceRefresh, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                // Our own timeout. Let out as a cancellation, it would make Jellyfin abort the item's whole refresh.
                _logger.LogWarning("AniList did not answer within {Seconds} s for season {AniListId}", ExternalRequestTimeout.TotalSeconds, aniListId);
                return null;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error fetching AniList season data for AniList ID {AniListId}", aniListId);
                return null;
            }
        }

        private async Task<AniListSeasonDetail?> FetchAniListSeasonDetailAsync(int aniListId, bool forceRefresh, CancellationToken cancellationToken)
        {
            if (!forceRefresh && TryGetAniListCache(_aniListSeasonCache, aniListId, "season", out AniListSeasonDetail cached))
            {
                return cached;
            }

            var query = @"
                query ($id: Int) {
                    Media(id: $id) {
                        id
                        idMal
                        title {
                            romaji
                            english
                            native
                        }
                        description
                        genres
                        duration
                        averageScore
                        startDate { year month day }
                        endDate { year month day }
                        status
                        episodes
                        relations {
                            edges {
                                relationType
                                node { id format type duration episodes season seasonYear }
                            }
                        }
                    }
                }";

            var variables = new { id = aniListId };
            var request = new { query, variables };
            var jsonRequest = JsonSerializer.Serialize(request);
            using var content = new StringContent(jsonRequest, System.Text.Encoding.UTF8, "application/json");

            await EnforceAniListRateLimitAsync(cancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ExternalRequestTimeout);
            using var response = await _httpClient.PostAsync("https://graphql.anilist.co", content, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("AniList season fetch failed for {AniListId} with status {Status}", aniListId, response.StatusCode);
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(timeout.Token);
            var aniListResponse = JsonSerializer.Deserialize<AniListResponse>(json);
            var media = aniListResponse?.Data?.Media;
            if (media == null)
            {
                return null;
            }

            var sequelId = SelectPreferredRelation(media.Relations?.Edges, "SEQUEL", tvOnly: true);

            var detail = new AniListSeasonDetail
            {
                AniListId = media.Id,
                MalId = media.IdMal,
                TitleRomaji = media.Title?.Romaji,
                TitleEnglish = media.Title?.English,
                TitleNative = media.Title?.Native,
                Description = media.Description,
                Genres = media.Genres ?? new List<string>(),
                AverageScore = media.AverageScore,
                StartDate = ToDateTime(media.StartDate),
                EndDate = ToDateTime(media.EndDate),
                Status = media.Status,
                Episodes = media.Episodes,
                Duration = media.Duration,
                SequelAniListId = sequelId,
                Format = media.Format,
                Type = media.Type,
                Relations = media.Relations?.Edges ?? new List<AniListRelationEdge>()
            };

            StoreAniListCache(_aniListSeasonCache, aniListId, detail, "season");
            return detail;
        }

        public async Task<AniListSeasonDetail?> GetSeasonByNumberAsync(int baseAniListId, int seasonNumber, CancellationToken cancellationToken = default)
        {
            if (seasonNumber < 0)
            {
                return null;
            }

            // A single season walk costs one AniList request per season. Refuse absurd numbers
            // (e.g. a folder literally named "Season 50000") instead of blocking refresh for days.
            if (seasonNumber > MaxSeasonWalk)
            {
                _logger.LogWarning("Refusing to walk {SeasonNumber} seasons for AniList ID {AniListId}; limit is {Limit}", seasonNumber, baseAniListId, MaxSeasonWalk);
                return null;
            }

            if (seasonNumber == 0)
            {
                return await GetSpecialSeasonDetailAsync(baseAniListId, cancellationToken);
            }

            if (seasonNumber == 1)
            {
                return await GetAniListSeasonDetailAsync(baseAniListId, cancellationToken: cancellationToken);
            }

            var currentId = baseAniListId;
            AniListSeasonDetail? detail = null;
            // Guard against relation cycles, which would otherwise re-fetch the same seasons.
            var visited = new HashSet<int> { baseAniListId };

            for (int i = 1; i <= seasonNumber; i++)
            {
                detail = await GetAniListSeasonDetailAsync(currentId, cancellationToken: cancellationToken);
                if (detail == null)
                {
                    return null;
                }

                if (i == seasonNumber)
                {
                    return detail;
                }

                var nextId = detail.SequelAniListId;

                // If no direct TV sequel link, try to walk through movies/OVAs until we reach the next TV/TV_SHORT (or season-like) node.
                if (!nextId.HasValue)
                {
                    // The cached detail already contains relations (the GraphQL query requests them),
                    // so there is no need for a second request here.
                    nextId = await ResolveNextTvSequelAsync(detail, cancellationToken);
                }

                if (!nextId.HasValue)
                {
                    _logger.LogWarning("Missing sequel link after season {SeasonIndex} for AniList ID {AniListId}", i, currentId);
                    return null;
                }

                if (!visited.Add(nextId.Value))
                {
                    _logger.LogWarning("AniList relation cycle detected at season {SeasonIndex} for AniList ID {AniListId}", i, currentId);
                    return null;
                }

                currentId = nextId.Value;
            }

            return detail;
        }

        private async Task<int?> ResolveNextTvSequelAsync(AniListSeasonDetail detail, CancellationToken cancellationToken = default)
        {
            var visited = new HashSet<int>();
            var currentDetail = detail;

            while (true)
            {
                var nextId = SelectNextRelation(currentDetail);
                if (!nextId.HasValue)
                {
                    return null;
                }

                if (!visited.Add(nextId.Value))
                {
                    return null;
                }

                var sequelDetail = await GetAniListSeasonDetailAsync(nextId.Value, forceRefresh: true, cancellationToken: cancellationToken);
                if (sequelDetail == null)
                {
                    return null;
                }

                if (IsSeasonCandidate(sequelDetail))
                {
                    return sequelDetail.AniListId;
                }

                currentDetail = sequelDetail;
            }
        }

        private int? SelectNextRelation(AniListSeasonDetail detail)
        {
            if (detail.Relations == null || detail.Relations.Count == 0)
            {
                return null;
            }

            int RelationScore(string relationType)
            {
                return relationType.ToUpperInvariant() switch
                {
                    "SEQUEL" => 3,
                    "SIDE_STORY" => 2,
                    "ALTERNATIVE" => 1,
                    _ => 0
                };
            }

            int FormatScore(AniListRelationEdge edge)
            {
                var format = edge.Node?.Format?.ToUpperInvariant() ?? string.Empty;
                return format switch
                {
                    "TV" => 5,
                    "TV_SHORT" => 4,
                    "ONA" => 3,
                    "OVA" => 2,
                    "MOVIE" => 1,
                    _ => 0
                };
            }

            var candidate = detail.Relations
                .Where(e => e?.Node != null && !string.IsNullOrEmpty(e.Node.Id.ToString()))
                .OrderByDescending(e => IsSeasonCandidateFromEdge(e) ? 1 : 0)
                .ThenByDescending(e => RelationScore(e!.RelationType ?? string.Empty))
                .ThenByDescending(FormatScore)
                .FirstOrDefault();

            return candidate?.Node?.Id;
        }

        private bool IsSeasonCandidateFromEdge(AniListRelationEdge edge)
        {
            var node = edge.Node;
            if (node == null) return false;

            // Use available edge data first; fall back to cached season detail if we have it.
            if (IsTvFormat(node.Format))
            {
                return true;
            }

            // If we have cached detail, reuse to inspect duration.
            if (TryGetAniListCache(_aniListSeasonCache, node.Id, "season", out AniListSeasonDetail cachedDetail))
            {
                return IsSeasonCandidate(cachedDetail);
            }

            return false;
        }

        private bool IsSeasonCandidate(AniListSeasonDetail detail)
        {
            // Season-like if TV/TV_SHORT, or typical episode duration, or specific known long-episode TV entries.
            if (IsTvFormat(detail.Format))
            {
                return true;
            }

            if (detail.Duration.HasValue && detail.Duration.Value <= 60)
            {
                return true;
            }

            var title = (detail.TitleEnglish ?? detail.TitleRomaji ?? detail.TitleNative ?? string.Empty).ToLowerInvariant();
            if (title.Contains("initial d") && title.Contains("third stage"))
            {
                return true;
            }

            return false;
        }
        private async Task<AniListSeasonDetail?> GetSpecialSeasonDetailAsync(int baseAniListId, CancellationToken cancellationToken = default)
        {
            var visited = new HashSet<int>();
            var currentId = baseAniListId;

            while (visited.Add(currentId))
            {
                var detail = await GetAniListSeasonDetailAsync(currentId, cancellationToken: cancellationToken);
                if (detail == null)
                {
                    return null;
                }

                var specialId = SelectSpecialRelation(detail.Relations);
                if (specialId.HasValue)
                {
                    _logger.LogInformation("Using special/OVA AniList ID {SpecialId} for base AniList ID {BaseId}", specialId, baseAniListId);
                    return await GetAniListSeasonDetailAsync(specialId.Value, cancellationToken: cancellationToken);
                }

                if (!detail.SequelAniListId.HasValue)
                {
                    break;
                }

                currentId = detail.SequelAniListId.Value;
            }

            _logger.LogDebug("No specials/OVAs found for base AniList ID {BaseId}", baseAniListId);
            return null;
        }

        public async Task<int> GetRootAniListIdAsync(long aniListId, CancellationToken cancellationToken = default)
        {
            if (aniListId > int.MaxValue) return (int)aniListId;
            var startId = (int)aniListId;

            if (TryGetAniListCache(_aniListRootCache, startId, "root", out int cachedRoot))
            {
                return cachedRoot;
            }

            var visited = new HashSet<int>();
            var currentId = startId;

            while (!visited.Contains(currentId))
            {
                visited.Add(currentId);
                var media = await GetAniListAnimeAsync(currentId, cancellationToken);
                if (media == null)
                {
                    // AniList did not answer: the walk stopped halfway, so this is not a root worth keeping for 30 days.
                    _logger.LogWarning("AniList did not answer for {CurrentId}; the root of AniList {AniListId} is not cached", currentId, startId);
                    return currentId;
                }

                if (media.Relations?.Edges == null)
                {
                    break;
                }

                var prequelId = SelectPreferredRelation(media.Relations.Edges, "PREQUEL", tvOnly: true);
                if (prequelId.HasValue)
                {
                    currentId = prequelId.Value;
                    continue;
                }

                break;
            }

            StoreAniListCache(_aniListRootCache, startId, currentId, "root");
            return currentId;
        }

        public string? ParseJikanDuration(string? duration)
        {
            if (string.IsNullOrEmpty(duration)) return null;

            // Jikan returns duration like "24 min per ep" for series, but "1 hr 46 min" or "2 hr"
            // for movies - count the hours too instead of reading "1 hr 46 min" as 46 minutes.
            var hours = System.Text.RegularExpressions.Regex.Match(duration, @"(\d+)\s*hr");
            var minutes = System.Text.RegularExpressions.Regex.Match(duration, @"(\d+)\s*min");
            if (!hours.Success && !minutes.Success)
            {
                return null;
            }

            var total = (hours.Success ? int.Parse(hours.Groups[1].Value, CultureInfo.InvariantCulture) * 60 : 0)
                + (minutes.Success ? int.Parse(minutes.Groups[1].Value, CultureInfo.InvariantCulture) : 0);
            return total.ToString(CultureInfo.InvariantCulture);
        }

        public string MapJikanStatus(string? jikanStatus)
        {
            return jikanStatus?.ToLower() switch
            {
                "currently airing" => "Continuing",
                "finished airing" => "Ended",
                "not yet aired" => "Not yet released",
                _ => jikanStatus ?? "Unknown"
            };
        }

        // Fallback for when Jikan has no usable status for a title (e.g. incomplete MAL mapping) -
        // AniList's own status is used instead of silently defaulting to "not yet released", which
        // is obviously wrong for a show that already has downloaded/aired episodes in the library.
        public string MapAniListStatus(string? aniListStatus)
        {
            return aniListStatus?.ToUpperInvariant() switch
            {
                "RELEASING" => "Continuing",
                "FINISHED" => "Ended",
                "NOT_YET_RELEASED" => "Not yet released",
                "CANCELLED" => "Ended",
                // Between seasons/cours, not permanently over - matches how this plugin already
                // treats long hiatuses elsewhere (e.g. Devil Is a Part-Timer, 2013 -> 2022).
                "HIATUS" => "Continuing",
                _ => aniListStatus ?? "Unknown"
            };
        }

        public List<string> CombineGenres(JikanAnime? jikanData, AniListMedia? aniListData, List<string> approvedGenres)
        {
            var allGenres = new List<string>();

            // Add genres from Jikan - filter out null names
            if (jikanData != null)
            {
                if (jikanData.Genres != null)
                    allGenres.AddRange(jikanData.Genres.Select(g => g.Name).Where(name => !string.IsNullOrEmpty(name))!);

                if (jikanData.Themes != null)
                    allGenres.AddRange(jikanData.Themes.Select(g => g.Name).Where(name => !string.IsNullOrEmpty(name))!);

                if (jikanData.ExplicitGenres != null)
                    allGenres.AddRange(jikanData.ExplicitGenres.Select(g => g.Name).Where(name => !string.IsNullOrEmpty(name))!);

                if (jikanData.Demographics != null)
                    allGenres.AddRange(jikanData.Demographics.Select(g => g.Name).Where(name => !string.IsNullOrEmpty(name))!);
            }

            // Add genres from AniList - filter out nulls
            if (aniListData?.Genres != null)
            {
                allGenres.AddRange(aniListData.Genres.Where(genre => !string.IsNullOrEmpty(genre)));
            }

            // Filter by approved genres if provided
            if (approvedGenres.Any())
            {
                allGenres = allGenres
                    .Where(genre => !string.IsNullOrEmpty(genre))
                    .Where(genre => approvedGenres.Contains(genre, StringComparer.OrdinalIgnoreCase))
                    .ToList();
            }

            return allGenres.Distinct().ToList();
        }

        /// <summary>Jikan's studios; AniList's main studios only when Jikan gave none (it is often paused or unreachable).</summary>
        public List<string> GetStudios(JikanAnime? jikanData, AniListMedia? aniListData = null)
        {
            var studios = new List<string>();

            if (jikanData?.Studios != null)
            {
                studios.AddRange(jikanData.Studios.Select(s => s.Name).Where(name => !string.IsNullOrEmpty(name))!);
            }

            studios = studios.Where(s => !string.IsNullOrEmpty(s)).Distinct().ToList();
            if (studios.Count == 0 && aniListData?.Studios?.Nodes != null)
            {
                studios = aniListData.Studios.Nodes
                    .Select(n => n?.Name?.Trim())
                    .Where(name => !string.IsNullOrEmpty(name))
                    .Select(name => name!)
                    .Distinct()
                    .ToList();
            }

            return studios;
        }

        /// <summary>
        /// AniList's tags, the stand-in when AniDB gives none (no AniDB id, an empty answer, AniDB paused or failing):
        /// only tags AniList's users rank at least <see cref="AniListTagMinRank"/>% relevant, never spoilers, through the
        /// same <see cref="TagFilterService"/> as AniDB's. Empty for cache entries written before tags were fetched.
        /// </summary>
        public List<string> GetAniListTags(AniListMedia? aniListData)
        {
            if (aniListData?.Tags == null)
            {
                return new List<string>();
            }

            var names = aniListData.Tags
                .Where(t => t != null
                    && t.Rank >= AniListTagMinRank
                    && t.IsMediaSpoiler != true
                    && t.IsGeneralSpoiler != true
                    && !string.IsNullOrWhiteSpace(t.Name))
                .Select(t => t.Name!)
                .ToList();

            return _tagFilterService.FilterTags(names);
        }

        public async Task<List<PersonInfo>> GetPeopleAsync(long anilistId, long malId, CancellationToken cancellationToken = default)
        {
            var people = new List<PersonInfo>();

            try
            {
                // Try AniList first for people data
                var aniListPeople = await GetAniListPeopleAsync(anilistId, cancellationToken);
                if (aniListPeople != null)
                {
                    people.AddRange(aniListPeople);
                }

                // If we don't have enough people, try Jikan as fallback
                if (people.Count < 5 && malId > 0)
                {
                    var jikanPeople = await GetJikanPeopleAsync(malId, cancellationToken);
                    if (jikanPeople != null)
                    {
                        // Merge without duplicates
                        foreach (var person in jikanPeople)
                        {
                            if (!people.Any(p => p.Name == person.Name && p.Role == person.Role))
                            {
                                people.Add(person);
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error fetching people data for AniList {AniListId}, MAL {MalId}", anilistId, malId);
            }

            // People images are later fetched by Jellyfin core, outside this plugin's proxy, so
            // sanitize cached and freshly parsed values before handing them back.
            foreach (var person in people)
            {
                person.ImageUrl = SafeImageUrl(person.ImageUrl);
            }

            // Fresh copies: the lists above are cached and Jellyfin writes the database id of a saved person back onto the
            // object it was given (see EntryDetailsLoader.ClonePerson).
            return people.Select(EntryDetailsLoader.ClonePerson).ToList();        }

        private static string? SafeImageUrl(string? url)
        {
            return ImageUrlValidator.IsAllowed(url) ? url : null;
        }

        private async Task<List<PersonInfo>> GetAniListPeopleAsync(long anilistId, CancellationToken cancellationToken = default)
        {
            try
            {
                if (anilistId > int.MaxValue) return new List<PersonInfo>();
                var intAniListId = (int)anilistId;
                if (TryGetAniListCache(_aniListPeopleCache, intAniListId, "people", out List<PersonInfo> cached))
                {
                    return new List<PersonInfo>(cached);
                }

                var query = @"
                    query ($id: Int) {
                        Media(id: $id) {
                            characters(perPage: 50, sort: ROLE) {
                                edges {
                                    node {
                                        id
                                        name {
                                            full
                                        }
                                        image {
                                            large
                                        }
                                    }
                                    role
                                    voiceActors(language: JAPANESE) {
                                        id
                                        name {
                                            full
                                        }
                                        image {
                                            large
                                        }
                                    }
                                }
                            }
                            staff(perPage: 50, sort: RELEVANCE) {
                                edges {
                                    node {
                                        id
                                        name {
                                            full
                                        }
                                        image {
                                            large
                                        }
                                    }
                                    role
                                }
                            }
                        }
                    }";

                var variables = new { id = intAniListId };
                var request = new { query, variables };

                var jsonRequest = JsonSerializer.Serialize(request);
                using var content = new StringContent(jsonRequest, System.Text.Encoding.UTF8, "application/json");

                await EnforceAniListRateLimitAsync(cancellationToken);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(ExternalRequestTimeout);
                using var response = await _httpClient.PostAsync("https://graphql.anilist.co", content, timeout.Token);
                if (response.IsSuccessStatusCode)
                {
                    var json = await response.Content.ReadAsStringAsync(timeout.Token);
                    var aniListResponse = JsonSerializer.Deserialize<AniListResponse>(json);
                    var people = ParseAniListPeople(aniListResponse?.Data?.Media);
                    StoreAniListCache(_aniListPeopleCache, intAniListId, new List<PersonInfo>(people), "people", AniListMaxPeopleCacheEntries);
                    return people;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error fetching AniList people data for ID {AniListId}", anilistId);
            }

            return new List<PersonInfo>();
        }

        private async Task<List<PersonInfo>> GetJikanPeopleAsync(long malId, CancellationToken cancellationToken = default)
        {
            try
            {
                if (malId > int.MaxValue) return new List<PersonInfo>();
                var intMalId = (int)malId;

                var url = $"https://api.jikan.moe/v4/anime/{intMalId}/characters";
                using var response = await SendJikanRequestAsync(url, "people", cancellationToken);

                if (response != null && response.IsSuccessStatusCode)
                {
                    var json = await response.Content.ReadAsStringAsync(cancellationToken);
                    var jikanResponse = JsonSerializer.Deserialize<JikanCharactersResponse>(json);
                    return ParseJikanPeople(jikanResponse?.Data);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error fetching Jikan people data for MAL ID {MalId}", malId);
            }

            return new List<PersonInfo>();
        }

        private List<PersonInfo> ParseAniListPeople(AniListMedia? media)
        {
            var people = new List<PersonInfo>();

            if (media?.Characters?.Edges != null)
            {
                foreach (var characterEdge in media.Characters.Edges)
                {
                    if (characterEdge?.Node == null)
                        continue;

                    // Only add voice actors; skip character entries
                    if (characterEdge.VoiceActors != null)
                    {
                        foreach (var va in characterEdge.VoiceActors)
                        {
                            people.Add(new PersonInfo
                            {
                                Name = va.Name?.Full ?? "Unknown VA",
                                Role = $"Voice - {characterEdge.Node.Name?.Full}",
                                ImageUrl = SafeImageUrl(va.Image?.Large)
                            });
                        }
                    }
                }
            }

            if (media?.Staff?.Edges != null)
            {
                foreach (var staffEdge in media.Staff.Edges)
                {
                    if (staffEdge?.Node != null)
                    {
                        people.Add(new PersonInfo
                        {
                            Name = staffEdge.Node.Name?.Full ?? "Unknown Staff",
                            Role = staffEdge.Role ?? "Staff",
                            ImageUrl = SafeImageUrl(staffEdge.Node.Image?.Large)
                        });
                    }
                }
            }

            return people;
        }

        private List<PersonInfo> ParseJikanPeople(List<JikanCharacter>? characters)
        {
            var people = new List<PersonInfo>();

            if (characters != null)
            {
                foreach (var character in characters)
                {
                    if (character?.Character == null)
                        continue;

                    // Only add voice actors; skip character entries
                    if (character.VoiceActors != null)
                    {
                        foreach (var va in character.VoiceActors)
                        {
                            people.Add(new PersonInfo
                            {
                                Name = va.Person?.Name ?? "Unknown VA",
                                Role = $"Voice - {character.Character.Name}",
                                // Keep this compatible with the current Jellyfin PersonInfo model.
                                ImageUrl = SafeImageUrl(va.Person?.Images?.WebP?.ImageUrl)
                            });
                        }
                    }
                }
            }

            return people;
        }

        public List<SeasonRelation> GetSequelRelations(AniListMedia aniList)
        {
            var result = new List<SeasonRelation>();
            if (aniList?.Relations?.Edges == null) return result;

            foreach (var edge in aniList.Relations.Edges)
            {
                if (!string.Equals(edge?.RelationType, "SEQUEL", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (edge?.Node == null)
                    continue;

                var format = edge.Node.Format?.ToUpperInvariant() ?? string.Empty;
                if (format is not ("TV" or "TV_SHORT"))
                    continue;

                result.Add(new SeasonRelation
                {
                    RelationType = edge.RelationType ?? "SEQUEL",
                    AniListId = edge.Node.Id,
                    Title = edge.Node.Title?.Romaji,
                    TitleEnglish = edge.Node.Title?.English,
                    Format = edge.Node.Format,
                    Season = edge.Node.Season,
                    SeasonYear = edge.Node.SeasonYear,
                    Episodes = edge.Node.Episodes
                });
            }

            return result;
        }

        // Replace the GetAniDbTagsAsync method with this version that handles compression:
        public async Task<List<string>> GetAniDbTagsAsync(
            long anidbId,
            string clientName,
            string clientVersion,
            int rateLimitMs = 2000,
            CancellationToken cancellationToken = default)
        {
            var data = await GetAniDbDataAsync(anidbId, clientName, clientVersion, rateLimitMs, cancellationToken);
            return data.Tags;
        }

        // Fallback title source for when neither Jikan nor AniList have data for a mapping
        // (e.g. Fribb hasn't cross-referenced anilist_id/mal_id yet, but anidb_id is known).
        // Shares the same cache entry as GetAniDbTagsAsync, so this is a free lookup whenever
        // tags were already fetched for the same AniDB id.
        public async Task<string?> GetAniDbMainTitleAsync(
            long anidbId,
            string clientName,
            string clientVersion,
            int rateLimitMs = 2000,
            CancellationToken cancellationToken = default)
        {
            var data = await GetAniDbDataAsync(anidbId, clientName, clientVersion, rateLimitMs, cancellationToken);
            return data.MainTitle;
        }

        private async Task<(List<string> Tags, string? MainTitle)> GetAniDbDataAsync(
            long anidbId,
            string clientName,
            string clientVersion,
            int rateLimitMs = 2000,
            CancellationToken cancellationToken = default)
        {
            EnsurePersistentCacheLoaded();

            if (TryGetFreshAniDbCache(anidbId, out var cachedData))
            {
                return cachedData;
            }

            if (IsAniDbLookupPaused(anidbId))
            {
                return GetStaleAniDbData(anidbId);
            }

            if (IsAniDbTemporarilyBanned(out var remainingBan, out var banReason))
            {
                LogAniDbPaused(remainingBan, banReason);
                return GetStaleAniDbData(anidbId);
            }

            // A stale entry stays in the cache until a fresh answer replaces it: it is the
            // fallback when AniDB is paused, fails, or answers with a ban.
            var tags = new List<string>();
            string? mainTitle = null;
            var fetched = false;
            var sent = false;

            await AniDbRequestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // While this caller waited on the gate, another one (series and season providers
                // ask for the same aid) may have fetched this anime or been told AniDB is banning us.
                if (TryGetFreshAniDbCache(anidbId, out cachedData))
                {
                    return cachedData;
                }

                if (IsAniDbLookupPaused(anidbId))
                {
                    return GetStaleAniDbData(anidbId);
                }

                if (IsAniDbTemporarilyBanned(out remainingBan, out banReason))
                {
                    LogAniDbPaused(remainingBan, banReason);
                    return GetStaleAniDbData(anidbId);
                }

                await WaitForAniDbRequestSlotAsync(rateLimitMs, cancellationToken).ConfigureAwait(false);

                // AniDB HTTP API URL
                var url = $"http://api.anidb.net:9001/httpapi?request=anime&client={clientName}&clientver={clientVersion}&protover=1&aid={anidbId}";

                _logger.LogDebug("Fetching AniDB tags from: {Url}", url);

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(AniDbRequestTimeout);

                // Set before asking, so that a rate limit, a ban or a cancelled request counts as an access of this id too.
                // Only a usable answer removes it.
                _aniDbRetryAfter[anidbId] = DateTimeOffset.UtcNow + AniDbFailedLookupPause;
                sent = true;
                using var response = await _httpClient.GetAsync(url, timeout.Token);
                _lastAniDbRequest = DateTime.UtcNow;

                if (IsAniDbRateLimited(response))
                {
                    var backoff = GetRetryAfterDelay(response, AniDbRateLimitBackoff);
                    SetAniDbRateLimitPause($"AniDB rate-limit response ({(int)response.StatusCode} {response.StatusCode})", backoff);
                    return GetStaleAniDbData(anidbId);
                }

                if (response.IsSuccessStatusCode)
                {
                    string xmlContent;

                    // Try to read as string first (in case HttpClient already handled decompression)
                    try
                    {
                        xmlContent = await response.Content.ReadAsStringAsync(cancellationToken);
                        _logger.LogDebug("Read AniDB response as string, length: {Length}", xmlContent.Length);
                    }
                    catch
                    {
                        // If reading as string fails, try manual decompression
                        _logger.LogDebug("Failed to read as string, trying manual decompression...");
                        byte[] responseData = await response.Content.ReadAsByteArrayAsync(cancellationToken);

                        if (IsGzipped(responseData))
                        {
                            xmlContent = DecompressGzip(responseData);
                        }
                        else
                        {
                            xmlContent = System.Text.Encoding.UTF8.GetString(responseData);
                        }
                    }

                    _logger.LogDebug("Final AniDB response length: {Length} chars", xmlContent.Length);

                    if (ContainsAniDbBanMessage(xmlContent))
                    {
                        var snippet = xmlContent.Substring(0, Math.Min(xmlContent.Length, 160));
                        _logger.LogWarning("AniDB response looked like a ban/limit notice. First 160 chars: {Snippet}", snippet);
                        HandleAniDbNotice(xmlContent);
                        return GetStaleAniDbData(anidbId);
                    }

                    // Parse XML response
                    var animeData = ParseAniDbXml(xmlContent);
                    mainTitle = ExtractAniDbMainTitle(animeData);

                    if (animeData?.Tags?.TagList != null)
                    {
                        // Remove weight filter to get ALL tags, then filter through TagFilterService
                        var allTags = animeData.Tags.TagList
                            .Where(tag => !string.IsNullOrEmpty(tag.Name))
                            .Select(tag => tag.Name!)
                            .Distinct()
                            .ToList();

                        _logger.LogDebug("Found {Count} AniDB tags for ID {AniDbId} (no weight filter)", tags.Count, anidbId);

                        // Apply tag filtering
                        tags = _tagFilterService.FilterTags(allTags);
                        _tagFilterService.LogFilteredTags(_logger, allTags, tags);

                        _logger.LogDebug("Found {Count} filtered AniDB tags for ID {AniDbId}", tags.Count, anidbId);
                    }
                    else
                    {
                        _logger.LogWarning("No tags found in AniDB response for ID {AniDbId}", anidbId);
                    }

                    if (animeData != null)
                    {
                        var cacheEntry = new AniDbCacheEntry(DateTimeOffset.UtcNow, new List<string>(tags), mainTitle);
                        _aniDbCache[anidbId] = cacheEntry;
                        _aniDbRetryAfter.TryRemove(anidbId, out _);
                        TrimAniDbCache();
                        _logger.LogInformation("AniDB cache stored for ID {AniDbId} with {TagCount} tags and title '{MainTitle}'", anidbId, tags.Count, mainTitle);
                        PersistCachesToDiskSafe();
                        fetched = true;
                    }
                    else
                    {
                        PauseAniDbLookup(anidbId, AniDbFailedLookupPause);
                    }
                }
                else
                {
                    // Rate-limit statuses (403/429/503) already returned above.
                    _logger.LogWarning("AniDB API returned status code: {StatusCode}", response.StatusCode);
                    PauseAniDbLookup(anidbId, AniDbFailedLookupPause);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                if (sent)
                {
                    _lastAniDbRequest = DateTime.UtcNow;
                    PersistCachesToDiskSafe();
                }

                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error fetching AniDB tags for ID {AniDbId}", anidbId);
                _lastAniDbRequest = DateTime.UtcNow;
                var unreachable = ex is HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError };
                PauseAniDbLookup(anidbId, unreachable ? AniDbUnreachablePause : AniDbFailedLookupPause);
            }
            finally
            {
                AniDbRequestGate.Release();
            }

            return fetched ? (tags, mainTitle) : GetStaleAniDbData(anidbId);
        }

        private bool TryGetFreshAniDbCache(long anidbId, out (List<string> Tags, string? MainTitle) data)
        {
            var now = DateTimeOffset.UtcNow;
            if (_aniDbCache.TryGetValue(anidbId, out var cached) &&
                now - cached.CachedAt < (cached.Tags.Count == 0 ? AniDbEmptyTagsCacheDuration : AniDbCacheDuration))
            {
                _logger.LogInformation("AniDB cache hit for ID {AniDbId} (age: {Age:F1} minutes)", anidbId, (now - cached.CachedAt).TotalMinutes);
                data = (new List<string>(cached.Tags), cached.MainTitle);
                return true;
            }

            data = default;
            return false;
        }

        private static bool IsAniDbLookupPaused(long anidbId)
        {
            return _aniDbRetryAfter.TryGetValue(anidbId, out var until) && DateTimeOffset.UtcNow < until;
        }

        private void PauseAniDbLookup(long anidbId, TimeSpan duration)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var expired in _aniDbRetryAfter.Where(pair => pair.Value <= now).Select(pair => pair.Key).ToList())
            {
                _aniDbRetryAfter.TryRemove(expired, out _);
            }

            _aniDbRetryAfter[anidbId] = now + duration;
            _logger.LogInformation("AniDB gave no usable answer for ID {AniDbId}; not asking for it again for {Hours:F0} hours", anidbId, duration.TotalHours);
            PersistCachesToDiskSafe();
        }

        // An expired entry (still within the persistent cache's 30 days) is better than nothing
        // when AniDB can't be asked.
        private (List<string> Tags, string? MainTitle) GetStaleAniDbData(long anidbId)
        {
            if (_aniDbCache.TryGetValue(anidbId, out var cached))
            {
                _logger.LogDebug("Using stale AniDB cache for ID {AniDbId} (age: {Age:F1} hours)", anidbId, (DateTimeOffset.UtcNow - cached.CachedAt).TotalHours);
                return (new List<string>(cached.Tags), cached.MainTitle);
            }

            return (new List<string>(), null);
        }

        // Caller must hold AniDbRequestGate.
        private async Task WaitForAniDbRequestSlotAsync(int rateLimitMs, CancellationToken cancellationToken)
        {
            var rateContext = GetAniDbRateLimitContext(rateLimitMs);
            var timeSinceLastRequest = DateTime.UtcNow - _lastAniDbRequest;
            var waitMs = Math.Max(0, rateContext.EffectiveRateLimitMs - (int)timeSinceLastRequest.TotalMilliseconds);
            if (waitMs > 0)
            {
                _logger.LogInformation("AniDB rate limiting: waiting {WaitMs} ms before request #{RequestNumber} (mode: {Mode}, date: {Date})",
                    waitMs,
                    rateContext.RequestNumber,
                    rateContext.IsSlowMode ? "slow" : "fast",
                    rateContext.Date.ToString("yyyy-MM-dd"));
                await Task.Delay(waitMs, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                _logger.LogDebug("AniDB rate limiting: no wait needed before request #{RequestNumber} (mode: {Mode}, date: {Date})",
                    rateContext.RequestNumber,
                    rateContext.IsSlowMode ? "slow" : "fast",
                    rateContext.Date.ToString("yyyy-MM-dd"));
            }
        }

        // Helper method to check if data is gzipped
        private bool IsGzipped(byte[] data)
        {
            // Gzip format starts with 0x1F 0x8B
            return data.Length > 2 && data[0] == 0x1F && data[1] == 0x8B;
        }

        // Helper method to decompress gzipped data
        private string DecompressGzip(byte[] compressedData)
        {
            try
            {
                using var compressedStream = new MemoryStream(compressedData);
                using var gzipStream = new GZipStream(compressedStream, CompressionMode.Decompress);
                using var reader = new StreamReader(gzipStream, System.Text.Encoding.UTF8);
                return reader.ReadToEnd();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error decompressing gzipped response");
                throw;
            }
        }

        // Also update the TestAniDbConnectionAsync method to handle compression:
        public async Task<bool> TestAniDbConnectionAsync(string clientName, string clientVersion, CancellationToken cancellationToken = default)
        {
            EnsurePersistentCacheLoaded();

            // Any access while banned extends AniDB's ban: a test must not knock on the door either.
            if (IsAniDbTemporarilyBanned(out var remainingBan, out var banReason))
            {
                _logger.LogWarning("AniDB API connection test skipped: requests paused until {BanUntil:u} (remaining {Remaining:F1} hours) because {Reason}", DateTimeOffset.UtcNow + remainingBan, remainingBan.TotalHours, banReason);
                return false;
            }

            await AniDbRequestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (IsAniDbTemporarilyBanned(out remainingBan, out banReason))
                {
                    _logger.LogWarning("AniDB API connection test skipped: requests paused until {BanUntil:u} (remaining {Remaining:F1} hours) because {Reason}", DateTimeOffset.UtcNow + remainingBan, remainingBan.TotalHours, banReason);
                    return false;
                }

                await WaitForAniDbRequestSlotAsync(2000, cancellationToken).ConfigureAwait(false);

                // Test with a known working anime (Natsume's Book of Friends - AniDB ID 5787)
                var testUrl = $"http://api.anidb.net:9001/httpapi?request=anime&client={clientName}&clientver={clientVersion}&protover=1&aid=5787";

                using var response = await _httpClient.GetAsync(testUrl, cancellationToken).ConfigureAwait(false);
                _lastAniDbRequest = DateTime.UtcNow;

                if (IsAniDbRateLimited(response))
                {
                    var backoff = GetRetryAfterDelay(response, AniDbRateLimitBackoff);
                    SetAniDbRateLimitPause($"AniDB rate-limit response ({(int)response.StatusCode} {response.StatusCode})", backoff);
                    return false;
                }

                if (response.IsSuccessStatusCode)
                {
                    byte[] responseData = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                    string content;

                    if (IsGzipped(responseData))
                    {
                        content = DecompressGzip(responseData);
                    }
                    else
                    {
                        content = System.Text.Encoding.UTF8.GetString(responseData);
                    }

                    if (ContainsAniDbBanMessage(content))
                    {
                        HandleAniDbNotice(content);
                        return false;
                    }

                    if (!string.IsNullOrEmpty(content) && content.Contains("<anime"))
                    {
                        _logger.LogInformation("AniDB API connection test successful");
                        return true;
                    }
                }

                _logger.LogWarning("AniDB API connection test failed. Status: {StatusCode}", response.StatusCode);
                return false;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "AniDB API connection test failed with exception");
                return false;
            }
            finally
            {
                AniDbRequestGate.Release();
            }
        }

        private string CleanXmlContent(string xmlContent)
        {
            if (string.IsNullOrEmpty(xmlContent))
                return xmlContent;

            try
            {
                // Remove any invalid XML characters (like 0x1F)
                // Valid XML characters: #x9 | #xA | #xD | [#x20-#xD7FF] | [#xE000-#xFFFD] | [#x10000-#x10FFFF]
                var validChars = xmlContent.Where(ch =>
                    ch == 0x9 ||
                    ch == 0xA ||
                    ch == 0xD ||
                    (ch >= 0x20 && ch <= 0xD7FF) ||
                    (ch >= 0xE000 && ch <= 0xFFFD) ||
                    (ch >= 0x10000 && ch <= 0x10FFFF)
                ).ToArray();

                var cleaned = new string(validChars);

                // Also try to detect if this might be an error message instead of XML
                if (cleaned.Contains("error") || cleaned.Contains("Error") || cleaned.Length < 10)
                {
                    _logger.LogWarning("AniDB response appears to be an error or too short: {Content}", cleaned);
                    return string.Empty;
                }

                return cleaned;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error cleaning XML content");
                return string.Empty;
            }
        }

        private AniDbAnime? ParseAniDbXml(string xmlContent)
        {
            if (string.IsNullOrEmpty(xmlContent))
                return null;

            try
            {
                // First, let's check if this looks like valid XML
                if (!xmlContent.TrimStart().StartsWith("<"))
                {
                    _logger.LogWarning("AniDB response doesn't start with XML tag: {First100Chars}", xmlContent.Substring(0, Math.Min(100, xmlContent.Length)));
                    return null;
                }

                var serializer = new XmlSerializer(typeof(AniDbAnime));
                using var reader = new StringReader(xmlContent);
                return (AniDbAnime?)serializer.Deserialize(reader);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error parsing AniDB XML response. First 200 chars: {Content}",
                    xmlContent.Substring(0, Math.Min(200, xmlContent.Length)));
                return null;
            }
        }

        // AniDB lists several title variants per anime (type: main/official/short/synonym,
        // language: x-jat/ja/en/...). "main" is AniDB's own canonical (romaji) title; fall back
        // to an official English title, then to whatever title is present.
        private static string? ExtractAniDbMainTitle(AniDbAnime? animeData)
        {
            var titles = animeData?.Titles?.TitleList;
            if (titles == null || titles.Count == 0)
            {
                return null;
            }

            return titles.FirstOrDefault(t => string.Equals(t.Type, "main", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(t.Value))?.Value
                ?? titles.FirstOrDefault(t => string.Equals(t.Type, "official", StringComparison.OrdinalIgnoreCase) && string.Equals(t.Language, "en", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(t.Value))?.Value
                ?? titles.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.Value))?.Value;
        }

        private AniDbRateLimitContext GetAniDbRateLimitContext(int configuredRateLimitMs)
        {
            lock (AniDbRateLock)
            {
                // Never let a zero/negative value disable AniDB throttling.
                var safeConfiguredRateLimitMs = Math.Max(1000, configuredRateLimitMs);
                var today = DateTime.UtcNow.Date;
                if (today != _aniDbDailyCountDate)
                {
                    _aniDbDailyCountDate = today;
                    _aniDbDailyRequestCount = 0;
                    _logger.LogInformation("AniDB daily counter reset for {Date}", today.ToString("yyyy-MM-dd"));
                }

                var isSlowMode = _aniDbDailyRequestCount >= AniDbDailySoftCap;
                var effective = isSlowMode
                    ? Math.Max(AniDbSlowRateLimitMs, safeConfiguredRateLimitMs)
                    : safeConfiguredRateLimitMs;

                _aniDbDailyRequestCount++;
                return new AniDbRateLimitContext(effective, _aniDbDailyRequestCount, isSlowMode, _aniDbDailyCountDate);
            }
        }

        private bool IsAniDbTemporarilyBanned(out TimeSpan remaining, out string reason)
        {
            lock (AniDbBanLock)
            {
                var now = DateTimeOffset.UtcNow;
                if (now < _aniDbBanUntil)
                {
                    remaining = _aniDbBanUntil - now;
                    reason = _aniDbBanReason;
                    return true;
                }

                remaining = TimeSpan.Zero;
                reason = string.Empty;
                return false;
            }
        }

        // One Warning per pause (the first skipped lookup, also after a restart); the rest at Debug.
        private void LogAniDbPaused(TimeSpan remaining, string reason)
        {
            bool first;
            lock (AniDbBanLock)
            {
                first = !_aniDbPauseLogged;
                _aniDbPauseLogged = true;
            }

            _logger.Log(
                first ? LogLevel.Warning : LogLevel.Debug,
                "AniDB requests paused until {BanUntil:u} (remaining {Remaining:F1} hours) because {Reason}; AniDB lookups are skipped until then",
                DateTimeOffset.UtcNow + remaining,
                remaining.TotalHours,
                reason);
        }

        // A "banned" notice is a real ban (long pause); any other limit notice is a rate limit.
        private void HandleAniDbNotice(string content)
        {
            if (IsAniDbBannedNotice(content))
            {
                SetAniDbBan("AniDB answered that this client is banned");
            }
            else
            {
                SetAniDbRateLimitPause("AniDB response contained a rate-limit notice", AniDbRateLimitBackoff);
            }
        }

        private static bool IsAniDbBannedNotice(string content)
        {
            var lowered = content.ToLowerInvariant();
            return lowered.Contains("banned") ||
                   lowered.Contains("temporary ban") ||
                   lowered.Contains("permanent ban");
        }

        private void SetAniDbBan(string reason)
        {
            lock (AniDbBanLock)
            {
                var now = DateTimeOffset.UtcNow;
                var length = AniDbBanInitialPause;
                if (_aniDbLastBanLength > TimeSpan.Zero && now - _aniDbLastBanUntil < AniDbBanRepeatWindow)
                {
                    var doubled = TimeSpan.FromTicks(_aniDbLastBanLength.Ticks * 2);
                    length = doubled > AniDbBanMaxPause ? AniDbBanMaxPause : doubled;
                }

                _aniDbLastBanUntil = now + length;
                _aniDbLastBanLength = length;
                ApplyAniDbPauseLocked(now, reason, length, isBan: true);
            }

            PersistCachesToDiskSafe();
        }

        private void SetAniDbRateLimitPause(string reason, TimeSpan duration)
        {
            lock (AniDbBanLock)
            {
                ApplyAniDbPauseLocked(DateTimeOffset.UtcNow, reason, duration, isBan: false);
            }

            PersistCachesToDiskSafe();
        }

        // Caller must hold AniDbBanLock. A shorter pause never cuts a longer one short.
        private void ApplyAniDbPauseLocked(DateTimeOffset now, string reason, TimeSpan duration, bool isBan)
        {
            var until = now + duration;
            if (until > _aniDbBanUntil)
            {
                _aniDbBanUntil = until;
                _aniDbBanReason = reason;
                _aniDbPauseLength = duration;
                _aniDbPauseIsBan = isBan;
                _aniDbPauseLogged = false;
            }

            _logger.LogWarning(
                "AniDB {Kind} pause set for {Duration:F1} hours due to {Reason}. Next attempt after {BanUntil:u}",
                isBan ? "ban" : "rate-limit",
                duration.TotalHours,
                reason,
                _aniDbBanUntil);
        }

        private AniDbPauseState? CaptureAniDbPauseState()
        {
            lock (AniDbBanLock)
            {
                var now = DateTimeOffset.UtcNow;
                var pauseActive = now < _aniDbBanUntil;
                var lastBanRelevant = _aniDbLastBanLength > TimeSpan.Zero && now - _aniDbLastBanUntil < AniDbBanRepeatWindow;
                if (!pauseActive && !lastBanRelevant)
                {
                    return null;
                }

                return new AniDbPauseState
                {
                    Until = pauseActive ? _aniDbBanUntil : (DateTimeOffset?)null,
                    Reason = pauseActive ? _aniDbBanReason : null,
                    IsBan = pauseActive && _aniDbPauseIsBan,
                    LengthMinutes = pauseActive ? _aniDbPauseLength.TotalMinutes : 0,
                    LastBanUntil = lastBanRelevant ? _aniDbLastBanUntil : (DateTimeOffset?)null,
                    LastBanLengthMinutes = lastBanRelevant ? _aniDbLastBanLength.TotalMinutes : 0
                };
            }
        }

        private void RestoreAniDbPauseState(AniDbPauseState? state)
        {
            if (state == null)
            {
                return;
            }

            lock (AniDbBanLock)
            {
                var now = DateTimeOffset.UtcNow;

                if (state.LastBanUntil.HasValue &&
                    state.LastBanLengthMinutes > 0 &&
                    now - state.LastBanUntil.Value < AniDbBanRepeatWindow &&
                    state.LastBanUntil.Value > _aniDbLastBanUntil)
                {
                    var lastLength = TimeSpan.FromMinutes(state.LastBanLengthMinutes);
                    _aniDbLastBanUntil = state.LastBanUntil.Value;
                    _aniDbLastBanLength = lastLength > AniDbBanMaxPause ? AniDbBanMaxPause : lastLength;
                }

                // An expired pause is ignored; a corrupt far-future one is capped at the longest pause.
                if (state.Until.HasValue && state.Until.Value > now && state.Until.Value > _aniDbBanUntil)
                {
                    var until = state.Until.Value - now > AniDbBanMaxPause ? now + AniDbBanMaxPause : state.Until.Value;
                    var length = TimeSpan.FromMinutes(state.LengthMinutes);
                    _aniDbBanUntil = until;
                    _aniDbBanReason = string.IsNullOrWhiteSpace(state.Reason) ? "an earlier AniDB ban/limit" : state.Reason!;
                    _aniDbPauseLength = length > AniDbBanMaxPause ? AniDbBanMaxPause : length;
                    _aniDbPauseIsBan = state.IsBan;
                    _aniDbPauseLogged = false;
                    _logger.LogInformation(
                        "AniDB {Kind} pause restored from disk: no AniDB requests until {BanUntil:u} because {Reason}",
                        state.IsBan ? "ban" : "rate-limit",
                        _aniDbBanUntil,
                        _aniDbBanReason);
                }
            }
        }

        private bool IsAniDbRateLimited(HttpResponseMessage response)
        {
            return response.StatusCode == HttpStatusCode.Forbidden ||
                   response.StatusCode == HttpStatusCode.TooManyRequests ||
                   response.StatusCode == HttpStatusCode.ServiceUnavailable;
        }

        private bool ContainsAniDbBanMessage(string content)
        {
            if (string.IsNullOrWhiteSpace(content))
            {
                return false;
            }

            var lowered = content.ToLowerInvariant();

            // Valid AniDB responses include the <anime> root; don't treat those as ban/limit notices.
            if (lowered.Contains("<anime"))
            {
                return false;
            }

            // Avoid over-triggering on normal XML that happens to include "limit" tags
            var banPhrases = new[]
            {
                "banned",
                "temporary ban",
                "permanent ban",
                "ban " , // trailing space to avoid matching "bank"
                "ban-",
                "too many requests",
                "rate limit",
                "rate-limit",
                "try again later",
                "cooldown",
                "slow down"
            };

            return banPhrases.Any(p => lowered.Contains(p));
        }

        // A malformed or hostile Retry-After (e.g. "Retry-After: 999999999") must not park the
        // plugin for an unbounded time.
        private static readonly TimeSpan MaxRetryAfterDelay = TimeSpan.FromHours(1);

        internal static TimeSpan GetRetryAfterDelay(HttpResponseMessage response, TimeSpan fallback)
        {
            var retryAfter = response.Headers.RetryAfter;
            if (retryAfter != null)
            {
                if (retryAfter.Delta.HasValue && retryAfter.Delta.Value > TimeSpan.Zero)
                {
                    return ClampRetryAfter(retryAfter.Delta.Value);
                }

                if (retryAfter.Date.HasValue)
                {
                    var delta = retryAfter.Date.Value - DateTimeOffset.UtcNow;
                    if (delta > TimeSpan.Zero)
                    {
                        return ClampRetryAfter(delta);
                    }
                }
            }

            return fallback;
        }

        private static TimeSpan ClampRetryAfter(TimeSpan delay)
        {
            return delay > MaxRetryAfterDelay ? MaxRetryAfterDelay : delay;
        }

        // Shared by metadata lookups and the episode-image fallback so all Jikan traffic uses the
        // same spacing, pause state, and timeout regardless of which provider started it.
        internal static async Task EnforceJikanRateLimitAsync(CancellationToken cancellationToken = default)
        {
            int waitMs;
            lock (JikanRateLock)
            {
                var now = DateTimeOffset.UtcNow;
                var sinceLast = now - _lastJikanRequest;
                waitMs = Math.Max(0, JikanMinSpacingMs - (int)sinceLast.TotalMilliseconds);
                _lastJikanRequest = now.AddMilliseconds(waitMs);
            }

            if (waitMs > 0)
            {
                await Task.Delay(waitMs, cancellationToken);
            }
        }

        // Jikan (the MAL API) has outages where requests hang until HttpClient's 100 s default timeout,
        // and a single series refresh makes several Jikan calls - minutes of waiting per item. Give up on
        // a request after JikanRequestTimeout, and after a few failures in a row stop calling Jikan for
        // a while: everything it supplies has an AniList fallback.
        private static readonly TimeSpan JikanRequestTimeout = TimeSpan.FromSeconds(15);
        private const int JikanFailuresBeforePause = 3;
        private static readonly TimeSpan JikanPauseDuration = TimeSpan.FromMinutes(10);
        private static readonly object JikanHealthLock = new();
        private const int JikanMaxPauseMinutes = 120;
        private static int _jikanConsecutiveFailures;
        private static int _jikanPauseMinutes;
        private static bool _jikanRecovering;
        private static DateTimeOffset _jikanPausedUntil = DateTimeOffset.MinValue;

        public static bool IsJikanPaused
        {
            get
            {
                lock (JikanHealthLock)
                {
                    return DateTimeOffset.UtcNow < _jikanPausedUntil;
                }
            }
        }

        internal static void RecordJikanResult(bool success, string context, string reason, ILogger logger)        {
            lock (JikanHealthLock)
            {
                if (success)
                {
                    _jikanConsecutiveFailures = 0;
                    _jikanPauseMinutes = 0;
                    _jikanRecovering = false;
                    return;
                }

                // A request that started before the pause and fails during it adds no information.
                if (DateTimeOffset.UtcNow < _jikanPausedUntil)
                {
                    return;
                }

                _jikanConsecutiveFailures++;
                // First request(s) after a pause ended: Jikan was known to be down, so one failure
                // is enough to pause again, for twice as long (10, 20, 40, 80, then 120 minutes).
                if (!_jikanRecovering && _jikanConsecutiveFailures < JikanFailuresBeforePause)
                {
                    logger.LogWarning("Jikan (MAL) request for {Context} failed ({Reason}); {Count}/{Max} before pausing Jikan",                        context, reason, _jikanConsecutiveFailures, JikanFailuresBeforePause);
                    return;
                }

                var failures = _jikanConsecutiveFailures;
                _jikanPauseMinutes = _jikanPauseMinutes <= 0
                    ? (int)JikanPauseDuration.TotalMinutes
                    : Math.Min(_jikanPauseMinutes * 2, JikanMaxPauseMinutes);
                _jikanPausedUntil = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(_jikanPauseMinutes);
                _jikanConsecutiveFailures = 0;
                _jikanRecovering = true;
                logger.LogWarning("Jikan (MAL) failed {Max} times in a row (last: {Reason}); skipping Jikan for {Minutes} min, until {Until:HH:mm}, and using AniList data only",                    failures, reason, _jikanPauseMinutes, _jikanPausedUntil.ToLocalTime());
            }
        }

        private async Task<HttpResponseMessage?> SendJikanRequestAsync(string url, string context, CancellationToken cancellationToken = default)        {
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                if (IsJikanPaused)
                {
                    _logger.LogDebug("Skipping Jikan request for {Context}: Jikan is paused after repeated failures", context);
                    return null;
                }

                await EnforceJikanRateLimitAsync(cancellationToken);
                HttpResponseMessage response;
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(JikanRequestTimeout);
                    response = await _httpClient.GetAsync(url, timeout.Token);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is TaskCanceledException or HttpRequestException)
                {
                    RecordJikanResult(false, context, ex is TaskCanceledException ? $"no response from Jikan within {JikanRequestTimeout.TotalSeconds:F0} s" : ex.Message, _logger);                    return null;
                }

                if (response.IsSuccessStatusCode)
                {
                    RecordJikanResult(true, context, string.Empty, _logger);                    return response;
                }

                // 5xx (including 503) means Jikan or MAL behind it is down: waiting won't help.
                if ((int)response.StatusCode >= 500)
                {
                    RecordJikanResult(false, context, $"HTTP {(int)response.StatusCode}", _logger);                    response.Dispose();
                    return null;
                }

                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    var retryAfter = GetRetryAfterDelay(response, TimeSpan.FromSeconds(5 * attempt));
                    var backoff = AddJitter(retryAfter > TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : retryAfter);
                    _logger.LogWarning("Jikan rate limited for {Context}; backing off {DelayMs} ms before retry {Attempt}", context, backoff.TotalMilliseconds, attempt);
                    response.Dispose();
                    await Task.Delay(backoff, cancellationToken);                    continue;
                }

                return response;
            }

            RecordJikanResult(false, context, "still rate limited after retries", _logger);            return null;
        }

        private TimeSpan AddJitter(TimeSpan baseDelay)
        {
            var jitterMs = Random.Shared.Next(200, 600);
            return baseDelay + TimeSpan.FromMilliseconds(jitterMs);
        }

        private async Task EnforceAniListRateLimitAsync(CancellationToken cancellationToken = default)
        {
            int waitMs;
            int requestNumber;
            DateTimeOffset windowStart;
            lock (AniListRateLock)
            {
                var now = DateTimeOffset.UtcNow;
                if (now - _aniListWindowStart >= TimeSpan.FromMinutes(1))
                {
                    _aniListWindowStart = now;
                    _aniListWindowCount = 0;
                }

                _aniListWindowCount++;
                requestNumber = _aniListWindowCount;
                windowStart = _aniListWindowStart;
                var minSpacingMs = 60000 / AniListMaxPerMinute; // 2000 ms for 30/min
                var sinceLast = now - _lastAniListRequest;
                waitMs = Math.Max(0, minSpacingMs - (int)sinceLast.TotalMilliseconds);
                _lastAniListRequest = now.AddMilliseconds(waitMs);
            }

            if (waitMs > 0)
            {
                _logger.LogInformation("AniList rate limiting {Version}: waiting {WaitMs} ms before request #{CountInWindow} in current minute window starting {WindowStart}",
                    VersionTag, waitMs, requestNumber, windowStart.ToString("O"));
                await Task.Delay(waitMs, cancellationToken);
            }
        }

        private int? SelectPreferredRelation(IEnumerable<AniListRelationEdge>? edges, string relationType, bool tvOnly = false)
        {
            if (edges == null) return null;

            int Score(AniListRelationEdge edge)
            {
                var format = edge.Node?.Format?.ToUpperInvariant() ?? string.Empty;
                return format switch
                {
                    "TV" => 3,
                    "TV_SHORT" => 2,
                    "ONA" => 1,
                    "OVA" => 0,
                    _ => -1
                };
            }

            var best = edges
                .Where(e =>
                    string.Equals(e?.RelationType, relationType, StringComparison.OrdinalIgnoreCase) &&
                    e?.Node != null &&
                    (!tvOnly || IsTvFormat(e.Node.Format)))
                .OrderByDescending(Score)
                .FirstOrDefault();

            return best?.Node?.Id;
        }

        private int? SelectSpecialRelation(IEnumerable<AniListRelationEdge>? edges)
        {
            if (edges == null) return null;

            int Score(AniListRelationEdge edge)
            {
                var relation = edge.RelationType?.ToUpperInvariant() ?? string.Empty;
                var format = edge.Node?.Format?.ToUpperInvariant() ?? string.Empty;
                var type = edge.Node?.Type?.ToUpperInvariant() ?? string.Empty;

                if (type != "ANIME")
                {
                    return -1;
                }

                var isSpecialFormat = format is "OVA" or "SPECIAL" or "ONA";
                if (!isSpecialFormat && relation != "SIDE_STORY")
                {
                    return -1;
                }

                if (relation == "SEQUEL" && format == "OVA")
                {
                    return 4;
                }

                if (relation == "SIDE_STORY" && format == "SPECIAL")
                {
                    return 3;
                }

                if (relation == "SIDE_STORY" && format == "OVA")
                {
                    return 2;
                }

                if (relation == "SEQUEL" && format == "SPECIAL")
                {
                    return 1;
                }

                return 0;
            }

            var best = edges
                .Where(edge => edge?.Node != null)
                .Select(edge => new { Edge = edge, Score = Score(edge!) })
                .Where(x => x.Score >= 0)
                .OrderByDescending(x => x.Score)
                .FirstOrDefault();

            return best?.Edge?.Node?.Id;
        }

        private bool IsTvFormat(string? format)
        {
            var upper = format?.ToUpperInvariant() ?? string.Empty;
            return upper == "TV" || upper == "TV_SHORT";
        }

        private DateTime? ToDateTime(AniListDate? date)
        {
            if (date?.Year == null || date.Month == null || date.Day == null)
            {
                return null;
            }

            try
            {
                return new DateTime(date.Year.Value, date.Month.Value, date.Day.Value, 0, 0, 0, DateTimeKind.Utc);
            }
            catch
            {
                return null;
            }
        }

        private bool TryGetAniListCache<T>(ConcurrentDictionary<int, AniListCacheEntry<T>> cache, int key, string cacheName, out T value)
        {
            EnsurePersistentCacheLoaded();

            if (cache.TryGetValue(key, out var entry))
            {
                var age = DateTimeOffset.UtcNow - entry.CachedAt;
                if (age < AniListCacheDuration)
                {
                    _logger.LogInformation("AniList cache hit {Version} for {CacheName} {AniListId} (age: {Age:F1} minutes)", VersionTag, cacheName, key, age.TotalMinutes);
                    value = entry.Data;
                    return true;
                }

                cache.TryRemove(key, out _);
            }

            value = default!;
            return false;
        }

        private void StoreAniListCache<T>(
            ConcurrentDictionary<int, AniListCacheEntry<T>> cache,
            int key,
            T value,
            string cacheName,
            int maxEntries = AniListMaxCacheEntries)
        {
            cache[key] = new AniListCacheEntry<T>(DateTimeOffset.UtcNow, value);
            TrimCache(cache, maxEntries);
            _logger.LogDebug("AniList cache stored for {CacheName} {AniListId}", cacheName, key);
            PersistCachesToDiskSafe();
        }

        private static void TrimCache<T>(ConcurrentDictionary<int, AniListCacheEntry<T>> cache, int maxEntries)
        {
            var excess = cache.Count - maxEntries;
            if (excess <= 0)
            {
                return;
            }

            foreach (var key in cache
                .OrderBy(pair => pair.Value.CachedAt)
                .Take(excess)
                .Select(pair => pair.Key)
                .ToList())
            {
                cache.TryRemove(key, out _);
            }
        }

        private static void TrimAniDbCache()
        {
            var excess = _aniDbCache.Count - AniDbMaxCacheEntries;
            if (excess <= 0)
            {
                return;
            }

            foreach (var key in _aniDbCache
                .OrderBy(pair => pair.Value.CachedAt)
                .Take(excess)
                .Select(pair => pair.Key)
                .ToList())
            {
                _aniDbCache.TryRemove(key, out _);
            }
        }

        // Called by the scheduled refresh task and after cache restores.
        public static void TrimCaches()
        {
            TrimCache(_aniListMediaCache, AniListMaxCacheEntries);
            TrimCache(_aniListSeasonCache, AniListMaxCacheEntries);
            TrimCache(_aniListRootCache, AniListMaxCacheEntries);
            TrimCache(_aniListPeopleCache, AniListMaxPeopleCacheEntries);
            TrimAniDbCache();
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
                    LoadPersistentCacheFromDisk();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to load persistent cache from disk");
                }
                finally
                {
                    _persistentCacheLoaded = true;
                }
            }
        }

        private void LoadPersistentCacheFromDisk()
        {
            var path = GetPersistentCachePath();
            if (!File.Exists(path))
            {
                _logger.LogDebug("No persistent cache file found at {Path}", path);
                return;
            }

            try
            {
                var json = File.ReadAllText(path);
                var snapshot = JsonSerializer.Deserialize<PersistentCacheSnapshot>(json, CacheSerializerOptions);
                if (snapshot == null)
                {
                    return;
                }

                RestoreCache(_aniDbCache, snapshot.AniDb, AniDbMaxCacheEntries);
                RestoreCache(_aniListMediaCache, snapshot.AniListMedia, AniListMaxCacheEntries);
                RestoreCache(_aniListSeasonCache, snapshot.AniListSeason, AniListMaxCacheEntries);
                RestoreCache(_aniListRootCache, snapshot.AniListRoot, AniListMaxCacheEntries);
                RestoreCache(_aniListPeopleCache, snapshot.AniListPeople, AniListMaxPeopleCacheEntries);
                RestoreAniDbPauseState(snapshot.AniDbPause);
                RestoreAniDbRetryAfter(snapshot.AniDbRetryAfter);

                _logger.LogInformation("Persistent cache loaded from {Path}", path);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error loading persistent cache from {Path}", path);
            }
        }

        private static void RestoreAniDbRetryAfter(Dictionary<long, DateTimeOffset>? source)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var pair in source ?? new Dictionary<long, DateTimeOffset>())
            {
                // A corrupt far-future value is ignored.
                if (pair.Value > now && pair.Value - now <= AniDbFailedLookupPause)
                {
                    _aniDbRetryAfter[pair.Key] = pair.Value;
                }
            }
        }

        /// <summary>Drops the cached AniList entry of a series, so that its next refresh reads new tags, genres and status.</summary>
        public static void ForgetAniListMedia(int aniListId)
        {
            _aniListMediaCache.TryRemove(aniListId, out _);
        }

        private void PersistCachesToDiskSafe()
        {
            try
            {
                PersistCachesToDisk();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to persist caches to disk");
            }
        }

        private void PersistCachesToDisk()
        {
            var path = GetPersistentCachePath();

            // The snapshot is taken under the lock too: an older one must never overwrite a newer AniDB pause.
            lock (PersistentCacheLock)
            {
                var now = DateTimeOffset.UtcNow;

                var snapshot = new PersistentCacheSnapshot
                {
                    AniDb = _aniDbCache
                        .Where(kvp => now - kvp.Value.CachedAt < PersistentCacheMaxAge)
                        .ToDictionary(kvp => kvp.Key, kvp => kvp.Value),
                    AniListMedia = _aniListMediaCache
                        .Where(kvp => now - kvp.Value.CachedAt < PersistentCacheMaxAge)
                        .ToDictionary(kvp => kvp.Key, kvp => kvp.Value),
                    AniListSeason = _aniListSeasonCache
                        .Where(kvp => now - kvp.Value.CachedAt < PersistentCacheMaxAge)
                        .ToDictionary(kvp => kvp.Key, kvp => kvp.Value),
                    AniListRoot = _aniListRootCache
                        .Where(kvp => now - kvp.Value.CachedAt < PersistentCacheMaxAge)
                        .ToDictionary(kvp => kvp.Key, kvp => kvp.Value),
                    AniListPeople = _aniListPeopleCache
                        .Where(kvp => now - kvp.Value.CachedAt < PersistentCacheMaxAge)
                        .ToDictionary(kvp => kvp.Key, kvp => kvp.Value),
                    AniDbPause = CaptureAniDbPauseState(),
                    AniDbRetryAfter = _aniDbRetryAfter
                        .Where(kvp => kvp.Value > now)
                        .ToDictionary(kvp => kvp.Key, kvp => kvp.Value)
                };

                var directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                // Write then rename, so a crash mid-write can't leave a truncated cache (and lose the AniDB pause).
                var json = JsonSerializer.Serialize(snapshot, CacheSerializerOptions);
                var tempPath = path + ".tmp";
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, path, overwrite: true);
                _logger.LogDebug("Persistent cache saved to {Path}", path);
            }
        }

        private void RestoreCache<TKey>(
            ConcurrentDictionary<TKey, AniDbCacheEntry> target,
            Dictionary<TKey, AniDbCacheEntry>? source,
            int maxEntries)
            where TKey : notnull
        {
            if (source == null)
            {
                return;
            }

            var now = DateTimeOffset.UtcNow;
            foreach (var kvp in source)
            {
                if (now - kvp.Value.CachedAt < PersistentCacheMaxAge)
                {
                    target[kvp.Key] = kvp.Value;
                }
            }

            var excess = target.Count - maxEntries;
            if (excess > 0)
            {
                foreach (var key in target
                    .OrderBy(pair => pair.Value.CachedAt)
                    .Take(excess)
                    .Select(pair => pair.Key)
                    .ToList())
                {
                    target.TryRemove(key, out _);
                }
            }
        }

        private void RestoreCache<TKey, TValue>(
            ConcurrentDictionary<TKey, AniListCacheEntry<TValue>> target,
            Dictionary<TKey, AniListCacheEntry<TValue>>? source,
            int maxEntries)
            where TKey : notnull
        {
            if (source == null)
            {
                return;
            }

            var now = DateTimeOffset.UtcNow;
            foreach (var kvp in source)
            {
                if (now - kvp.Value.CachedAt < PersistentCacheMaxAge)
                {
                    target[kvp.Key] = kvp.Value;
                }
            }

            var excess = target.Count - maxEntries;
            if (excess > 0)
            {
                foreach (var key in target
                    .OrderBy(pair => pair.Value.CachedAt)
                    .Take(excess)
                    .Select(pair => pair.Key)
                    .ToList())
                {
                    target.TryRemove(key, out _);
                }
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

                var folder = ResolveCacheFolder();
                _persistentCachePath = Path.Combine(folder, "provider-cache.json");
                return _persistentCachePath;
            }
        }

        private string ResolveCacheFolder()
        {
            try
            {
                var plugin = Plugin.Instance;
                var dataFolderProperty = plugin?.GetType().GetProperty("DataFolderPath");
                var folderPath = dataFolderProperty?.GetValue(plugin) as string;
                if (!string.IsNullOrWhiteSpace(folderPath))
                {
                    Directory.CreateDirectory(folderPath);
                    return folderPath!;
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to resolve plugin data folder, falling back to base directory");
            }

            var fallback = Path.Combine(AppContext.BaseDirectory, "AnimeMultiSourceCache");
            Directory.CreateDirectory(fallback);
            return fallback;
        }

        private sealed class PersistentCacheSnapshot
        {
            public Dictionary<long, AniDbCacheEntry> AniDb { get; set; } = new();
            public Dictionary<int, AniListCacheEntry<AniListMedia>> AniListMedia { get; set; } = new();
            public Dictionary<int, AniListCacheEntry<AniListSeasonDetail>> AniListSeason { get; set; } = new();
            public Dictionary<int, AniListCacheEntry<int>> AniListRoot { get; set; } = new();
            public Dictionary<int, AniListCacheEntry<List<PersonInfo>>> AniListPeople { get; set; } = new();
            // Absent in files written by older versions; null when there is no pause to remember.
            public AniDbPauseState? AniDbPause { get; set; }
            public Dictionary<long, DateTimeOffset>? AniDbRetryAfter { get; set; }
        }

        private sealed class AniDbPauseState
        {
            public DateTimeOffset? Until { get; set; }
            public string? Reason { get; set; }
            public bool IsBan { get; set; }
            public double LengthMinutes { get; set; }
            public DateTimeOffset? LastBanUntil { get; set; }
            public double LastBanLengthMinutes { get; set; }
        }

        private sealed record AniDbCacheEntry(DateTimeOffset CachedAt, List<string> Tags, string? MainTitle = null);
        private sealed record AniDbRateLimitContext(int EffectiveRateLimitMs, int RequestNumber, bool IsSlowMode, DateTime Date);
        private sealed record AniListCacheEntry<T>(DateTimeOffset CachedAt, T Data);
        public sealed class AniListSeasonDetail
        {
            public int AniListId { get; set; }
            public int? MalId { get; set; }
            public string? TitleRomaji { get; set; }
            public string? TitleEnglish { get; set; }
            public string? TitleNative { get; set; }
            public string? Description { get; set; }
            public List<string> Genres { get; set; } = new();
            public int? AverageScore { get; set; }
            public DateTime? StartDate { get; set; }
            public DateTime? EndDate { get; set; }
            public string? Status { get; set; }
            public int? Episodes { get; set; }
            public int? Duration { get; set; }
            public int? SequelAniListId { get; set; }
            public string? Format { get; set; }
            public string? Type { get; set; }
            public List<AniListRelationEdge> Relations { get; set; } = new();
        }
    }
}
