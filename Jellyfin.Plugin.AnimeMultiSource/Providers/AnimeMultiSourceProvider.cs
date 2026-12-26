using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;
using Microsoft.Extensions.Logging;


namespace Jellyfin.Plugin.AnimeMultiSource.Providers
{
    public class AnimeMultiSourceProvider : IRemoteMetadataProvider<Series, SeriesInfo>, IHasOrder
    {
        // Run before Jellyfin's core providers (its TMDb ones have order 1) in libraries without a saved order.
        public int Order => -30;

        private readonly ILogger<AnimeMultiSourceProvider> _logger;
        private readonly AnimeMultiSourceService _animeService;
        private readonly ApiService _apiService;

        // Add a static counter to track how many times the provider is called
        private static int _callCount = 0;

        public AnimeMultiSourceProvider(ILogger<AnimeMultiSourceProvider> logger)
        {
            _logger = logger;

            // Create service with simplified dependency chain
            _animeService = new AnimeMultiSourceService(logger);
            _apiService = new ApiService(new HttpClient(), logger);
        }

        public string Name => Constants.PluginName;

        public async Task<MetadataResult<Series>> GetMetadata(SeriesInfo info, CancellationToken cancellationToken)
        {
            // Read settings for each request so saved exclusions apply without a restart.
            var config = Plugin.GetConfigurationSafe(_logger);
            if (ItemExclusion.IsExcluded(info.Path, config))
            {
                return new MetadataResult<Series>();
            }

            var callId = Interlocked.Increment(ref _callCount);
            var assemblyVersion = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            _logger.LogInformation("=== METADATA PROVIDER CALL #{CallId} v{Version} for: {Name} (Path: {Path}) ===",
                callId, assemblyVersion, info.Name, info.Path);

            // Log the SeriesInfo properties to understand what's different between calls
            _logger.LogDebug("SeriesInfo details - Name: {Name}, Path: {Path}, Year: {Year}, IsAutomated: {IsAutomated}",
                info.Name, info.Path, info.Year, info.IsAutomated);

            var result = new MetadataResult<Series>();

            try
            {
                var metadata = await _animeService.GetMetadataForSeries(info, config, cancellationToken);
                if (metadata == null)
                {
                    _logger.LogDebug("No metadata found for {Path}", info.Path);
                    return result;
                }

                result.Item = new Series();
                result.HasMetadata = true;

                // Set basic info
                result.Item.Name = metadata.Title;
                result.Item.OriginalTitle = metadata.OriginalTitle;
                if (metadata.Year.HasValue)
                    result.Item.ProductionYear = metadata.Year.Value;

                // Set the new metadata fields
                if (!string.IsNullOrEmpty(metadata.Status))
                    result.Item.Status = GetSeriesStatus(metadata.Status);

                if (metadata.CommunityRating.HasValue)
                    result.Item.CommunityRating = (float)metadata.CommunityRating.Value;

                result.Item.Overview = metadata.Overview;

                if (metadata.ReleaseDate.HasValue)
                    result.Item.PremiereDate = metadata.ReleaseDate.Value;

                if (metadata.EndDate.HasValue)
                    result.Item.EndDate = metadata.EndDate.Value;

                if (metadata.Runtime.HasValue)
                    result.Item.RunTimeTicks = TimeSpan.FromMinutes(metadata.Runtime.Value).Ticks;

                result.Item.OfficialRating = metadata.ParentalRating;

                // Set genres
                if (metadata.Genres != null)
                    result.Item.Genres = metadata.Genres.ToArray();

                // Set studios
                if (metadata.Studios != null)
                    result.Item.Studios = metadata.Studios.ToArray();

                // Set tags
                if (metadata.Tags != null)
                    result.Item.Tags = metadata.Tags.ToArray();

                // Store AMS score (tag count) as a provider ID so it doesn't alter the displayed rating.
                var amsScore = metadata.Tags?.Count ?? 0;
                if (amsScore > 0)
                {
                    result.Item.SetProviderId(Constants.ScoreProviderId, amsScore.ToString());
                }

                // Set people
                if (metadata.People != null)
                {
                    result.People = metadata.People;
                    _logger.LogInformation("Added {PeopleCount} people to metadata", metadata.People.Count);
                }

                // Set ALL provider IDs for External IDs section
                SetAllProviderIds(result.Item, metadata);

                _logger.LogInformation("Successfully set metadata for {Title} with {GenreCount} genres, {StudioCount} studios",
                    metadata.Title, metadata.Genres?.Count ?? 0, metadata.Studios?.Count ?? 0);

                _logger.LogInformation("=== METADATA PROVIDER COMPLETED CALL #{CallId} ===", callId);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "Error in call #{CallId} for {Name}", callId, info.Name);
            }

            return result;
        }

        private SeriesStatus GetSeriesStatus(string status)
        {
            return status?.ToLower() switch
            {
                "continuing" => SeriesStatus.Continuing,
                "ended" => SeriesStatus.Ended,
                "not yet released" => SeriesStatus.Unreleased,
                // Genuinely unknown (both Jikan and AniList came up empty) - "Continuing" is the
                // safer default than "Unreleased", since this only runs for a title already in the
                // library (a truly unreleased show wouldn't have files to scan in the first place).
                _ => SeriesStatus.Continuing
            };
        }

        private void SetAllProviderIds(Series series, AnimeMetadata metadata)
        {
            // Clear existing provider IDs first
            series.ProviderIds ??= new Dictionary<string, string>();

            // Standard Jellyfin provider IDs
            if (!string.IsNullOrEmpty(metadata.TvdbId))
            {
                series.SetProviderId(MetadataProvider.Tvdb, metadata.TvdbId);
                _logger.LogDebug("Set TvdbId: {TvdbId}", metadata.TvdbId);
            }

            if (!string.IsNullOrEmpty(metadata.ImdbId))
            {
                series.SetProviderId(MetadataProvider.Imdb, metadata.ImdbId);
                _logger.LogDebug("Set ImdbId: {ImdbId}", metadata.ImdbId);
            }

            if (!string.IsNullOrEmpty(metadata.TheMovieDbId))
            {
                series.SetProviderId(MetadataProvider.Tmdb, metadata.TheMovieDbId);
                _logger.LogDebug("Set TmdbId: {TmdbId}", metadata.TheMovieDbId);
            }

            // Anime-specific provider IDs - Use the EXACT same IDs as other plugins
            if (!string.IsNullOrEmpty(metadata.AniDbId))
            {
                series.SetProviderId("AniDB", metadata.AniDbId);
                _logger.LogDebug("Set AniDB Id: {AniDbId}", metadata.AniDbId);
            }

            if (!string.IsNullOrEmpty(metadata.AniListId))
            {
                series.SetProviderId("AniList", metadata.AniListId);
                _logger.LogDebug("Set AniList Id: {AniListId}", metadata.AniListId);
            }

            if (!string.IsNullOrEmpty(metadata.AniSearchId))
            {
                series.SetProviderId("AniSearch", metadata.AniSearchId);
                _logger.LogDebug("Set AniSearch Id: {AniSearchId}", metadata.AniSearchId);
            }

            if (!string.IsNullOrEmpty(metadata.KitsuId))
            {
                series.SetProviderId("Kitsu", metadata.KitsuId);
                _logger.LogDebug("Set Kitsu Id: {KitsuId}", metadata.KitsuId);
            }

            if (!string.IsNullOrEmpty(metadata.MalId))
            {
                series.SetProviderId("Mal", metadata.MalId);
                _logger.LogDebug("Set Mal Id: {MalId}", metadata.MalId);
            }

            // Log all set provider IDs
            _logger.LogInformation("Set {Count} provider IDs for {Title}: {ProviderIds}",
                series.ProviderIds.Count, metadata.Title, string.Join(", ", series.ProviderIds.Keys));
        }

        /// <summary>Feeds the "Identify" dialog; choosing a result stores its AniList/MAL id, which the next refresh then honours.</summary>
        public async Task<IEnumerable<RemoteSearchResult>> GetSearchResults(SeriesInfo searchInfo, CancellationToken cancellationToken)
        {
            var results = new List<RemoteSearchResult>();

            // The anime-lists API knows how TVDB/TMDb split a franchise into shows. It is opt-in, so when it is off (or
            // answers nothing) fall back to Jellyfin's own search over AniList, then Jikan/MAL and Kitsu.
            try
            {
                results.AddRange(await _animeService.SeriesIdentifier.SearchAsync(searchInfo, Plugin.GetConfigurationSafe(_logger), cancellationToken));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "anime-lists search failed for '{Name}'; using AniList search", searchInfo.Name);
            }

            if (results.Count > 0)
            {
                return results;
            }

            var media = await _apiService.SearchAniListAnimeAsync(searchInfo.Name, cancellationToken);

            foreach (var anime in media)
            {
                var title = anime.Title?.English ?? anime.Title?.Romaji ?? anime.Title?.Native;
                if (string.IsNullOrWhiteSpace(title))
                {
                    continue;
                }

                var result = new RemoteSearchResult
                {
                    Name = title,
                    ProductionYear = anime.StartDate?.Year,
                    ImageUrl = ImageUrlValidator.IsAllowed(anime.CoverImage?.Large) ? anime.CoverImage?.Large : null,
                    SearchProviderName = Name,
                    ProviderIds = new Dictionary<string, string>()
                };

                if (anime.Id > 0)
                {
                    result.ProviderIds[Constants.AniListProviderId] = anime.Id.ToString();
                }

                if (anime.IdMal.HasValue)
                {
                    result.ProviderIds[Constants.MalProviderId] = anime.IdMal.Value.ToString();
                }

                if (!string.IsNullOrWhiteSpace(anime.KitsuId))
                {
                    result.ProviderIds[Constants.KitsuProviderId] = anime.KitsuId;
                }

                results.Add(result);
            }

            return results;
        }

        public Task<HttpResponseMessage> GetImageResponse(string url, CancellationToken cancellationToken)
        {
            return ImageHttpClient.GetAsync(url, cancellationToken);
        }
    }
}
