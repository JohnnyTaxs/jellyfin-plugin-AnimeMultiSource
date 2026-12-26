using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AnimeMultiSource.Configuration;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AnimeMultiSource.Providers
{
    // Shared by AnimeScheduleMissingEpisodeProvider (runs on series refresh) and
    // AnimeScheduleRefreshTask (runs on a schedule, to catch reschedules/delays that happen
    // between refreshes - Crunchyroll et al. regularly push an episode back a week).
    public class AnimeScheduleUpcomingEpisodeUpdater
    {
        // How far ahead to pull timetable data. Longer means more advance notice in Upcoming,
        // at the cost of more AnimeSchedule API calls per candidate per run (one per ISO week per
        // air-type queried; Combined mode queries both sub and dub). Episode titles aren't
        // available from AnimeSchedule's timetable at all (it's a scheduling calendar, not an
        // episode database) - virtual episodes get a "TBA" placeholder name, so pulling further
        // ahead doesn't risk showing a made-up title, only a date that may still shift.
        private const int LookaheadWeeks = 4;

        // One client for the whole process: creating (and disposing) an HttpClient per series
        // refresh leaks sockets and defeats connection pooling.
        private static readonly HttpClient Http = CreateHttpClient();

        // A series can be refreshed by the post-refresh queue and the scheduled task at the same
        // time. Serialize per series id so neither run duplicates virtual episodes or races the
        // other's season writes. The dictionary is bounded by the library's series count.
        private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> SeriesGates = new();

        private readonly ILibraryManager _libraryManager;
        private readonly ILocalizationManager _localization;
        private readonly ILogger _logger;

        private static HttpClient CreateHttpClient()
        {
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };
            var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(20)
            };
            client.DefaultRequestHeaders.Add("User-Agent", "Jellyfin-AnimeMultiSource-Plugin/1.0");
            return client;
        }

        public AnimeScheduleUpcomingEpisodeUpdater(ILibraryManager libraryManager, ILocalizationManager localization, ILogger logger)
        {
            _libraryManager = libraryManager;
            _localization = localization;
            _logger = logger;
        }

        public async Task RefreshSeriesAsync(Series series, CancellationToken cancellationToken = default)
        {
            var gate = SeriesGates.GetOrAdd(series.Id, _ => new SemaphoreSlim(1, 1));
            if (!await gate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            {
                _logger.LogDebug("AnimeSchedule: refresh already in progress for {Series}; skipping duplicate run", series.Name);
                return;
            }

            try
            {
                await RefreshSeriesCoreAsync(series, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }

        private async Task RefreshSeriesCoreAsync(Series series, CancellationToken cancellationToken)
        {
            var config = Plugin.GetConfigurationSafe(_logger);
            if (ItemExclusion.IsExcluded(series, config))
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(config.AnimeScheduleApiKey))
            {
                return;
            }

            if (series.ProviderIds == null ||
                !series.ProviderIds.TryGetValue(Constants.AniListProviderId, out var rootAniListIdRaw) ||
                !long.TryParse(rootAniListIdRaw, out var rootAniListId))
            {
                // Not a series this plugin mapped to AniList; nothing for us to add.
                return;
            }

            try
            {
                var httpClient = Http;
                var scheduleClient = new AnimeScheduleClient(httpClient, _logger, config.AnimeScheduleApiKey);
                var apiService = new ApiService(httpClient, _logger);

                var existingSeason = FindExistingCurrentSeason(series);

                // series.ProviderIds holds the ROOT AniList id (season 1's entry, used for the
                // Series-level metadata) - for multi-cour/multi-season anime that's a different
                // AniList entry than whatever is *currently* airing, and AnimeSchedule indexes each
                // cour separately just like AniList does. Prefer whichever season Jellyfin already
                // has folder evidence for (its own resolved AniList id, set by AnimeSeasonProvider),
                // falling back to root only when no season is foldered yet.
                var currentAniListId = rootAniListId;
                if (existingSeason?.ProviderIds != null &&
                    existingSeason.ProviderIds.TryGetValue(Constants.AniListProviderId, out var seasonAniListIdRaw) &&
                    long.TryParse(seasonAniListIdRaw, out var seasonAniListId))
                {
                    currentAniListId = seasonAniListId;
                }

                // Try the already-foldered/known season first, attaching straight to it rather than
                // parsing a season number from the route - some franchises air as ONE continuous
                // AniList entry with no season split at all (no "-2" suffix in the route) even
                // though Jellyfin/Sonarr's local folders split it into separate seasons by cour.
                // Trusting route-parsing here would misfile every such show's episodes back into
                // Season 1 forever. The folder Jellyfin already has is ground truth; only a
                // genuinely new, not-yet-foldered season (below) needs a guessed number at all.
                if (await TryApplyCandidateAsync(series, scheduleClient, config, currentAniListId, existingSeason, null, cancellationToken))
                {
                    return;
                }

                // Nothing upcoming for the current season - check whether AniList has confirmed a
                // season beyond it via a strict, direct SEQUEL relation only (never the fuzzy
                // side-story/alternative-format fallback GetSeasonByNumberAsync uses elsewhere for
                // resolving a season number Jellyfin already has folder evidence for - a loose match
                // here risks attaching an unrelated side-story/spin-off's own schedule to this show as
                // a fake next season, confirmed as the cause of wrong season numbers and duplicate TBA
                // entries for shows with such relations in 1.0.6.7). The underlying AniList data is
                // cached 30 days regardless of outcome, so repeatedly asking is cheap even for a
                // franchise on a multi-year hiatus between seasons (Devil Is a Part-Timer: 2013 ->
                // 2022). Deliberately not gated on Series.Status == Ended: that field is TVDB-sourced
                // and often wrong for anime (the reason this plugin exists in the first place), and
                // was itself observed causing a currently-airing show to be skipped entirely.
                var currentSeasonDetail = await apiService.GetAniListSeasonDetailAsync((int)currentAniListId, cancellationToken: cancellationToken);
                var confirmedNextAniListId = currentSeasonDetail?.SequelAniListId;

                if (confirmedNextAniListId.HasValue &&
                    await TryApplyCandidateAsync(series, scheduleClient, config, confirmedNextAniListId.Value, null, existingSeason?.IndexNumber ?? 1, cancellationToken))
                {
                    return;
                }

                _logger.LogInformation("AnimeSchedule: no upcoming timetable entries found for {Series} across all candidate AniList ids", series.Name);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "AnimeSchedule: failed to update upcoming episodes for {Series}", series.Name);
            }
        }

        // Resolves one AniList id to a route/timetable and, if it actually has upcoming entries,
        // applies them and returns true. Returns false (no side effects beyond the read-only
        // lookups) if this candidate has nothing upcoming, so the caller can move on to the next one.
        // knownSeason: pass the season Jellyfin already has folder evidence for to attach directly
        // to it (ground truth); pass null to derive the season number from AnimeSchedule's route
        // instead (only safe when there's no local evidence yet - see ChooseSeasonNumber).
        private async Task<bool> TryApplyCandidateAsync(
            Series series,
            AnimeScheduleClient scheduleClient,
            Configuration.PluginConfiguration config,
            long aniListId,
            Season? knownSeason,
            int? previousSeason,
            CancellationToken cancellationToken)
        {
            var route = await scheduleClient.GetRouteByAniListIdAsync(aniListId, cancellationToken);
            if (string.IsNullOrEmpty(route))
            {
                return false;
            }

            var entries = await GetUpcomingEntriesAsync(scheduleClient, route, config.AnimeScheduleMode, cancellationToken);
            if (entries.Count == 0)
            {
                return false;
            }

            // Also for a known season: one this updater created for a second cour carries that cour's AniList id.
            var placed = await GetFribbPlacementAsync(series, aniListId, cancellationToken);
            var season = knownSeason
                ?? await GetOrCreateSeasonAsync(series, ChooseSeasonNumber(route, placed?.TvdbSeason, previousSeason), aniListId);
            var shift = 0;
            if (placed?.TvdbEpisodeOffset > 0 && placed.TvdbSeason == season.IndexNumber && aniListId <= int.MaxValue)
            {
                var detail = await new ApiService(Http, _logger).GetAniListSeasonDetailAsync((int)aniListId, cancellationToken: cancellationToken);
                shift = ChooseEpisodeShift(entries.Select(e => e.EpisodeNumber!.Value).ToArray(), placed.TvdbEpisodeOffset, detail?.Episodes);
            }

            var now = DateTime.UtcNow;
            foreach (var entry in entries)
            {
                if (!entry.EpisodeNumber.HasValue || !entry.EpisodeDate.HasValue || entry.EpisodeDate.Value.UtcDateTime < now)
                {
                    continue;
                }

                await ApplyEpisodeAsync(season, entry.EpisodeNumber.Value + shift, entry.EpisodeDate.Value.UtcDateTime);
            }

            return true;
        }

        // AniList's SEQUEL relation chain counts a hop for every entry, including a "part 2" cour
        // split that doesn't get its own season number in real-world (TVDB/Sonarr/AnimeSchedule)
        // numbering - e.g. Re:Zero's chain is root -> 2nd Season -> 2nd Season Part 2 -> 3rd Season
        // -> 4th Season, five hops for what's actually 4 seasons, because "Part 2" doesn't increment
        // the season count. Counting hops (as GetSeasonByNumberAsync does, for resolving a season
        // number Jellyfin already has folder evidence for) gets this off by one from that point on.
        // AnimeSchedule's own route naming already encodes the real season number directly, so
        // deriving it from there instead sidesteps the hop-counting mismatch entirely. Route naming
        // isn't fully consistent across shows though - Re:Zero uses a bare "...-4", but "Trapped in
        // a Dating Sim" season 2 uses "...-2nd-season" - so both trailing styles are handled. A bare
        // number can also belong to the title ("mob-psycho-100", "kaiju-no-8"): it only counts when
        // it is the season after (or the same as) the one before it. Fribb's own season comes first.
        /// <summary>Pure: the season an AnimeSchedule entry belongs to.</summary>
        internal static int ChooseSeasonNumber(string route, int? fribbSeason, int? previousSeason)
        {
            if (fribbSeason > 0 && fribbSeason >= (previousSeason ?? 0))
            {
                return fribbSeason.Value;
            }

            var isPart = Regex.IsMatch(route, "-part-\\d+$", RegexOptions.IgnoreCase);
            var withoutPart = Regex.Replace(route, "-part-\\d+$", string.Empty, RegexOptions.IgnoreCase);
            var match = Regex.Match(withoutPart, "-(\\d{1,3})(st|nd|rd|th)?(-season)?$|-season-(\\d{1,3})$", RegexOptions.IgnoreCase);
            if (match.Success)
            {
                var number = int.Parse(match.Groups[1].Success ? match.Groups[1].Value : match.Groups[4].Value, CultureInfo.InvariantCulture);
                var named = match.Groups[2].Success || match.Groups[3].Success || match.Groups[4].Success;
                if (number > 0 && (named || (previousSeason is int before && (number == before || number == before + 1))))
                {
                    return number;
                }
            }

            // No usable number: the first season, or the one after the season before it ("Part 2" stays in the same one).
            return previousSeason is int previous ? (isPart ? previous : previous + 1) : 1;
        }

        /// <summary>
        /// Pure: what to add to a cour's episode numbers to get those of its season, when the cour starts after
        /// <paramref name="offset"/> episodes. One rule for the whole timetable, so that two episodes never get the same number:
        /// the numbers already count from the start of the season only when all are above the offset and one is more than the
        /// cour has episodes.
        /// </summary>
        internal static int ChooseEpisodeShift(IReadOnlyCollection<int> numbers, int offset, int? courEpisodes)
        {
            if (offset <= 0 || numbers.Count == 0)
            {
                return 0;
            }

            return numbers.Min() > offset && (courEpisodes == null || numbers.Max() > courEpisodes) ? 0 : offset;
        }

        // Fribb's row of the entry, when it files the entry under this series: its TVDB season and episode offset.
        private async Task<AnimeMapping?> GetFribbPlacementAsync(Series series, long aniListId, CancellationToken cancellationToken)
        {
            var mapper = new AnimeListMapper(Http, _logger);
            try
            {
                await mapper.LoadAnimeListsAsync(cancellationToken);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // The mapper logs the failure; an earlier set (if any) is still used.
            }

            var mapping = mapper.GetMappingByAniListId(aniListId);
            return mapping?.TvdbId is long tvdbId && tvdbId.ToString(CultureInfo.InvariantCulture) == series.GetProviderId(MetadataProvider.Tvdb) ? mapping : null;
        }

        // Combined = prefer the dub timetable entry per episode number; fall back to sub only
        // for episode numbers that have no dub entry yet.
        private static async Task<List<AnimeScheduleClient.TimetableEntry>> GetUpcomingEntriesAsync(
            AnimeScheduleClient client, string route, AnimeScheduleModeType mode, CancellationToken cancellationToken)
        {
            var now = DateTime.UtcNow;
            var weeks = Enumerable.Range(0, LookaheadWeeks)
                .Select(i => now.AddDays(7 * i))
                .Select(d => (Week: ISOWeek.GetWeekOfYear(d), Year: ISOWeek.GetYear(d)))
                .Distinct()
                .ToList();

            var byEpisodeNumber = new Dictionary<int, AnimeScheduleClient.TimetableEntry>();

            foreach (var (week, year) in weeks)
            {
                if (mode != AnimeScheduleModeType.Sub)
                {
                    var dubEntries = await client.GetTimetableAsync("dub", week, year, cancellationToken);
                    foreach (var entry in dubEntries.Where(x => x.EpisodeNumber.HasValue && string.Equals(x.Route, route, StringComparison.OrdinalIgnoreCase)))
                    {
                        byEpisodeNumber[entry.EpisodeNumber!.Value] = entry;
                    }
                }

                if (mode != AnimeScheduleModeType.Dub)
                {
                    var subEntries = await client.GetTimetableAsync("sub", week, year, cancellationToken);
                    foreach (var entry in subEntries.Where(x => x.EpisodeNumber.HasValue && string.Equals(x.Route, route, StringComparison.OrdinalIgnoreCase)))
                    {
                        if (mode == AnimeScheduleModeType.Sub || !byEpisodeNumber.ContainsKey(entry.EpisodeNumber!.Value))
                        {
                            byEpisodeNumber[entry.EpisodeNumber!.Value] = entry;
                        }
                    }
                }
            }

            return byEpisodeNumber.Values.ToList();
        }

        private static Season? FindExistingCurrentSeason(Series series)
        {
            return series.Children
                .OfType<Season>()
                .Where(s => (s.IndexNumber ?? 0) > 0)
                // Exclude a season this updater speculatively created itself (virtual, with no
                // AniList id resolved for it - see GetOrCreateSeasonAsync) from being treated as
                // "the current season" on a later run. A real, folder-backed season (IsVirtualItem
                // false) or one AnimeSeasonProvider has already resolved an AniList id for both
                // qualify. Without this, a single wrong guess compounds forever: the next run picks
                // the bogus season back up as "existing", computes the next guess relative to IT
                // instead of the real season, and creates a second, even-more-wrong one on top of it.
                .Where(s => !s.IsVirtualItem || (s.ProviderIds != null && s.ProviderIds.ContainsKey(Constants.AniListProviderId)))
                .OrderByDescending(s => s.IndexNumber)
                .FirstOrDefault();
        }

        // Sonarr (and similar tools) don't create a season folder until that season's first
        // episode has actually aired - meaning a brand-new/not-yet-aired show, or a newly-detected
        // next season, has no Season item in Jellyfin at all yet, which is exactly when "Upcoming"
        // is most useful. Create a virtual season in that case rather than giving up, mirroring
        // AddVirtualSeason from jellyfin-plugin-tvdb. Only called once we know there's an episode
        // to attach to it.
        private async Task<Season> GetOrCreateSeasonAsync(Series series, int seasonNumber, long aniListId)
        {
            var existing = series.Children.OfType<Season>().FirstOrDefault(s => s.IndexNumber == seasonNumber);
            if (existing != null)
            {
                return existing;
            }

            string seasonName;
            try
            {
                seasonName = string.Format(CultureInfo.InvariantCulture, _localization.GetLocalizedString("NameSeasonNumber"), seasonNumber);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to localize season name for {Series}; using English fallback", series.Name);
                seasonName = $"Season {seasonNumber}";
            }

            var season = new Season
            {
                Name = seasonName,
                IndexNumber = seasonNumber,
                Id = _libraryManager.GetNewItemId($"{series.Id}{seasonNumber}{seasonName}", typeof(Season)),
                IsVirtualItem = true,
                SeriesId = series.Id,
                SeriesName = series.Name,
                SeriesPresentationUniqueKey = series.GetPresentationUniqueKey()
            };
            // Tag it with the AniList id it was resolved from so a later run's
            // FindExistingCurrentSeason recognizes this as a real, confirmed season instead of
            // speculative guesswork - see the exclusion filter there.
            season.SetProviderId(Constants.AniListProviderId, aniListId.ToString());

            series.AddChild(season);
            await season.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None);

            _logger.LogInformation("AnimeSchedule: created virtual Season {SeasonNumber} for {Series} (no season folder exists yet)", seasonNumber, series.Name);
            return season;
        }

        private async Task ApplyEpisodeAsync(Season season, int episodeNumber, DateTime premiereDateUtc)
        {
            // season.Children is only a snapshot of whatever was already loaded onto this in-memory
            // object graph and isn't reliably populated with existing episodes; GetEpisodes() is a
            // real query (the same one jellyfin-plugin-tvdb uses for this exact lookup). Using
            // .Children here was creating a second, duplicate "TBA" virtual episode right next to a
            // real, already-named one whenever .Children came back empty.
            var existing = season.GetEpisodes().OfType<Episode>()
                // With "display specials within seasons" on, a special with the same number is in this list too.
                .FirstOrDefault(e => e.IndexNumber == episodeNumber && (e.ParentIndexNumber == null || e.ParentIndexNumber == season.IndexNumber));
            if (existing != null)
            {
                if (!existing.IsVirtualItem || existing.PremiereDate == premiereDateUtc)
                {
                    return;
                }

                existing.PremiereDate = premiereDateUtc;
                await existing.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None);
                _logger.LogInformation(
                    "AnimeSchedule: updated upcoming episode {Series} S{Season}E{Episode} to air {Date}",
                    season.Series?.Name, season.IndexNumber, episodeNumber, premiereDateUtc);
                return;
            }

            var seriesId = season.SeriesId;
            var episode = new Episode
            {
                // AnimeSchedule's timetable is a scheduling calendar, not an episode database - it
                // has no per-episode titles, so we don't guess one; matches how streaming services
                // themselves label an unreleased episode before its title is announced.
                Name = "TBA",
                IndexNumber = episodeNumber,
                ParentIndexNumber = season.IndexNumber,
                // A new BaseItem needs an explicit, deterministic Id before it can be persisted -
                // AddChild alone only updates the in-memory children list. Mirrors the seed string
                // jellyfin-plugin-tvdb's own AddVirtualEpisode uses.
                Id = _libraryManager.GetNewItemId($"{seriesId}{season.IndexNumber}Episode {episodeNumber}", typeof(Episode)),
                IsVirtualItem = true,
                SeasonId = season.Id,
                SeriesId = seriesId,
                SeriesName = season.Series?.Name,
                SeasonName = season.Name,
                SeriesPresentationUniqueKey = season.SeriesPresentationUniqueKey,
                PremiereDate = premiereDateUtc,
                DateLastSaved = DateTime.UtcNow
            };
            episode.PresentationUniqueKey = episode.GetPresentationUniqueKey();

            season.AddChild(episode);
            // AddChild only updates the in-memory tree; a direct repository save is what actually
            // persists it. Deliberately NOT QueueRefresh here (what jellyfin-plugin-tvdb uses for
            // its own new episodes): that queues the full normal metadata-provider pipeline for the
            // item, including TvdbEpisodeProvider - which then immediately overwrites the PremiereDate
            // we just set with TVDB's own (frequently wrong for anime, which is the whole reason this
            // plugin exists). UpdateToRepositoryAsync saves without re-triggering that pipeline.
            await episode.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None);

            _logger.LogInformation(
                "AnimeSchedule: added upcoming episode for {Series} S{Season}E{Episode} airing {Date}",
                season.Series?.Name, season.IndexNumber, episodeNumber, premiereDateUtc);
        }
    }
}
