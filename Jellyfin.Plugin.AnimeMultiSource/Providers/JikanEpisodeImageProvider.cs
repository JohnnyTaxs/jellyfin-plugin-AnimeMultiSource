using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AnimeMultiSource.Providers
{
    public class JikanEpisodeImageProvider : IRemoteImageProvider, IHasOrder
    {
        // Run before Jellyfin's core providers (default order 50) for anime libraries.
        public int Order => 15;

        private readonly ILogger<JikanEpisodeImageProvider> _logger;
        private readonly HttpClient _httpClient;

        public JikanEpisodeImageProvider(ILogger<JikanEpisodeImageProvider> logger)
        {
            _logger = logger;
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };
            _httpClient = new HttpClient(handler);
            _httpClient.DefaultRequestHeaders.Add("User-Agent", "Jellyfin-AnimeMultiSource-Plugin/1.0");
        }

        public string Name => $"{Constants.PluginName} Jikan Episode Images";

        public bool Supports(BaseItem item)
        {
            return item is Episode;
        }

        public IEnumerable<ImageType> GetSupportedImages(BaseItem item)
        {
            yield return ImageType.Primary;
        }

        public async Task<IEnumerable<RemoteImageInfo>> GetImages(BaseItem item, CancellationToken cancellationToken)
        {
            if (ItemExclusion.IsExcluded(item, Plugin.GetConfigurationSafe(_logger)))
            {
                return Array.Empty<RemoteImageInfo>();
            }

            if (item is not Episode episode || !episode.IndexNumber.HasValue)
            {
                return Array.Empty<RemoteImageInfo>();
            }

            if (ApiService.IsJikanPaused)
            {
                _logger.LogDebug("Skipping Jikan episode image lookup for {Name}: Jikan is paused after repeated failures", episode.Name);
                return Array.Empty<RemoteImageInfo>();
            }

            var malId = GetMalId(episode);
            if (!malId.HasValue || malId.Value <= 0)
            {
                _logger.LogDebug("Episode {Name} has no MAL series ID; skipping Jikan image lookup", episode.Name);
                return Array.Empty<RemoteImageInfo>();
            }

            var imageUrl = await JikanEpisodeImageLookup.GetImageUrlAsync(_httpClient, _logger, malId.Value, episode.IndexNumber.Value, cancellationToken);
            if (imageUrl == null)
            {
                _logger.LogDebug("Jikan has no usable image for MAL {MalId} episode {EpisodeNumber}", malId, episode.IndexNumber);
                return Array.Empty<RemoteImageInfo>();
            }

            _logger.LogInformation("Returning Jikan episode image for {Name}: {Url}", episode.Name, imageUrl);
            return new[]
            {
                new RemoteImageInfo
                {
                    ProviderName = Name,
                    Url = imageUrl,
                    Type = ImageType.Primary
                }
            };
        }

        public Task<HttpResponseMessage> GetImageResponse(string url, CancellationToken cancellationToken)
        {
            if (!ImageUrlValidator.IsAllowed(url))
            {
                return Task.FromResult(ImageHttpClient.BadRequest());
            }

            return _httpClient.GetAsync(url, cancellationToken);
        }

        private static int? GetMalId(Episode episode)
        {
            var seasonMalId = episode.Season?.GetProviderId(Constants.MalProviderId);
            if (int.TryParse(seasonMalId, out var parsedSeasonMalId))
            {
                return parsedSeasonMalId;
            }

            if (episode.ParentIndexNumber is 0 or > 1)
            {
                return null;
            }

            var malId = episode.Series?.GetProviderId(Constants.MalProviderId)
                ?? episode.GetProviderId(Constants.MalProviderId);
            return int.TryParse(malId, out var parsedMalId) ? parsedMalId : null;
        }
    }
}