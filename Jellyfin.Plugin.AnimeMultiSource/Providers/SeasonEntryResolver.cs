using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.AnimeMultiSource.Providers
{
    /// <summary>The anime entry behind one season of a series.</summary>
    public sealed class SeasonEntry
    {
        public long? AniListId { get; set; }

        public long? MalId { get; set; }

        public long? KitsuId { get; set; }

        /// <summary>True when one long entry was split to fit this season (Dragon Ball Z's nine sagas).</summary>
        public bool Inferred { get; set; }

        /// <summary>
        /// True when the entry's own title, overview and ids describe this season. A split season shares an entry with its
        /// neighbours, so only the first of them owns it; the others still use it for rating, genres, studios and people.
        /// </summary>
        public bool OwnsEntry { get; set; }

        /// <summary>The anime-lists API named the entry (as opposed to AniList's sequel chain).</summary>
        public bool FromApi { get; set; }

        /// <summary>Fribb's mapping placed the entry in the series' TVDB layout (the API was off or had no answer).</summary>
        public bool FromMapping { get; set; }
    }

    /// <summary>
    /// Season N of "Maria Holic" is the entry "Maria Holic Alive". The anime-lists API says which entry that is the way
    /// TVDB/TMDb number it. When it is off or has no answer, Fribb's mapping (the series' TVDB id and the TVDB season of
    /// each entry) says the same; only when neither knows the season is AniList's sequel chain followed, which loops on
    /// spin-offs and drifts by one wherever AniList splits a TVDB season into several entries.
    /// </summary>
    public sealed class SeasonEntryResolver
    {
        private static readonly ConcurrentDictionary<(string Api, long Series, long Tvdb, int Season), (DateTimeOffset At, SeasonEntry? Entry)> Cache = new();
        private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(6);
        private static readonly TimeSpan MissCacheDuration = TimeSpan.FromMinutes(10);

        private readonly AnimeListsApiClient _apiClient;
        private readonly ApiService _apiService;
        private readonly AnimeListMapper _mapper;

        public SeasonEntryResolver(AnimeListsApiClient apiClient, ApiService apiService, AnimeListMapper mapper)
        {
            _apiClient = apiClient;
            _apiService = apiService;
            _mapper = mapper;
        }

        /// <summary>Pure: the entry Fribb's mapping row names for a season, or null without a row or an AniList id.</summary>
        public static SeasonEntry? FromMapping(AnimeMapping? mapping)
        {
            if (mapping?.anilist_id is not long aniListId)
            {
                return null;
            }

            return new SeasonEntry
            {
                AniListId = aniListId,
                MalId = mapping.mal_id,
                KitsuId = mapping.kitsu_id,
                OwnsEntry = true,
                FromMapping = true
            };
        }

        /// <summary>Pure: the entry an API franchise names for a season, or null when it does not have that season.</summary>
        public static SeasonEntry? FromFranchise(ApiFranchise? franchise, int seasonNumber)
        {
            var season = franchise?.FindSeason(seasonNumber);
            if (franchise == null || season == null)
            {
                return null;
            }

            // A split season only owns its entry when it is the series' first: season 1 of Hunter x Hunter is where its one
            // 148-episode entry starts, while seasons 2 and 3 are cut out of the middle of it.
            var firstSeasonNumber = franchise.Seasons.Where(s => s.Number >= 1).Select(s => s.Number).DefaultIfEmpty(1).Min();
            var entry = season.TvEntry;

            return new SeasonEntry
            {
                AniListId = entry?.AniListId,
                MalId = entry?.MalId,
                KitsuId = entry?.KitsuId,
                Inferred = season.Inferred,
                OwnsEntry = entry != null && (!season.Inferred || seasonNumber == firstSeasonNumber),
                FromApi = true
            };
        }

        /// <summary>
        /// The entry for a season of the series whose AniList id is given (and TVDB id, when known). Season 0 (specials) has
        /// no single entry of its own and is not resolved here. Null when neither the API, Fribb's mapping nor AniList's
        /// chain has the season.
        /// </summary>
        public async Task<SeasonEntry?> ResolveAsync(string? apiUrl, long seriesAniListId, long? seriesTvdbId, int seasonNumber, CancellationToken cancellationToken)
        {
            if (seasonNumber < 1 || seriesAniListId <= 0)
            {
                return null;
            }

            // The API address is part of the key: switching the API on, off or to another server takes effect at once.
            var key = (apiUrl?.Trim() ?? string.Empty, seriesAniListId, seriesTvdbId ?? 0, seasonNumber);
            if (Cache.TryGetValue(key, out var cached)
                && DateTimeOffset.UtcNow - cached.At < (cached.Entry != null ? CacheDuration : MissCacheDuration))
            {
                return cached.Entry;
            }

            SeasonEntry? entry = null;
            if (!string.IsNullOrWhiteSpace(apiUrl))
            {
                var franchise = await _apiClient.GetFranchiseAsync(apiUrl, seriesAniListId, cancellationToken).ConfigureAwait(false);
                entry = FromFranchise(franchise, seasonNumber);
            }

            if (entry == null && seriesTvdbId is long tvdbId && tvdbId > 0)
            {
                entry = await FromFribbAsync(tvdbId, seriesAniListId, seasonNumber, cancellationToken).ConfigureAwait(false);
                if (entry == null && !_mapper.HasMappings)
                {
                    // Fribb's list was never loaded (GitHub unreachable since the start). AniList's chain would only be a
                    // guess, and its ids would be written to the season: leave the season alone and look again next time.
                    return null;
                }
            }

            if (entry == null && seriesAniListId <= int.MaxValue)
            {
                var detail = await _apiService.GetSeasonByNumberAsync((int)seriesAniListId, seasonNumber, cancellationToken).ConfigureAwait(false);
                if (detail != null)
                {
                    entry = new SeasonEntry { AniListId = detail.AniListId, MalId = detail.MalId, OwnsEntry = true };
                }
            }

            // An answer from Fribb or AniList's chain while the API was supposed to answer (it was down) is only a stand-in: keep it briefly.
            var standIn = entry != null && !entry.FromApi && !string.IsNullOrWhiteSpace(apiUrl);
            Cache[key] = (standIn ? DateTimeOffset.UtcNow - (CacheDuration - MissCacheDuration) : DateTimeOffset.UtcNow, entry);
            return entry;
        }

        private async Task<SeasonEntry?> FromFribbAsync(long tvdbSeriesId, long seriesAniListId, int seasonNumber, CancellationToken cancellationToken)
        {
            try
            {
                await _mapper.LoadAnimeListsAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // The mapper logs the failure and backs off; an earlier good mapping set (if any) is still used below.
            }

            return FromMapping(_mapper.GetSeasonMapping(tvdbSeriesId, seasonNumber, seriesAniListId));
        }
    }
}
