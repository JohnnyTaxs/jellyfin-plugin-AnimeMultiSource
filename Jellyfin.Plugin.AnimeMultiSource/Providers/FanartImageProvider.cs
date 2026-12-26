using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AnimeMultiSource.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AnimeMultiSource.Providers
{
    public class FanartImageProvider : IRemoteImageProvider, IHasOrder
    {
        // Run before Jellyfin's core providers (its TMDb ones have order 1) in libraries without a saved order.
        public int Order => -20;

        private readonly ILogger<FanartImageProvider> _logger;
        private FanartClient _fanartClient;
        private readonly TvdbApiClient _tvdbClient;
        private readonly ApiService _apiService;
        private PluginConfiguration _config;
        private readonly HttpClient _httpClient;
        private HashSet<string> _fanartLanguageOverride;
        private bool _hasLanguageOverride;
        private string _fanartApiKey = string.Empty;
        private readonly ConcurrentDictionary<string, (int Width, int Height)> _fanartSizeCache = new(StringComparer.OrdinalIgnoreCase);

        public FanartImageProvider(ILogger<FanartImageProvider> logger)
        {
            _logger = logger;
            _config = Plugin.GetConfigurationSafe(_logger);

            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };

            var httpClient = new HttpClient(handler);
            httpClient.DefaultRequestHeaders.Add("User-Agent", "Jellyfin-AnimeMultiSource-Plugin/1.0");

            _httpClient = httpClient;
            _fanartApiKey = _config.PersonalApiKey ?? string.Empty;
            _fanartClient = new FanartClient(httpClient, logger, _fanartApiKey);
            _tvdbClient = new TvdbApiClient(httpClient, logger, Constants.TvdbProjectApiKey);
            _apiService = new ApiService(httpClient, logger);
            _fanartLanguageOverride = ParseFanartLanguages(_config.FanartLanguages);
            _hasLanguageOverride = !string.IsNullOrWhiteSpace(_config.FanartLanguages)
                && !_config.FanartLanguages.Equals("all", StringComparison.OrdinalIgnoreCase)
                && _fanartLanguageOverride.Count > 0;
        }

        private static readonly TimeSpan SourceTimeout = TimeSpan.FromSeconds(15);

        public string Name => $"{Constants.PluginName} Fanart.tv";

        public bool Supports(BaseItem item)
        {
            return item is Series || item is Season;
        }

        public IEnumerable<ImageType> GetSupportedImages(BaseItem item)
        {
            yield return ImageType.Primary;
            yield return ImageType.Backdrop;
            yield return ImageType.Banner;
            yield return ImageType.Logo;
            yield return ImageType.Art;
            yield return ImageType.Thumb;
        }

        public async Task<IEnumerable<RemoteImageInfo>> GetImages(BaseItem item, CancellationToken cancellationToken)
        {

            // Jellyfin keeps provider instances for the server lifetime; refresh settings here so
            // saved config changes take effect without a restart.
            _config = Plugin.GetConfigurationSafe(_logger);
            var currentApiKey = _config.PersonalApiKey ?? string.Empty;
            if (!string.Equals(currentApiKey, _fanartApiKey, StringComparison.Ordinal))
            {
                _fanartApiKey = currentApiKey;
                _fanartClient = new FanartClient(_httpClient, _logger, _fanartApiKey);
            }

            _fanartLanguageOverride = ParseFanartLanguages(_config.FanartLanguages);
            _hasLanguageOverride = !string.IsNullOrWhiteSpace(_config.FanartLanguages)
                && !_config.FanartLanguages.Equals("all", StringComparison.OrdinalIgnoreCase)
                && _fanartLanguageOverride.Count > 0;

            if (ItemExclusion.IsExcluded(item, _config))
            {
                return Array.Empty<RemoteImageInfo>();
            }

            var version = typeof(FanartImageProvider).Assembly.GetName().Version?.ToString() ?? "unknown";
            _logger.LogInformation("{Provider} v{Version} GetImages for {Name} ({ItemType})", Name, version, item.Name, item.GetType().Name);

            var tvdbId = GetTvdbId(item);
            if (string.IsNullOrWhiteSpace(tvdbId))
            {
                _logger.LogInformation("Missing TVDB id for {Name}; trying AniList artwork", item.Name);
                var aniListImage = await GetAniListImageAsync(item, cancellationToken);
                return aniListImage == null ? Array.Empty<RemoteImageInfo>() : ImageUrlValidator.Filter(new[] { aniListImage });
            }

            var seasonNumber = item is Season season ? season.IndexNumber : null;
            if (item is Season && !seasonNumber.HasValue)
            {
                seasonNumber = TryParseSeasonNumber(item.Name);
                if (!seasonNumber.HasValue)
                {
                    _logger.LogInformation("Season image lookup skipped: no season number for {Name} (TVDB {TvdbId})", item.Name, tvdbId);
                }
            }

            TvdbSeriesExtended? tvdbSeries = null;
            int? tvdbSeriesId = null;
            if (int.TryParse(tvdbId, out var parsedSeriesId))
            {
                tvdbSeriesId = parsedSeriesId;
                tvdbSeries = await TrySourceAsync("TVDB", item.Name, token => _tvdbClient.GetSeriesExtendedAsync(parsedSeriesId, token), cancellationToken);
            }
            FanartTvResponse? fanart = null;
            if (!string.IsNullOrWhiteSpace(_config.PersonalApiKey))
            {
                fanart = await TrySourceAsync("Fanart.tv", item.Name, token => _fanartClient.GetAsync(tvdbId, token), cancellationToken);
            }

            var images = new List<RemoteImageInfo>();

            // Series-level images
            if (item is Series)
            {
                var seriesImages = new List<RemoteImageInfo>();

                if (fanart != null)
                {
                    seriesImages.AddRange(await ToImageInfosAsync(fanart.TvPosters, ImageType.Primary, cancellationToken));
                    seriesImages.AddRange(await ToImageInfosAsync(fanart.TvBanners, ImageType.Banner, cancellationToken));
                    seriesImages.AddRange(await ToImageInfosAsync(fanart.HdTvLogos.Any() ? fanart.HdTvLogos : fanart.ClearLogos, ImageType.Logo, cancellationToken));
                    seriesImages.AddRange(await ToImageInfosAsync(fanart.ClearArt, ImageType.Art, cancellationToken));
                    seriesImages.AddRange(await ToImageInfosAsync(fanart.TvThumbs, ImageType.Thumb, cancellationToken));
                }

                if (tvdbSeriesId.HasValue)
                {
                    var tvdbSeriesImages = GetTvdbSeriesImages(tvdbSeriesId.Value, tvdbSeries);
                    if (tvdbSeriesImages.Count > 0)
                    {
                        _logger.LogInformation("Collected {Count} TVDB series images for {Name}", tvdbSeriesImages.Count, item.Name);
                        seriesImages.AddRange(tvdbSeriesImages);
                    }
                }

                if (seriesImages.Count > 0)
                {
                    images.AddRange(seriesImages
                        .GroupBy(img => img.Url, StringComparer.OrdinalIgnoreCase)
                        .Select(g => g.First()));
                }

                // Series backdrops with fallback to TVDB if needed
                var target = _config.FanartMaxBackdrops <= 0 ? int.MaxValue : _config.FanartMaxBackdrops;
                var effectiveTarget = target == int.MaxValue ? 0 : target;
                var targetLog = string.Format("Backdrop target for {0}: {1}", item.Name, effectiveTarget);
                _logger.LogInformation("{Message}", (object)targetLog);

                var fanartBackdrops = fanart != null
                    ? FilterBackdrops(await ToImageInfosAsync(fanart.ShowBackgrounds, ImageType.Backdrop, cancellationToken))
                    : new List<RemoteImageInfo>();

                var tvdbBackdrops = GetTvdbBackdrops(tvdbSeriesId, tvdbSeries)
                    .OrderByDescending(b => b.CommunityRating ?? 0)
                    .ToList();

                var combined = fanartBackdrops
                    .Concat(tvdbBackdrops)
                    .GroupBy(b => b.Url, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.First())
                    .Take(target == int.MaxValue ? int.MaxValue : target)
                    .ToList();

                var fanartCount = fanartBackdrops.Count;
                var tvdbCount = tvdbBackdrops.Count;
                var combinedCount = combined.Count;
                var combinedLog = string.Format(
                    "Collected {0} fanart.tv backdrops, {1} TVDB backdrops; returning {2} for {3}",
                    fanartCount, tvdbCount, combinedCount, item.Name);
                _logger.LogInformation("{Message}", (object)combinedLog);
                images.AddRange(combined);
            }

            // Season-level images
            if (item is Season && seasonNumber.HasValue)
            {
                _logger.LogInformation("Fetching season images for {Name} S{SeasonNumber} (TVDB {TvdbId})", item.Name, seasonNumber, tvdbId);
                var seasonImages = new List<RemoteImageInfo>();

                // TVDB primary/banners first (main source)
                var displayOrder = (item as Season)?.Series?.DisplayOrder;
                if (string.IsNullOrWhiteSpace(displayOrder))
                {
                    displayOrder = "official";
                }
                _logger.LogInformation("Using display order '{DisplayOrder}' for season images on {Name}", displayOrder, item.Name);
                seasonImages.AddRange(GetTvdbSeasonImages(tvdbId, seasonNumber.Value, displayOrder!, tvdbSeries));

                // Fanart.tv as fallback
                if (fanart != null)
                {
                    seasonImages.AddRange(await ToImageInfosAsync(FilterSeason(fanart.SeasonPosters, seasonNumber.Value), ImageType.Primary, cancellationToken));
                    seasonImages.AddRange(await ToImageInfosAsync(FilterSeason(fanart.SeasonBanners, seasonNumber.Value), ImageType.Banner, cancellationToken));
                    seasonImages.AddRange(await ToImageInfosAsync(FilterSeason(fanart.SeasonThumbs, seasonNumber.Value), ImageType.Thumb, cancellationToken));
                }

                _logger.LogInformation("Season images collected for {Name} S{SeasonNumber}: {Count}", item.Name, seasonNumber, seasonImages.Count);
                images.AddRange(seasonImages);
            }

            if (images.Count == 0)
            {
                var aniListImage = await GetAniListImageAsync(item, cancellationToken);
                if (aniListImage != null)
                {
                    images.Add(aniListImage);
                }
            }

            return ImageUrlValidator.Filter(images);
        }

        private async Task<RemoteImageInfo?> GetAniListImageAsync(BaseItem item, CancellationToken cancellationToken)
        {
            var id = item.GetProviderId(Constants.AniListProviderId);
            if (string.IsNullOrWhiteSpace(id) || !int.TryParse(id, out var aniListId))
            {
                return null;
            }

            var anime = await _apiService.GetAniListAnimeAsync(aniListId, cancellationToken);
            var url = anime?.CoverImage?.Large;
            if (string.IsNullOrWhiteSpace(url))
            {
                return null;
            }

            return new RemoteImageInfo
            {
                ProviderName = Name,
                Url = url,
                Type = ImageType.Primary,
                Language = "en"
            };
        }

        public Task<HttpResponseMessage> GetImageResponse(string url, CancellationToken cancellationToken)
        {
            return _fanartClient.GetImageResponseAsync(url, cancellationToken);
        }

        private string? GetTvdbId(BaseItem item)
        {
            if (item is Season season && season.Series != null)
            {
                var seriesId = season.Series.GetProviderId(MetadataProvider.Tvdb);
                if (!string.IsNullOrWhiteSpace(seriesId))
                {
                    return seriesId;
                }
            }

            var id = item.GetProviderId(MetadataProvider.Tvdb);
            return string.IsNullOrWhiteSpace(id) ? null : id;
        }

        private int? TryParseSeasonNumber(string? name)
        {
            return SeasonNumberParser.TryParse(name);
        }

        private async Task<List<RemoteImageInfo>> ToImageInfosAsync(IEnumerable<FanartImage> source, ImageType type, CancellationToken cancellationToken)
        {
            var list = new List<RemoteImageInfo>();
            foreach (var image in FilterByLanguage(source))
            {
                if (string.IsNullOrWhiteSpace(image.Url))
                {
                    continue;
                }

                var info = new RemoteImageInfo
                {
                    ProviderName = Name,
                    Url = image.Url!,
                    Type = type,
                    // "00" is Fanart.tv's "no language"; Jellyfin expects null for that.
                    Language = NormalizeLanguage(image.Language) is var language && language != "00" ? language : null
                };

                var size = await TryGetImageSizeAsync(image.Url!, cancellationToken);
                if (size.HasValue)
                {
                    info.Width = size.Value.Width;
                    info.Height = size.Value.Height;
                }

                list.Add(info);
            }

            return list;
        }

        private IEnumerable<FanartImage> FilterSeason(IEnumerable<FanartSeasonImage> images, int seasonNumber)
        {
            var seasonStr = seasonNumber.ToString();
            return images.Where(i => string.Equals(i.Season, seasonStr, StringComparison.OrdinalIgnoreCase));
        }

        private IEnumerable<T> FilterByLanguage<T>(IEnumerable<T> images) where T : FanartImage
        {
            if (!_hasLanguageOverride)
            {
                return images;
            }

            return images.Where(img => IsLanguageMatch(img.Language));
        }

        private bool IsLanguageMatch(string? language)
        {
            var normalized = NormalizeLanguage(language);
            return _fanartLanguageOverride.Contains(normalized);
        }

        private static string NormalizeLanguage(string? language)
        {
            if (string.IsNullOrWhiteSpace(language))
            {
                return "00";
            }

            return language.Trim();
        }

        private static HashSet<string> ParseFanartLanguages(string? configValue)
        {
            if (string.IsNullOrWhiteSpace(configValue))
            {
                return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }

            if (string.Equals(configValue.Trim(), "all", StringComparison.OrdinalIgnoreCase))
            {
                return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }

            var parts = configValue
                .Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(value => value.Trim())
                .Where(value => value.Length > 0)
                .Select(value => string.Equals(value, "none", StringComparison.OrdinalIgnoreCase) ? "00" : value);

            return new HashSet<string>(parts, StringComparer.OrdinalIgnoreCase);
        }

        private async Task<(int Width, int Height)?> TryGetImageSizeAsync(string url, CancellationToken cancellationToken)
        {
            if (!_config.FanartProbeImageSize || string.IsNullOrWhiteSpace(url))
            {
                return null;
            }

            if (_fanartSizeCache.TryGetValue(url, out var cached))
            {
                return cached;
            }

            if (!ImageUrlValidator.IsAllowed(url))
            {
                _logger.LogDebug("Skipping image size probe for URL outside the allowed image hosts: {Url}", url);
                return null;
            }

            try
            {
                using var response = await ImageHttpClient.GetStartAsync(url, 65535, cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    return null;
                }

                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                var buffer = new byte[65536];
                var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
                if (read <= 0)
                {
                    return null;
                }

                if (TryReadPngSize(buffer, read, out var width, out var height) ||
                    TryReadJpegSize(buffer, read, out width, out height))
                {
                    _fanartSizeCache.TryAdd(url, (width, height));
                    return (width, height);
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "Failed to probe Fanart.tv image size for {Url}", url);
            }

            return null;
        }

        private static bool TryReadPngSize(byte[] buffer, int length, out int width, out int height)
        {
            width = 0;
            height = 0;

            if (length < 24)
            {
                return false;
            }

            if (buffer[0] != 0x89 || buffer[1] != 0x50 || buffer[2] != 0x4E || buffer[3] != 0x47)
            {
                return false;
            }

            width = (buffer[16] << 24) | (buffer[17] << 16) | (buffer[18] << 8) | buffer[19];
            height = (buffer[20] << 24) | (buffer[21] << 16) | (buffer[22] << 8) | buffer[23];
            return width > 0 && height > 0;
        }

        private static bool TryReadJpegSize(byte[] buffer, int length, out int width, out int height)
        {
            width = 0;
            height = 0;

            if (length < 4 || buffer[0] != 0xFF || buffer[1] != 0xD8)
            {
                return false;
            }

            var index = 2;
            while (index + 1 < length)
            {
                if (buffer[index] != 0xFF)
                {
                    index++;
                    continue;
                }

                var marker = buffer[index + 1];
                if (marker == 0xD9 || marker == 0xDA)
                {
                    break;
                }

                if (index + 3 >= length)
                {
                    break;
                }

                var segmentLength = (buffer[index + 2] << 8) | buffer[index + 3];
                if (segmentLength < 2)
                {
                    break;
                }

                if (IsJpegStartOfFrameMarker(marker))
                {
                    if (index + 8 >= length)
                    {
                        return false;
                    }

                    height = (buffer[index + 5] << 8) | buffer[index + 6];
                    width = (buffer[index + 7] << 8) | buffer[index + 8];
                    return width > 0 && height > 0;
                }

                index += 2 + segmentLength;
            }

            return false;
        }

        private static bool IsJpegStartOfFrameMarker(byte marker)
        {
            return marker == 0xC0 || marker == 0xC1 || marker == 0xC2 || marker == 0xC3
                || marker == 0xC5 || marker == 0xC6 || marker == 0xC7
                || marker == 0xC9 || marker == 0xCA || marker == 0xCB
                || marker == 0xCD || marker == 0xCE || marker == 0xCF;
        }

        private List<RemoteImageInfo> GetTvdbBackdrops(int? seriesId, TvdbSeriesExtended? series)
        {
            if (!seriesId.HasValue || series?.Artworks == null)
            {
                return new List<RemoteImageInfo>();
            }

            var totalArtworks = series.Artworks.Count;
            var backdropCandidates = series.Artworks
                .Where(a => IsBackdropType(a))
                .Where(a => !string.IsNullOrWhiteSpace(a.Image))
                .ToList();

            var backdrops = backdropCandidates
                .Where(PassBackdropQuality)
                .Select(a => new RemoteImageInfo
                {
                    ProviderName = Name,
                    Url = a.Image!,
                    Type = ImageType.Backdrop,
                    Width = a.Width,
                    Height = a.Height,
                    CommunityRating = ToRating(a.Score)
                })
                .ToList();

            if (backdrops.Count == 0 && backdropCandidates.Count > 0 && (_config.BackdropMinWidth > 0 || _config.BackdropMinHeight > 0 || _config.BackdropMinAspectRatio > 0))
            {
                _logger.LogInformation("TVDB backdrops for series {SeriesId}: relaxing quality filter (had {CandidateCount} candidates, none passed)", seriesId, backdropCandidates.Count);
                backdrops = backdropCandidates
                    .Select(a => new RemoteImageInfo
                    {
                        ProviderName = Name,
                        Url = a.Image!,
                        Type = ImageType.Backdrop,
                        Width = a.Width,
                        Height = a.Height,
                        CommunityRating = ToRating(a.Score)
                    })
                    .ToList();
            }

            _logger.LogInformation("TVDB backdrops for series {SeriesId}: kept {Kept} of {Total} artworks after type/quality filter", seriesId, backdrops.Count, totalArtworks);

            return backdrops;
        }

        private List<RemoteImageInfo> GetTvdbSeriesImages(int seriesId, TvdbSeriesExtended? series)
        {
            if (series?.Artworks == null)
            {
                return new List<RemoteImageInfo>();
            }

            var list = new List<RemoteImageInfo>();

            list.AddRange(series.Artworks.Where(a => a.Type == 2 && !string.IsNullOrWhiteSpace(a.Image)).Select(a => new RemoteImageInfo
            {
                ProviderName = Name,
                Url = a.Image!,
                Type = ImageType.Primary,
                Width = a.Width,
                Height = a.Height,
                CommunityRating = ToRating(a.Score)
            }));

            list.AddRange(series.Artworks.Where(a => a.Type == 1 && !string.IsNullOrWhiteSpace(a.Image)).Select(a => new RemoteImageInfo
            {
                ProviderName = Name,
                Url = a.Image!,
                Type = ImageType.Banner,
                Width = a.Width,
                Height = a.Height,
                CommunityRating = ToRating(a.Score)
            }));

            list.AddRange(series.Artworks.Where(a => a.Type == 23 && !string.IsNullOrWhiteSpace(a.Image)).Select(a => new RemoteImageInfo
            {
                ProviderName = Name,
                Url = a.Image!,
                Type = ImageType.Logo,
                Width = a.Width,
                Height = a.Height,
                CommunityRating = ToRating(a.Score)
            }));

            list.AddRange(series.Artworks.Where(a => a.Type == 22 && !string.IsNullOrWhiteSpace(a.Image)).Select(a => new RemoteImageInfo
            {
                ProviderName = Name,
                Url = a.Image!,
                Type = ImageType.Art,
                Width = a.Width,
                Height = a.Height,
                CommunityRating = ToRating(a.Score)
            }));

            _logger.LogInformation("TVDB series art for {SeriesId}: {PosterCount} posters, {BannerCount} banners, {LogoCount} logos, {ArtCount} clearart",
                seriesId, list.Count(i => i.Type == ImageType.Primary), list.Count(i => i.Type == ImageType.Banner), list.Count(i => i.Type == ImageType.Logo), list.Count(i => i.Type == ImageType.Art));

            return list;
        }

        // One source being down or slow must not cost the pictures of the others, nor the AniList fallback.
        private async Task<T?> TrySourceAsync<T>(string source, string? itemName, Func<CancellationToken, Task<T?>> fetch, CancellationToken cancellationToken)
            where T : class
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(SourceTimeout);
            try
            {
                return await fetch(timeout.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("{Source} artwork lookup failed for {Name} ({Reason}); continuing with the other sources",
                    source, itemName, ex is OperationCanceledException ? "timeout" : ex.Message);
                return null;
            }
        }

        private IEnumerable<RemoteImageInfo> GetTvdbSeasonImages(string tvdbId, int seasonNumber, string displayOrder, TvdbSeriesExtended? series)
        {
            if (!int.TryParse(tvdbId, out _))
            {
                return Array.Empty<RemoteImageInfo>();
            }

            if (series?.Artworks == null || series.Seasons == null)
            {
                return Array.Empty<RemoteImageInfo>();
            }

            var seasonsMatchingNumber = series.Seasons
                .Where(s => s.Number == seasonNumber)
                .ToList();

            if (seasonsMatchingNumber.Count == 0)
            {
                return Array.Empty<RemoteImageInfo>();
            }

            var selectedSeason = seasonsMatchingNumber
                .FirstOrDefault(s => string.Equals(s.Type?.Type, displayOrder, StringComparison.OrdinalIgnoreCase))
                ?? seasonsMatchingNumber.FirstOrDefault(s => string.Equals(s.Type?.Type, "official", StringComparison.OrdinalIgnoreCase))
                ?? seasonsMatchingNumber.First();

            var seasonId = selectedSeason.Id;
            _logger.LogInformation("Selected TVDB season {SeasonId} for S{SeasonNumber} using type '{Type}' (display order: {DisplayOrder})",
                seasonId, seasonNumber, selectedSeason.Type?.Type ?? "unknown", displayOrder);

            var list = new List<RemoteImageInfo>();

            var season = selectedSeason;

            var posters = series.Artworks.Where(a => a.Type == 7 && a.SeasonId == seasonId);
            var banners = series.Artworks.Where(a => a.Type == 6 && a.SeasonId == seasonId);

            list.AddRange(posters.Where(a => !string.IsNullOrWhiteSpace(a.Image)).Select(a => new RemoteImageInfo
            {
                ProviderName = Name,
                Url = a.Image!,
                Type = ImageType.Primary,
                Width = a.Width,
                Height = a.Height,
                CommunityRating = ToRating(a.Score)
            }));

            list.AddRange(banners.Where(a => !string.IsNullOrWhiteSpace(a.Image)).Select(a => new RemoteImageInfo
            {
                ProviderName = Name,
                Url = a.Image!,
                Type = ImageType.Banner,
                Width = a.Width,
                Height = a.Height,
                CommunityRating = ToRating(a.Score)
            }));

            // If no poster found, use season.Image from seasons list as a last resort
            if (!list.Any(l => l.Type == ImageType.Primary) && season != null && !string.IsNullOrWhiteSpace(season.Image))
            {
                list.Add(new RemoteImageInfo
                {
                    ProviderName = Name,
                    Url = season.Image,
                    Type = ImageType.Primary
                });
            }

            return list;
        }

        private bool PassBackdropQuality(TvdbArtwork artwork)
        {
            if (artwork.Width.HasValue && artwork.Width.Value < _config.BackdropMinWidth && _config.BackdropMinWidth > 0)
            {
                return false;
            }

            if (artwork.Height.HasValue && artwork.Height.Value < _config.BackdropMinHeight && _config.BackdropMinHeight > 0)
            {
                return false;
            }

            if (_config.BackdropMinAspectRatio > 0 &&
                artwork.Width.HasValue && artwork.Height.HasValue && artwork.Height.Value > 0)
            {
                var aspect = artwork.Width.Value / (double)artwork.Height.Value;
                if (aspect < _config.BackdropMinAspectRatio)
                {
                    return false;
                }
            }

            return true;
        }

        private bool IsBackdropType(TvdbArtwork artwork)
        {
            // TVDB artwork types: 3 = series/season background in the v4 API.
            return artwork.Type == 3;
        }

        private List<RemoteImageInfo> FilterBackdrops(List<RemoteImageInfo> images)
        {
            if (_config.BackdropMinWidth <= 0 && _config.BackdropMinHeight <= 0 && _config.BackdropMinAspectRatio <= 0)
            {
                return images;
            }

            return images.Where(img =>
            {
                if (_config.BackdropMinWidth > 0 && img.Width.HasValue && img.Width.Value < _config.BackdropMinWidth)
                {
                    return false;
                }

                if (_config.BackdropMinHeight > 0 && img.Height.HasValue && img.Height.Value < _config.BackdropMinHeight)
                {
                    return false;
                }

                if (_config.BackdropMinAspectRatio > 0 && img.Width.HasValue && img.Height.HasValue && img.Height.Value > 0)
                {
                    var aspect = img.Width.Value / (double)img.Height.Value;
                    if (aspect < _config.BackdropMinAspectRatio)
                    {
                        return false;
                    }
                }

                return true;
            }).ToList();
        }

        private double? ToRating(int? score)
        {
            if (!score.HasValue)
            {
                return null;
            }

            // TVDB scores are large integers; normalize to 0-10 range
            return Math.Min(10, Math.Round(score.Value / 10000.0, 2));
        }
    }
}
