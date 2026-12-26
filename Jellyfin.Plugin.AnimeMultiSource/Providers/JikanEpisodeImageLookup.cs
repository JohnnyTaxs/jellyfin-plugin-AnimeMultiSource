using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AnimeMultiSource.Providers
{
    /// <summary>
    /// Episode stills from Jikan's <c>/anime/{id}/videos/episodes</c>, the only Jikan endpoint that carries them (a single
    /// episode's endpoint has no images). It lists a whole anime in pages, so what was read is cached and serves
    /// every episode, and both image providers share it.
    /// </summary>
    internal static class JikanEpisodeImageLookup
    {
        // Only a guard against a list that never ends; pages are read on demand.
        private const int MaxPages = 200;

        // A very long show is read over several lookups, so that one refresh does not wait for minutes.
        private const int MaxPagesPerLookup = 20;
        private const int MaxAttempts = 3;
        private const int MaxCacheEntries = 1000;
        private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(24);
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan MaxRetryWait = TimeSpan.FromSeconds(30);
        private static readonly Regex EpisodeText = new(@"^\s*Episode\s+(\d+)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly ConcurrentDictionary<long, StillList> Cache = new();
        private static readonly object RetryLock = new();
        private static DateTimeOffset _notBefore = DateTimeOffset.MinValue;

        /// <summary>The still of one episode, or null when Jikan has none, is paused or fails.</summary>
        public static async Task<string?> GetImageUrlAsync(HttpClient httpClient, ILogger logger, long malId, int episodeNumber, CancellationToken cancellationToken)
        {
            if (TryGetCached(malId, episodeNumber, out var url))
            {
                return url;
            }

            var list = GetList(malId);
            await list.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // Pages are read until the episode turns up, and kept: the next episode starts from there, also after a failure.
                for (var pages = 0; !list.TryGetAnswer(episodeNumber, out url); pages++)
                {
                    if (pages >= MaxPagesPerLookup
                        || !await FetchNextPageAsync(httpClient, logger, malId, list, cancellationToken).ConfigureAwait(false))
                    {
                        return null;
                    }
                }

                return url;
            }
            finally
            {
                list.Gate.Release();
            }
        }

        /// <summary>Pure: adds one page's stills to <paramref name="images"/>; returns whether another page follows.</summary>
        internal static bool ReadPage(string json, IDictionary<int, string> images)
        {
            var page = JsonSerializer.Deserialize<JikanVideoEpisodesResponse>(json);
            foreach (var video in page?.Data ?? new List<JikanVideoEpisode>())
            {
                var url = video.Images?.WebP?.ImageUrl;
                if (!ImageUrlValidator.IsAllowed(url))
                {
                    url = video.Images?.Jpg?.ImageUrl;
                }

                // Only the "Episode 5" label is trusted: mal_id is documented as "MyAnimeList ID or Episode Number".
                var label = EpisodeText.Match(video.Episode ?? string.Empty);
                if (label.Success
                    && int.TryParse(label.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                    && ImageUrlValidator.IsAllowed(url))
                {
                    images.TryAdd(number, url!);
                }
            }

            return page?.Pagination?.HasNextPage == true;
        }

        private static bool TryGetCached(long malId, int episodeNumber, out string? url)
        {
            url = null;
            return Cache.TryGetValue(malId, out var list) && !list.IsExpired && list.TryGetAnswer(episodeNumber, out url);
        }

        private static StillList GetList(long malId)
        {
            if (Cache.Count >= MaxCacheEntries)
            {
                // An anime whose pages are being read keeps its entry, and with it its gate.
                foreach (var idle in Cache.Where(pair => pair.Value.Gate.CurrentCount > 0).Select(pair => pair.Key).ToList())
                {
                    Cache.TryRemove(idle, out _);
                }
            }

            return Cache.AddOrUpdate(malId, _ => new StillList(), (_, list) => list.IsExpired ? new StillList() : list);
        }

        // Takes a slot of Jikan's rate limit. False when Jikan is paused, or asked for a longer wait than a refresh should take.
        // Everything is checked again after each wait: another anime's request may have been refused meanwhile.
        private static async Task<bool> WaitForTurnAsync(ILogger logger, string context, CancellationToken cancellationToken)
        {
            var hasSlot = false;
            while (true)
            {
                if (ApiService.IsJikanPaused)
                {
                    logger.LogDebug("Skipping Jikan {Context}: Jikan is paused after repeated failures", context);
                    return false;
                }

                var wait = GetRemainingWait();
                if (wait > MaxRetryWait)
                {
                    logger.LogDebug("Skipping Jikan {Context}: rate limited for another {Seconds:F0} s", context, wait.TotalSeconds);
                    return false;
                }

                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
                }
                else if (hasSlot)
                {
                    return true;
                }

                await ApiService.EnforceJikanRateLimitAsync(cancellationToken).ConfigureAwait(false);
                hasSlot = true;
            }
        }

        private static TimeSpan GetRemainingWait()
        {
            lock (RetryLock)
            {
                return _notBefore - DateTimeOffset.UtcNow;
            }
        }

        // Jikan's Retry-After holds for every anime; a shorter one never cuts a longer one short.
        private static void PostponeRequests(DateTimeOffset until)
        {
            lock (RetryLock)
            {
                if (until > _notBefore)
                {
                    _notBefore = until;
                }
            }
        }

        // False when the page could not be read. The caller holds the list's gate.
        private static async Task<bool> FetchNextPageAsync(HttpClient httpClient, ILogger logger, long malId, StillList list, CancellationToken cancellationToken)
        {
            var page = list.NextPage;
            var context = $"episode images of MAL {malId}, page {page}";

            for (var attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                if (!await WaitForTurnAsync(logger, context, cancellationToken).ConfigureAwait(false))
                {
                    return false;
                }

                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(RequestTimeout);
                    using var response = await httpClient.GetAsync($"https://api.jikan.moe/v4/anime/{malId}/videos/episodes?page={page}", timeout.Token).ConfigureAwait(false);
                    var status = (int)response.StatusCode;
                    if (status != 429)
                    {
                        if (status >= 500)
                        {
                            ApiService.RecordJikanResult(false, context, $"HTTP {status}", logger);
                            return false;
                        }

                        if (status != 404 && !response.IsSuccessStatusCode)
                        {
                            logger.LogDebug("Jikan returned {StatusCode} for {Context}", status, context);
                            return false;
                        }

                        var json = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                        ApiService.RecordJikanResult(true, context, string.Empty, logger);
                        var more = status != 404 && ReadPage(json, list.Images);
                        list.NextPage = more && page < MaxPages ? page + 1 : 0;
                        logger.LogDebug("Read Jikan {Context}: {Count} stills so far", context, list.Images.Count);
                        return true;
                    }

                    var retryAfter = ApiService.GetRetryAfterDelay(response, TimeSpan.FromSeconds(5 * attempt));
                    PostponeRequests(DateTimeOffset.UtcNow + retryAfter);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    ApiService.RecordJikanResult(false, context, $"no response within {RequestTimeout.TotalSeconds:F0} s", logger);
                    return false;
                }
                catch (HttpRequestException ex)
                {
                    ApiService.RecordJikanResult(false, context, ex.Message, logger);
                    return false;
                }
                catch (JsonException ex)
                {
                    logger.LogWarning(ex, "Jikan's answer for {Context} could not be read", context);
                    return false;
                }
            }

            ApiService.RecordJikanResult(false, context, "still rate limited after retries", logger);
            return false;
        }

        private sealed class StillList
        {
            private readonly DateTimeOffset _createdAt = DateTimeOffset.UtcNow;
            private volatile int _nextPage = 1;

            /// <summary>Held while pages of this anime are read; other anime are not kept waiting.</summary>
            public SemaphoreSlim Gate { get; } = new(1, 1);

            public ConcurrentDictionary<int, string> Images { get; } = new();

            /// <summary>The first page not read yet; 0 once the list is complete. Set after the page's stills are in.</summary>
            public int NextPage
            {
                get => _nextPage;
                set => _nextPage = value;
            }

            public bool IsExpired => DateTimeOffset.UtcNow - _createdAt >= CacheDuration;

            /// <summary>True when the answer is known: the still, or null because the whole list was read and has none.</summary>
            public bool TryGetAnswer(int episodeNumber, out string? url)
            {
                // Completeness is read first: a list completed after that check may hold the still this lookup would miss.
                var complete = NextPage == 0;
                return Images.TryGetValue(episodeNumber, out url) || complete;
            }
        }
    }
}
