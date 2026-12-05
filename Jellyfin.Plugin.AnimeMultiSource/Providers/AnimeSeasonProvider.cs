using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.Providers;
using Microsoft.Extensions.Logging;
using Jellyfin.Plugin.AnimeMultiSource.Configuration;

namespace Jellyfin.Plugin.AnimeMultiSource.Providers
{
    public class AnimeSeasonProvider : IRemoteMetadataProvider<Season, SeasonInfo>, IHasOrder
    {
        // Run before Jellyfin's core providers (default order 50) for anime libraries.
        public int Order => 10;

        private readonly ILogger<AnimeSeasonProvider> _logger;
        private readonly ApiService _apiService;
        private readonly AnimeListsApiClient _animeListsApiClient;
        private readonly SeasonEntryResolver _seasonEntryResolver;
        private readonly EntryDetailsLoader _entryDetails;
        private readonly PlexMatchParser _plexMatchParser;
        private readonly AnimeListMapper _animeListMapper;
        private readonly TagFilterService _tagFilterService;
        private readonly ILocalizationManager _localization;
        private readonly ILibraryManager _libraryManager;
        private PluginConfiguration _config;

        public AnimeSeasonProvider(ILogger<AnimeSeasonProvider> logger, ILocalizationManager localization, ILibraryManager libraryManager)
        {
            _logger = logger;
            _localization = localization;
            _libraryManager = libraryManager;
            _config = Plugin.GetConfigurationSafe(_logger);

            var httpClientHandler = new HttpClientHandler
            {
                AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate
            };

            var httpClient = new HttpClient(httpClientHandler);
            _apiService = new ApiService(httpClient, logger);
            _animeListsApiClient = new AnimeListsApiClient(httpClient, logger);
            _animeListMapper = new AnimeListMapper(httpClient, logger);
            _seasonEntryResolver = new SeasonEntryResolver(_animeListsApiClient, _apiService, _animeListMapper);
            _entryDetails = new EntryDetailsLoader(_apiService, logger);
            _plexMatchParser = new PlexMatchParser(logger);
            _tagFilterService = new TagFilterService();
        }

        public string Name => $"{Constants.PluginName} Season";

        public async Task<MetadataResult<Season>> GetMetadata(SeasonInfo info, CancellationToken cancellationToken)
        {
            var result = new MetadataResult<Season>();
            _config = Plugin.GetConfigurationSafe(_logger);
            if (ItemExclusion.IsExcluded(info.Path, _config) || IsParentSeriesExcluded(info))
            {
                return result;
            }

            _logger.LogInformation("=== SEASON PROVIDER CALL for: {SeasonName} (Season {SeasonNumber}, Path: {Path}) ===",
                info.Name, info.IndexNumber, info.Path);

            // Jellyfin's own folder parsing only understands English "Season N"/"S1" names, so
            // libraries using a localized season folder (e.g. French "Saison 1") arrive here with
            // no IndexNumber at all. Fall back to parsing the season folder name ourselves before
            // giving up.
            var resolvedSeasonNumber = info.IndexNumber
                ?? SeasonNumberParser.TryParse(Path.GetFileName(info.Path?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)))
                ?? SeasonNumberParser.TryParse(info.Name);

            if (!resolvedSeasonNumber.HasValue || resolvedSeasonNumber.Value < 0)
            {
                _logger.LogDebug("Skipping season metadata: invalid season number for {Name}", info.Name);
                return result;
            }

            var baseAniListId = await ResolveRootAniListIdAsync(info, cancellationToken);
            var seasonNumber = resolvedSeasonNumber.Value;
            if (!baseAniListId.HasValue)
            {
                _logger.LogWarning("Skipping season metadata: unable to resolve AniList root id for {Name}", info.Name);
                return result;
            }

            // The anime-lists API lays the series out the way TVDB/TMDb do. Follow it when it knows the season: the entry it
            // names is the season (Maria Holic season 2 = "Maria Holic Alive"). A season it marks as inferred (one long
            // entry split into several seasons, like the nine Dragon Ball Z sagas) shares the entry with its neighbours:
            // it takes the entry's rating, genres, studios and people, but not its title, overview or ids. Only when the API
            // has no answer (or is off) is the season placed from Fribb's mapping, by the series' TVDB id and each entry's TVDB
            // season; AniList's sequel links are the last resort.
            // Only the series' own TVDB id: a season's Tvdb id is the TVDB id of that season.
            long? seriesTvdbId = info.SeriesProviderIds != null
                && TryGetValueIgnoreCase(info.SeriesProviderIds, MetadataProvider.Tvdb.ToString(), out var seriesTvdbValue)
                && long.TryParse(seriesTvdbValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedTvdbId)
                    ? parsedTvdbId
                    : null;
            var entry = seasonNumber >= 1
                ? await _seasonEntryResolver.ResolveAsync(_config.EffectiveAnimeListsApiUrl, baseAniListId.Value, seriesTvdbId, seasonNumber, cancellationToken)
                : null;
            var apiDecided = entry?.FromApi == true;

            // For certain series (the Dragon Ball family), defer seasons to TVDB/other providers to avoid bad AniList chains.
            // Only needed when the API did not name the season; with it the chain is not used at all.
            if (!apiDecided && AnimeMultiSourceService.ShouldDeferSeasonToTvdb(baseAniListId.Value, seasonNumber))
            {
                _logger.LogInformation("Skipping season metadata for {Name} S{SeasonNumber}: deferred to TVDB/other providers (override rule)", info.Name, seasonNumber);
                return result;
            }

            _logger.LogInformation("Fetching season metadata for {Name} S{SeasonNumber} using AniList base ID {AniListId}", info.Name, seasonNumber, baseAniListId);

            ApiService.AniListSeasonDetail? seasonDetail = null;
            if (seasonNumber == 0)
            {
                seasonDetail = await _apiService.GetSeasonByNumberAsync(baseAniListId.Value, seasonNumber, cancellationToken);
            }
            else if (entry?.OwnsEntry == true && entry.AniListId is long ownId && ownId <= int.MaxValue)
            {
                seasonDetail = await _apiService.GetAniListSeasonDetailAsync((int)ownId, cancellationToken: cancellationToken);
            }
            else if (entry != null)
            {
                _logger.LogInformation("Season {SeasonNumber} of {Name} shares its anime entry (AniList {AniListId}) with other seasons (inferred: {Inferred}); no own title, overview or ids",
                    seasonNumber, info.Name, entry.AniListId, entry.Inferred);
            }

            // What the season card takes from its entry: rating, genres, studios, people, tags. A season that owns its entry
            // uses it; a split season uses the shared entry; season 0 uses its own special entry.
            var dataAniListId = seasonDetail?.AniListId ?? entry?.AniListId;
            var dataMalId = seasonDetail?.MalId ?? entry?.MalId;
            var details = await LoadEntryDetailsAsync(dataAniListId, dataMalId, entry?.KitsuId, cancellationToken);

            if (seasonDetail == null)
            {
                if (_config.SeasonTitleFormat == SeasonTitleFormatType.Numbered)
                {
                    var seasonNameFallback = seasonNumber <= 0 ? "Specials" : GetLocalizedSeasonNumberName(seasonNumber);
                    var sortNameFallback = $"Season {seasonNumber:00}";
                    _logger.LogWarning(
                        "No season detail found for {Name} S{SeasonNumber} (AniList base {AniListId}); applying numbered fallback title",
                        info.Name, seasonNumber, baseAniListId);

                    // The original title is the anime entry's name; a split season shares its entry, so it carries that name.
                    var sharedTitle = details?.AniList?.Title?.English ?? details?.AniList?.Title?.Romaji ?? details?.AniList?.Title?.Native;
                    var fallbackSeason = new Season
                    {
                        Name = seasonNameFallback,
                        SortName = sortNameFallback,
                        ForcedSortName = sortNameFallback,
                        OriginalTitle = sharedTitle ?? seasonNameFallback,
                        IndexNumber = seasonNumber
                    };

                    if (details != null)
                    {
                        await ApplyEntryDetailsAsync(fallbackSeason, result, details, dataAniListId, cancellationToken);
                    }

                    result.Item = fallbackSeason;
                    result.HasMetadata = true;
                    return result;
                }

                _logger.LogWarning("No season detail found for {Name} S{SeasonNumber} (AniList base {AniListId})", info.Name, seasonNumber, baseAniListId);
                return result;
            }

            var seasonName = GetSeasonName(seasonDetail, seasonNumber, info.Name);
            var sortName = $"Season {seasonNumber:00}";
            var originalTitle = seasonNumber == 0
                ? seasonName
                : seasonDetail.TitleEnglish
                    ?? seasonDetail.TitleRomaji
                    ?? seasonDetail.TitleNative
                    ?? seasonName;

            string? overview = null;
            int? malIdForOverview = seasonDetail.MalId;
            // The series MAL id belongs to season 1. Using it for S2+/specials displays the
            // wrong synopsis whenever the season's AniList entry has no idMal.
            if (ShouldUseJikanOverview() && !malIdForOverview.HasValue && seasonNumber == 1)
            {
                malIdForOverview = await ResolveSeriesMalIdAsync(info);
            }

            if (ShouldUseJikanOverview() && malIdForOverview.HasValue)
            {
                var jikanData = await _apiService.GetJikanAnimeAsync(malIdForOverview.Value, cancellationToken);
                overview = jikanData?.Synopsis;
            }

            if (string.IsNullOrWhiteSpace(overview))
            {
                overview = DescriptionText.StripHtmlOrNull(seasonDetail.Description);
            }

            // Season 0 is one folder for unrelated OVAs/specials; one entry's metadata must not
            // describe the whole season.
            if (seasonNumber == 0)
            {
                overview = null;
            }

            var season = new Season
            {
                Name = seasonName,
                SortName = sortName,
                ForcedSortName = sortName,
                OriginalTitle = originalTitle,
                Overview = overview,
                IndexNumber = seasonNumber
            };

            if (seasonDetail.StartDate.HasValue)
            {
                season.PremiereDate = seasonDetail.StartDate.Value;
                season.ProductionYear = seasonDetail.StartDate.Value.Year;
            }

            if (seasonDetail.EndDate.HasValue)
            {
                // Season does not expose a dedicated end date field in some Jellyfin versions; ignore if not supported.
            }

            if (seasonDetail.AverageScore.HasValue)
            {
                season.CommunityRating = (float)(seasonDetail.AverageScore.Value / 10.0);
            }

            season.ProviderIds ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (seasonNumber != 0)
            {
                if (seasonDetail.StartDate.HasValue)
                {
                    season.PremiereDate = seasonDetail.StartDate.Value;
                    season.ProductionYear = seasonDetail.StartDate.Value.Year;
                }

                if (seasonDetail.AverageScore.HasValue)
                {
                    season.CommunityRating = (float)(seasonDetail.AverageScore.Value / 10.0);
                }

                if (seasonDetail.Genres?.Count > 0)
                {
                    var genres = seasonDetail.Genres;
                    season.Genres = genres.ToArray();
                }

                // A season-0 AniList entry describes only one special; never apply its ids to
                // the whole Specials season.
                season.SetProviderId(Constants.AniListProviderId, seasonDetail.AniListId.ToString());
                if (seasonDetail.MalId.HasValue)
                {
                    season.SetProviderId(Constants.MalProviderId, seasonDetail.MalId.Value.ToString());
                }
            }

            if (details != null)
            {
                await ApplyEntryDetailsAsync(season, result, details, seasonDetail.AniListId, cancellationToken);
            }

            // Jikan and AniList were both out of reach: AniList's genres from the season query are all there is.
            if ((season.Genres == null || season.Genres.Length == 0) && seasonDetail.Genres?.Count > 0)
            {
                season.Genres = seasonDetail.Genres.ToArray();
            }

            result.Item = season;
            result.HasMetadata = true;
            _logger.LogInformation("Season metadata populated for {Name} S{SeasonNumber} with AniList ID {AniListId}", info.Name, seasonNumber, seasonDetail.AniListId);
            return result;
        }

        // Rating, genres, studios, people and tags of one anime entry: the same sources and rules as the show card (Jikan,
        // AniList, Kitsu as the rating fallback, AniDB for tags), taken from the season's own entry.
        private async Task<EntryDetails?> LoadEntryDetailsAsync(long? aniListId, long? malId, long? kitsuId, CancellationToken cancellationToken = default)
        {
            if (!aniListId.HasValue && !malId.HasValue)
            {
                return null;
            }

            try
            {
                if (!kitsuId.HasValue && aniListId.HasValue)
                {
                    await _animeListMapper.LoadAnimeListsAsync();
                    kitsuId = _animeListMapper.GetMappingByAniListId(aniListId.Value)?.kitsu_id;
                }

                return await _entryDetails.LoadAsync(_config, aniListId, malId, kitsuId, includePeople: true, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error loading details for AniList {AniListId} / MAL {MalId}", aniListId, malId);
                return null;
            }
        }

        private async Task ApplyEntryDetailsAsync(Season season, MetadataResult<Season> result, EntryDetails details, long? tagsAniListId, CancellationToken cancellationToken = default)
        {
            season.OfficialRating = details.ParentalRating;

            if (details.Genres.Count > 0)
            {
                season.Genres = details.Genres.ToArray();
            }

            if (details.Studios.Count > 0)
            {
                season.Studios = details.Studios.ToArray();
            }

            if (details.People.Count > 0)
            {
                result.People = details.People;
            }

            // Tags come from AniDB, through the same filter as the show; the season entry's AniList tags when AniDB gives
            // none. The two are never merged.
            if (_config.EnableAniDbTags && tagsAniListId is long id && id <= int.MaxValue)
            {
                var tags = await GetSeasonTagsAsync((int)id, cancellationToken);
                if (tags.Count == 0)
                {
                    tags = _apiService.GetAniListTags(details.AniList);
                    if (tags.Count > 0)
                    {
                        _logger.LogInformation("No AniDB tags for {Name} (AniList {AniListId}); using {Count} AniList tags instead", season.Name, id, tags.Count);
                    }
                }

                season.Tags = tags.ToArray();
            }
        }

        // A virtual season (one with no folder of its own) arrives with no path, so the path check
        // alone can't tell that its series is excluded. Find the series by its AniList id instead;
        // when several series share that id, only skip if every one of them is excluded.
        private bool IsParentSeriesExcluded(SeasonInfo info)
        {
            if (!string.IsNullOrWhiteSpace(info.Path) || string.IsNullOrWhiteSpace(_config.ExcludedPaths))
            {
                return false;
            }


            if (info.SeriesProviderIds == null || info.SeriesProviderIds.Count == 0)
            {
                return false;
            }

            // Match on any id the series has, not only AniList: a TVDB/IMDb-only series can
            // still be excluded before the plugin ever writes an AniList id.
            var providerIds = info.SeriesProviderIds
                .Where(pair => !string.IsNullOrWhiteSpace(pair.Value))
                .GroupBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First().Value, StringComparer.OrdinalIgnoreCase);
            if (providerIds.Count == 0)
            {
                return false;
            }

            var query = new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Series },
                Recursive = true,

                HasAnyProviderId = providerIds
            };
            var matches = _libraryManager.GetItemList(query).OfType<Series>().ToList();
            return matches.Count > 0 && matches.All(series => ItemExclusion.IsExcluded(series.Path, _config));
        }

        public Task<IEnumerable<RemoteSearchResult>> GetSearchResults(SeasonInfo searchInfo, CancellationToken cancellationToken)
        {
            return Task.FromResult<IEnumerable<RemoteSearchResult>>(new List<RemoteSearchResult>());
        }

        public Task<HttpResponseMessage> GetImageResponse(string url, CancellationToken cancellationToken)
        {
            return ImageHttpClient.GetAsync(url, cancellationToken);
        }

        private async Task<int?> ResolveRootAniListIdAsync(SeasonInfo info, CancellationToken cancellationToken = default)
        {
            // 1) Try provider IDs from series or season
            var idFromInfo = GetAniListIdFromInfo(info);
            if (idFromInfo.HasValue)
            {
                return await GetFirstSeasonAniListIdAsync(idFromInfo.Value, cancellationToken);
            }

            // 1b) A manual Identify can leave only a MAL/Kitsu/TVDB/IMDb id on the series.
            var mappedId = await ResolveAniListIdFromOtherProviderIdsAsync(info, cancellationToken);
            if (mappedId.HasValue)
            {
                return await GetFirstSeasonAniListIdAsync(mappedId.Value, cancellationToken);
            }

            // 2) Try reading parent .plexmatch and mapping via Fribb list
            var seasonPath = info.Path ?? string.Empty;
            // A virtual season has no folder; Directory.GetParent throws on an empty path.
            var seriesDir = string.IsNullOrWhiteSpace(seasonPath) ? null : Directory.GetParent(seasonPath)?.FullName;
            if (string.IsNullOrEmpty(seriesDir))
            {
                _logger.LogDebug("No parent directory for season path {Path}", seasonPath);
                return null;
            }

            var plexMatchPath = Path.Combine(seriesDir, Constants.PlexMatchFileName);
            if (!File.Exists(plexMatchPath))
            {
                _logger.LogDebug(".plexmatch not found at {PlexMatchPath}", plexMatchPath);
                return null;
            }

            try
            {
                var content = await File.ReadAllTextAsync(plexMatchPath, cancellationToken);
                var plexData = _plexMatchParser.ParsePlexMatch(content);

                await _animeListMapper.LoadAnimeListsAsync();
                AnimeMapping? mapping = null;
                if (plexData.AniListId.HasValue)
                {
                    mapping = _animeListMapper.GetMappingByAniListId(plexData.AniListId.Value)
                        ?? new AnimeMapping { anilist_id = plexData.AniListId.Value };
                }

                if (mapping == null && plexData.MalId.HasValue)
                {
                    mapping = _animeListMapper.GetMappingByMalId(plexData.MalId.Value)
                        ?? new AnimeMapping { mal_id = plexData.MalId.Value };
                }

                if (mapping == null && !string.IsNullOrEmpty(plexData.TvdbId))
                {
                    mapping = _animeListMapper.GetMappingByTvdbId(plexData.TvdbId);
                }

                if (mapping == null && !string.IsNullOrEmpty(plexData.ImdbId))
                {
                    mapping = _animeListMapper.GetMappingByImdbId(plexData.ImdbId);
                }

                if (mapping == null && plexData.TmdbId.HasValue)
                {

                    mapping = _animeListMapper.GetMappingByTmdbId(plexData.TmdbId.Value);
                }

                var rootId = await GetRootFromMappingAsync(mapping, cancellationToken);
                if (rootId.HasValue)
                {
                    _logger.LogInformation("Resolved AniList ID {AniListId} for series '{Title}' via .plexmatch", rootId, plexData.Title);
                    return rootId;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error resolving AniList ID from .plexmatch for season path {Path}", seasonPath);
            }

            return null;
        }

        // The first season of the series' TVDB/TMDb series according to the anime-lists API; AniList's PREQUEL walk only when
        // the API is not configured or has no answer (that walk turns Dragon Ball Super into Dragon Ball Kai).
        private async Task<int?> GetFirstSeasonAniListIdAsync(long aniListId, CancellationToken cancellationToken)
        {
            if (!string.IsNullOrWhiteSpace(_config.EffectiveAnimeListsApiUrl))
            {
                var franchise = await _animeListsApiClient.GetFranchiseAsync(_config.EffectiveAnimeListsApiUrl, aniListId, cancellationToken);
                if (franchise?.FirstSeasonAniListId is long first && first <= int.MaxValue)
                {
                    return (int)first;
                }
            }

            return await _apiService.GetRootAniListIdAsync(aniListId, cancellationToken);
        }

        private async Task<int?> ResolveAniListIdFromOtherProviderIdsAsync(SeasonInfo info, CancellationToken cancellationToken = default)
        {
            await _animeListMapper.LoadAnimeListsAsync();

            if (TryGetProviderId(info, Constants.MalProviderId, out var malValue) &&
                long.TryParse(malValue, out var malId))
            {
                return await GetRootFromMappingAsync(_animeListMapper.GetMappingByMalId(malId), cancellationToken);
            }

            if (TryGetProviderId(info, Constants.KitsuProviderId, out var kitsuValue) &&
                long.TryParse(kitsuValue, out var kitsuId))
            {
                return await GetRootFromMappingAsync(_animeListMapper.GetMappingByKitsuId(kitsuId), cancellationToken);
            }

            if (TryGetProviderId(info, MetadataProvider.Tmdb.ToString(), out var tmdbValue) &&
                long.TryParse(tmdbValue, out var tmdbId))
            {
                return await GetRootFromMappingAsync(_animeListMapper.GetMappingByTmdbId(tmdbId), cancellationToken);
            }

            if (TryGetProviderId(info, MetadataProvider.Tvdb.ToString(), out var tvdbValue) &&
                long.TryParse(tvdbValue, out _))
            {
                return await GetRootFromMappingAsync(_animeListMapper.GetMappingByTvdbId(tvdbValue), cancellationToken);
            }

            if (TryGetProviderId(info, MetadataProvider.Imdb.ToString(), out var imdbValue) &&
                !string.IsNullOrWhiteSpace(imdbValue))
            {
                return await GetRootFromMappingAsync(_animeListMapper.GetMappingByImdbId(imdbValue), cancellationToken);
            }

            return null;
        }

        private async Task<int?> GetRootFromMappingAsync(AnimeMapping? mapping, CancellationToken cancellationToken = default)
        {
            if (mapping == null)
            {
                return null;
            }

            var aniListId = mapping.anilist_id;
            if (!aniListId.HasValue && mapping.mal_id.HasValue)
            {
                aniListId = await _apiService.GetAniListIdByMalIdAsync(mapping.mal_id.Value, cancellationToken);
            }

            return aniListId.HasValue
                ? await GetFirstSeasonAniListIdAsync(aniListId.Value, cancellationToken)
                : null;
        }

        private bool TryGetProviderId(SeasonInfo info, string key, out string value)
        {
            if (info.SeriesProviderIds != null &&
                TryGetValueIgnoreCase(info.SeriesProviderIds, key, out value))
            {
                return true;
            }

            if (info.ProviderIds != null &&
                TryGetValueIgnoreCase(info.ProviderIds, key, out value))
            {
                return true;
            }

            value = string.Empty;
            return false;
        }

        private int? GetAniListIdFromInfo(SeasonInfo info)
        {
            if (info.SeriesProviderIds != null &&
                TryGetValueIgnoreCase(info.SeriesProviderIds, Constants.AniListProviderId, out var seriesAniList) &&
                int.TryParse(seriesAniList, out var seriesId))
            {
                return seriesId;
            }

            if (info.ProviderIds != null &&
                TryGetValueIgnoreCase(info.ProviderIds, Constants.AniListProviderId, out var seasonAniList) &&
                int.TryParse(seasonAniList, out var seasonId))
            {
                return seasonId;
            }

            return null;
        }

        private bool TryGetValueIgnoreCase(IDictionary<string, string> dict, string key, out string value)
        {
            foreach (var kvp in dict)
            {
                if (kvp.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
                {
                    value = kvp.Value;
                    return true;
                }
            }

            value = string.Empty;
            return false;
        }

        // Uses Jellyfin's own "NameSeasonNumber" localized format string (e.g. "Season {0}" in
        // English, "Saison {0}" in French) so numbered season titles follow the server's
        // configured display language instead of always being English.
        private string GetLocalizedSeasonNumberName(int seasonNumber)
        {
            try
            {
                var format = _localization.GetLocalizedString("NameSeasonNumber");
                return string.Format(System.Globalization.CultureInfo.InvariantCulture, format, seasonNumber);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to localize season name for season {SeasonNumber}; using English fallback", seasonNumber);
                return $"Season {seasonNumber}";
            }
        }

        private string GetSeasonName(ApiService.AniListSeasonDetail seasonDetail, int seasonNumber, string fallbackName)
        {
            if (seasonNumber <= 0)
            {
                return "Specials";
            }

            if (_config.SeasonTitleFormat == SeasonTitleFormatType.Numbered)
            {
                return GetLocalizedSeasonNumberName(seasonNumber);
            }

            return seasonDetail.TitleEnglish
                ?? seasonDetail.TitleRomaji
                ?? seasonDetail.TitleNative
                ?? (seasonNumber == 0 ? "Specials" : fallbackName);
        }

        private bool ShouldUseJikanOverview()
        {
            return _config.SeasonOverviewSource == SeasonOverviewSourceType.Jikan
                || _config.SeasonOverviewSource == SeasonOverviewSourceType.PreferJikan;
        }

        private async Task<int?> ResolveSeriesMalIdAsync(SeasonInfo info)
        {
            if (info.SeriesProviderIds != null &&
                TryGetValueIgnoreCase(info.SeriesProviderIds, Constants.MalProviderId, out var seriesMal) &&
                int.TryParse(seriesMal, out var seriesMalId))
            {
                return seriesMalId;
            }

            // Try mapping via .plexmatch
            var seasonPath = info.Path ?? string.Empty;
            var seriesDir = string.IsNullOrWhiteSpace(seasonPath) ? null : Directory.GetParent(seasonPath)?.FullName;
            if (string.IsNullOrEmpty(seriesDir))
            {
                return null;
            }

            var plexMatchPath = Path.Combine(seriesDir, Constants.PlexMatchFileName);
            if (!File.Exists(plexMatchPath))
            {
                return null;
            }

            try
            {
                var content = await File.ReadAllTextAsync(plexMatchPath);
                var plexData = _plexMatchParser.ParsePlexMatch(content);

                await _animeListMapper.LoadAnimeListsAsync();
                AnimeMapping? mapping = null;
                if (!string.IsNullOrEmpty(plexData.TvdbId))
                {
                    mapping = _animeListMapper.GetMappingByTvdbId(plexData.TvdbId);
                }

                if (mapping == null && !string.IsNullOrEmpty(plexData.ImdbId))
                {
                    mapping = _animeListMapper.GetMappingByImdbId(plexData.ImdbId);
                }

                if (mapping?.mal_id.HasValue == true)
                {
                    return (int)mapping.mal_id.Value;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error resolving MAL ID from .plexmatch for season path {Path}", seasonPath);
            }

            return null;
        }

        private async Task<List<string>> GetSeasonTagsAsync(int aniListSeasonId, CancellationToken cancellationToken = default)
        {
            try
            {
                await _animeListMapper.LoadAnimeListsAsync();
                var mapping = _animeListMapper.GetMappingByAniListId(aniListSeasonId);
                var aniDbId = mapping?.anidb_id;
                if (!aniDbId.HasValue)
                {
                    return new List<string>();
                }

                var tags = await _apiService.GetAniDbTagsAsync(
                    aniDbId.Value,
                    _config.AniDbClientName,
                    _config.AniDbClientVersion,
                    _config.AniDbRateLimit,
                    cancellationToken);

                if (tags == null || tags.Count == 0)
                {
                    return new List<string>();
                }

                var filtered = _tagFilterService.FilterTags(tags);
                _tagFilterService.LogFilteredTags(_logger, tags, filtered);
                return filtered;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error fetching season tags for AniList season {AniListId}", aniListSeasonId);
                return new List<string>();
            }
        }
    }
}
