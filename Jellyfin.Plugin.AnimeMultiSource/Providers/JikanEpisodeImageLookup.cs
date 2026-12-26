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
    /// episode's endpoint has no images). It lists a whole anime, so one answer is cached and serves every episode, and both
    /// image providers share it.
    /// </summary>
    internal static class JikanEpisodeImageLookup
    {
        private const int MaxPages = 5;
        private const int MaxCacheEntries = 1000;
        private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(24);
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
        private static readonly Regex EpisodeText = new(@"^\s*Episode\s+(\d+)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly ConcurrentDictionary<long, (DateTimeOffset At, IReadOnlyDictionary<int, string> Images)> Cache = new();
        private static readonly SemaphoreSlim Gate = new(1, 1);

        /// <summary>The still of one episode, or null when Jikan has none, is paused or fails.</summary>
        public static async Task<string?> GetImageUrlAsync(HttpClient httpClient, ILogger logger, long malId, int episodeNumber, CancellationToken cancellationToken)
        {
            if (TryGetCached(malId, out var images))
            {
                return images.GetValueOrDefault(episodeNumber);
            }

            await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // Another episode of the same anime may have fetched the list while this one waited.
                if (!TryGetCached(malId, out images))
                {
                    var fetched = await FetchAsync(httpClient, logger, malId, cancellationToken).ConfigureAwait(false);
                    if (fetched == null)
                    {
                        return null;
                    }

                    if (Cache.Count >= MaxCacheEntries)
                    {
                        Cache.Clear();
                    }

                    Cache[malId] = (DateTimeOffset.UtcNow, fetched);
                    images = fetched;
                }

                return images.GetValueOrDefault(episodeNumber);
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

        private static bool TryGetCached(long malId, out IReadOnlyDictionary<int, string> images)
        {
            if (Cache.TryGetValue(malId, out var cached) && DateTimeOffset.UtcNow - cached.At < CacheDuration)
            {
                images = cached.Images;
                return true;
            }

            images = new Dictionary<int, string>();
            return false;
        }

        // Null when the list could not be read completely: nothing is cached then.
        private static async Task<IReadOnlyDictionary<int, string>?> FetchAsync(HttpClient httpClient, ILogger logger, long malId, CancellationToken cancellationToken)
        {
            var images = new Dictionary<int, string>();
            var context = $"episode images of MAL {malId}";

            for (var page = 1; page <= MaxPages; page++)
            {
                if (ApiService.IsJikanPaused)
                {
                    logger.LogDebug("Skipping Jikan {Context}: Jikan is paused after repeated failures", context);
                    return null;
                }

                await ApiService.EnforceJikanRateLimitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(RequestTimeout);
                    using var response = await httpClient.GetAsync($"https://api.jikan.moe/v4/anime/{malId}/videos/episodes?page={page}", timeout.Token).ConfigureAwait(false);
                    var status = (int)response.StatusCode;
                    if (status >= 500 || status == 429)
                    {
                        ApiService.RecordJikanResult(false, context, $"HTTP {status}", logger);
                        return null;
                    }

                    if (status != 404 && !response.IsSuccessStatusCode)
                    {
                        logger.LogDebug("Jikan returned {StatusCode} for {Context}", status, context);
                        return null;
                    }

                    var json = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                    ApiService.RecordJikanResult(true, context, string.Empty, logger);
                    if (status == 404 || !ReadPage(json, images))
                    {
                        break;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    ApiService.RecordJikanResult(false, context, $"no response within {RequestTimeout.TotalSeconds:F0} s", logger);
                    return null;
                }
                catch (HttpRequestException ex)
                {
                    ApiService.RecordJikanResult(false, context, ex.Message, logger);
                    return null;
                }
                catch (JsonException ex)
                {
                    logger.LogWarning(ex, "Jikan's answer for {Context} could not be read", context);
                    return null;
                }
            }

            logger.LogDebug("Jikan has {Count} stills for MAL {MalId}", images.Count, malId);
            return images;
        }
    }
}
