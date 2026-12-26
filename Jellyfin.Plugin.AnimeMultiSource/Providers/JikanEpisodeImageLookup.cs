using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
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
        private const int MaxAttempts = 3;
        private const int MaxCacheEntries = 1000;
        private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(24);
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan MaxRetryWait = TimeSpan.FromSeconds(30);
        private static readonly Regex EpisodeText = new(@"^\s*Episode\s+(\d+)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly ConcurrentDictionary<long, StillList> Cache = new();
        private static readonly SemaphoreSlim Gate = new(1, 1);

        /// <summary>The still of one episode, or null when Jikan has none, is paused or fails.</summary>
        public static async Task<string?> GetImageUrlAsync(HttpClient httpClient, ILogger logger, long malId, int episodeNumber, CancellationToken cancellationToken)
        {
            if (TryGetCached(malId, episodeNumber, out var url))
            {
                return url;
            }

            await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // Pages are read until the episode turns up, and kept: the next episode starts from there, also after a failure.
                while (!TryGetCached(malId, episodeNumber, out url))
                {
                    if (!Cache.TryGetValue(malId, out var list) || list.IsExpired)
                    {
                        if (Cache.Count >= MaxCacheEntries)
                        {
                            Cache.Clear();
                        }

                        Cache[malId] = list = new StillList();
                    }

                    if (!await FetchNextPageAsync(httpClient, logger, malId, list, cancellationToken).ConfigureAwait(false))
                    {
                        return null;
                    }
                }

                return url;
            }
            finally
            {
                Gate.Release();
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

        // True when the answer is known: the still, or null because the whole list was read and has none.
        private static bool TryGetCached(long malId, int episodeNumber, out string? url)
        {
            url = null;
            return Cache.TryGetValue(malId, out var list)
                && !list.IsExpired
                && (list.Images.TryGetValue(episodeNumber, out url) || list.NextPage == null);
        }

        // False when the page could not be read. The caller holds the gate.
        private static async Task<bool> FetchNextPageAsync(HttpClient httpClient, ILogger logger, long malId, StillList list, CancellationToken cancellationToken)
        {
            var page = list.NextPage ?? 1;
            var context = $"episode images of MAL {malId}, page {page}";

            for (var attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                if (ApiService.IsJikanPaused)
                {
                    logger.LogDebug("Skipping Jikan {Context}: Jikan is paused after repeated failures", context);
                    return false;
                }

                await ApiService.EnforceJikanRateLimitAsync(cancellationToken).ConfigureAwait(false);
                TimeSpan wait;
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
                        list.NextPage = more && page < MaxPages ? page + 1 : null;
                        logger.LogDebug("Read Jikan {Context}: {Count} stills so far", context, list.Images.Count);
                        return true;
                    }

                    wait = ApiService.GetRetryAfterDelay(response, TimeSpan.FromSeconds(5 * attempt));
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

                if (attempt < MaxAttempts)
                {
                    await Task.Delay(wait > MaxRetryWait ? MaxRetryWait : wait, cancellationToken).ConfigureAwait(false);
                }
            }

            ApiService.RecordJikanResult(false, context, "still rate limited after retries", logger);
            return false;
        }

        private sealed class StillList
        {
            private readonly DateTimeOffset _createdAt = DateTimeOffset.UtcNow;

            public ConcurrentDictionary<int, string> Images { get; } = new();

            /// <summary>The first page not read yet; null once the list is complete.</summary>
            public int? NextPage { get; set; } = 1;

            public bool IsExpired => DateTimeOffset.UtcNow - _createdAt >= CacheDuration;
        }
    }
}
