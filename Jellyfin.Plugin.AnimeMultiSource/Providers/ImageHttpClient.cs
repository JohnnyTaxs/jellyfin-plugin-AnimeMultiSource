using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.AnimeMultiSource.Providers
{
    // Jellyfin proxies remote-search artwork through IRemoteMetadataProvider.GetImageResponse.
    // Without a working implementation the Identify dialog's AniList covers fail to load.
    internal static class ImageHttpClient
    {
        private const int MaxRedirects = 5;

        private static readonly HttpClient Instance = Create();

        public static Task<HttpResponseMessage> GetAsync(string url, CancellationToken cancellationToken)
        {
            return GetAsync(Instance, url, null, cancellationToken);
        }

        /// <summary>The first bytes of an image, enough to read its size; the body is not buffered.</summary>
        public static Task<HttpResponseMessage> GetStartAsync(string url, long lastByte, CancellationToken cancellationToken)
        {
            return GetAsync(Instance, url, new RangeHeaderValue(0, lastByte), cancellationToken);
        }

        // A timeout of ours must not leave as a cancellation: Jellyfin would abort the item's whole refresh.
        internal static async Task<HttpResponseMessage> GetAsync(HttpClient client, string url, RangeHeaderValue? range, CancellationToken cancellationToken)
        {
            try
            {
                return await FollowAsync(client, url, range, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new HttpResponseMessage(HttpStatusCode.GatewayTimeout);
            }
        }

        // Redirects are followed here, not by the handler: each address has to pass the same check as the first.
        private static async Task<HttpResponseMessage> FollowAsync(HttpClient client, string url, RangeHeaderValue? range, CancellationToken cancellationToken)
        {
            for (var redirects = 0; redirects <= MaxRedirects && ImageUrlValidator.IsAllowed(url); redirects++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Range = range;
                var response = await client.SendAsync(
                    request,
                    range == null ? HttpCompletionOption.ResponseContentRead : HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken).ConfigureAwait(false);
                if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location is not { } location)
                {
                    return response;
                }

                response.Dispose();
                url = new Uri(new Uri(url), location).AbsoluteUri;
            }

            return BadRequest();
        }

        public static HttpResponseMessage BadRequest()
        {
            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        }

        private static HttpClient Create()
        {
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };

            var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(30)
            };
            client.DefaultRequestHeaders.Add("User-Agent", "Jellyfin-AnimeMultiSource-Plugin/1.0");
            return client;
        }
    }
}
