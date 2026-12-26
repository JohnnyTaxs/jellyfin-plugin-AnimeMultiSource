using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AnimeMultiSource.Providers;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.AnimeMultiSource.Tests
{
    // A small Fribb list served by a handler; the mapper keeps it in static fields, so it is loaded once for these tests.
    public sealed class FribbFixture : IAsyncLifetime
    {
        internal AnimeListMapper Mapper { get; } = new(new HttpClient(new FakeHandler(request =>
            request.RequestUri!.AbsoluteUri == Constants.FribbAnimeListsUrl
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Json()) }
                : new HttpResponseMessage(HttpStatusCode.NotFound))), NullLogger.Instance);

        public Task InitializeAsync() => Mapper.LoadAnimeListsAsync();

        public Task DisposeAsync() => Task.CompletedTask;

        private static string Json()
        {
            var rows = new List<string>
            {
                """{"type":"TV","anilist_id":10,"mal_id":110,"kitsu_id":210,"tvdb_id":1000,"imdb_id":["tt1000"],"themoviedb_id":{"tv":5000},"season":{"tvdb":1}}""",
                """{"type":"TV","anilist_id":11,"mal_id":111,"tvdb_id":1000,"themoviedb_id":{"tv":5000},"season":{"tvdb":2}}""",
                """{"type":"TV","anilist_id":20,"mal_id":120,"tvdb_id":2000,"imdb_id":["tt2000"],"themoviedb_id":{"tv":6000},"season":{"tvdb":1}}""",
                """{"type":"MOVIE","anilist_id":30,"mal_id":130,"anidb_id":330}""",
                """{"type":"MOVIE","anilist_id":40,"mal_id":140,"anidb_id":340}""",
                """{"type":"MOVIE","anilist_id":40,"mal_id":141,"anidb_id":341}"""
            };
            rows.AddRange(Enumerable.Range(100_000, 1000).Select(id => $$"""{"anilist_id":{{id}}}"""));
            return "[" + string.Join(',', rows) + "]";
        }
    }

    public class IdentificationTests : IClassFixture<FribbFixture>
    {
        private readonly AnimeListMapper _mapper;

        public IdentificationTests(FribbFixture fixture)
        {
            _mapper = fixture.Mapper;
        }

        [Theory]
        [InlineData("anilistid: 20\nmalid: 110\ntmdbid: 5000\ntvdbid: 1000", 20L)]
        [InlineData("malid: 120\ntmdbid: 5000\ntvdbid: 1000\nimdbid: tt1000", 20L)]
        [InlineData("tmdbid: 6000\ntvdbid: 1000\nimdbid: tt1000", 20L)]
        [InlineData("tmdbid: 5000\ntvdbid: 1000", 10L)]
        [InlineData("tmdbid: 999999\ntvdbid: 1000", 10L)]
        [InlineData("tvdbid: 1000\nimdbid: tt2000", 10L)]
        [InlineData("imdbid: tt2000", 20L)]
        [InlineData("anilistid: 987654321\ntvdbid: 1000", 987654321L)]
        [InlineData("tvdbid: 442363", 152184L)]
        [InlineData("title: Unknown", null)]
        public void PlexMatchPrecedence(string plexMatch, long? expected)
        {
            var data = new PlexMatchParser(NullLogger.Instance).ParsePlexMatch(plexMatch);

            Assert.Equal(expected, _mapper.FindByPlexMatch(data)?.anilist_id);
        }

        [Theory]
        [InlineData("AniList", "20", 20L)]
        [InlineData("Tvdb", "2000", 20L)]
        [InlineData("tvdb", "2000", 20L)]
        [InlineData("Imdb", "tt1000", 10L)]
        [InlineData("Tvdb", "77", null)]
        public void SeriesIsFoundByAnyStoredId(string provider, string value, long? expected)
        {
            var key = provider == "AniList" ? Constants.AniListProviderId : provider;

            Assert.Equal(expected, _mapper.FindByProviderIds(new Dictionary<string, string> { [key] = value })?.anilist_id);
        }

        [Fact]
        public void StoredIds_AnUnknownOneDoesNotStopTheSearch()
        {
            var ids = new Dictionary<string, string> { [Constants.MalProviderId] = "987654", ["Tvdb"] = "2000" };

            Assert.Equal(20, _mapper.FindByProviderIds(ids)?.anilist_id);
        }

        [Theory]
        [InlineData(20L, null, 10L, true)] // names the entry itself
        [InlineData(null, "2000", 10L, true)] // another series than the stored one
        [InlineData(null, "1000", 11L, false)] // same series: the stored entry is more precise
        [InlineData(null, "2000", 987654321L, false)] // stored entry unknown to Fribb: nothing shows it is wrong
        public void PlexMatch_ReplacesTheStoredEntry_OnlyWhenItSaysMore(long? aniList, string? tvdb, long stored, bool expected)
        {
            var data = new PlexMatchData { AniListId = aniList, TvdbId = tvdb ?? string.Empty };

            Assert.Equal(expected, AnimeSeasonProvider.OverridesStored(data, _mapper.FindByPlexMatch(data)!, _mapper.GetMappingByAniListId(stored)));
        }

        [Theory]
        [InlineData("tmdbid: 6000\ntvdbid: 1000\nimdbid: tt1000", "2000", "tt2000")] // tmdbid names another show
        [InlineData("tmdbid: 6000\nimdbid: tt1000", "2000", "tt2000")]
        [InlineData("tmdbid: 6000", "2000", "tt2000")]
        [InlineData("tmdbid: 6000\ntvdbid: 2000\nimdbid: tt1000", "2000", "tt2000")]
        [InlineData("tmdbid: 5000\ntvdbid: 1000", "1000", "tt1000")]
        [InlineData("tmdbid: 999999\ntvdbid: 1000", "1000", "tt1000")]
        [InlineData("anilistid: 20\ntvdbid: 1000\nimdbid: tt1000", "1000", "tt1000")] // the files' numbering stays theirs
        [InlineData("anilistid: 20", "2000", "tt2000")]
        [InlineData("tvdbid: 77", "77", null)]
        public void SeriesIds_FollowTheTmdbId(string plexMatch, string? tvdb, string? imdb)
        {
            var data = new PlexMatchParser(NullLogger.Instance).ParsePlexMatch(plexMatch);

            Assert.Equal((tvdb, imdb), AnimeListMapper.ChooseSeriesIds(data, _mapper.FindByPlexMatch(data)));
        }

        [Theory]
        [InlineData(6000L, 987654321L, true)] // stored entry unknown to Fribb
        [InlineData(6000L, 10L, true)]
        [InlineData(5000L, 11L, false)]
        public void PlexMatchTmdbId_WinsOverAStoredEntryOfAnotherShow(long tmdb, long stored, bool expected)
        {
            var data = new PlexMatchData { TmdbId = tmdb };

            Assert.Equal(expected, AnimeSeasonProvider.OverridesStored(data, _mapper.FindByPlexMatch(data)!, _mapper.GetMappingByAniListId(stored)));
        }

        [Theory]
        [InlineData(new[] { 1, 2 }, 0, 12, 0)]
        [InlineData(new[] { 1, 2 }, 12, 12, 12)]
        [InlineData(new[] { 12, 13 }, 12, 13, 12)]
        [InlineData(new[] { 13 }, 12, 13, 12)] // the last of a second cour of 13
        [InlineData(new[] { 13, 14 }, 12, 13, 0)]
        [InlineData(new[] { 13 }, 12, 12, 0)]
        [InlineData(new[] { 13 }, 12, null, 0)]
        [InlineData(new[] { 3 }, 12, null, 12)]
        public void UpcomingEpisodesOfASecondCour(int[] numbers, int offset, int? courEpisodes, int expected)
        {
            Assert.Equal(expected, AnimeScheduleUpcomingEpisodeUpdater.ChooseEpisodeShift(numbers, offset, courEpisodes));
        }

        [Fact]
        public async Task TvdbAnswerWithoutAList_IsNotCached()
        {
            var id = Random.Shared.Next(1_000_000_000, int.MaxValue);
            var requests = 0;
            var tvdb = new TvdbApiClient(new HttpClient(new FakeHandler(request =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/login", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"data\":{\"token\":\"t\"}}") };
                }

                requests++;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(requests == 1 ? "{\"data\":{}}" : "{\"data\":{\"episodes\":[{\"id\":1}]}}")
                };
            })), NullLogger.Instance, "key");

            Assert.Empty(await tvdb.GetEpisodesForSeriesAsync(id, CancellationToken.None));
            Assert.Single(await tvdb.GetEpisodesForSeriesAsync(id, CancellationToken.None));
            Assert.Single(await tvdb.GetEpisodesForSeriesAsync(id, CancellationToken.None));
            Assert.Equal(2, requests);
        }

        [Theory]
        [InlineData(30L, null, 330L)]
        [InlineData(null, 130L, 330L)]
        [InlineData(40L, null, null)] // two films under one AniList entry
        [InlineData(40L, 141L, 341L)]
        [InlineData(30L, 140L, null)] // the ids are of different films
        public void Film_IsFoundOnlyWhenUnambiguous(long? aniList, long? mal, long? expectedAniDb)
        {
            Assert.Equal(expectedAniDb, _mapper.FindFilm(aniList, mal)?.anidb_id);
        }

        [Fact]
        public void EqualOffsets_PreferTheTvEntry()
        {
            var rows = new[]
            {
                Row(1, "OVA"),
                Row(2, "TV"),
                Row(3, "MOVIE")
            };

            Assert.Equal(2, AnimeListMapper.SelectSeasonMapping(rows, 2, 1)?.anilist_id);

            static AnimeMapping Row(long id, string type) =>
                JsonSerializer.Deserialize<AnimeMapping>($$$"""{"type":"{{{type}}}","anilist_id":{{{id}}},"season":{"tvdb":2}}""")!;
        }

        [Theory]
        [InlineData(999, 0, false)]
        [InlineData(1000, 0, true)]
        [InlineData(1500, 3001, false)]
        [InlineData(1501, 3001, true)]
        public void DownloadGuard(int usable, int previous, bool expected)
        {
            Assert.Equal(expected, AnimeListMapper.IsCompleteDownload(usable, previous));
        }

        [Fact]
        public void DownloadGuard_CountsOnlyRowsWithAnAnimeId()
        {
            var rows = new[] { new AnimeMapping { tvdb_id = 1 }, new AnimeMapping { mal_id = 1 }, new AnimeMapping { anilist_id = 1 } };

            Assert.Equal(2, AnimeListMapper.CountUsable(rows));
        }

        [Theory]
        [InlineData("mob-psycho-100", null, null, 1)]
        [InlineData("mob-psycho-100", null, 1, 2)]
        [InlineData("kaiju-no-8", null, 1, 2)]
        [InlineData("re-zero-4", null, 3, 4)]
        [InlineData("show-2nd-season", null, null, 2)]
        [InlineData("show-season-3", null, null, 3)]
        [InlineData("show-3-part-2", null, 3, 3)]
        [InlineData("show-part-2", null, 1, 1)]
        [InlineData("show", 5, 2, 5)]
        [InlineData("show-3", 1, 2, 3)]
        public void UpcomingSeasonNumber(string route, int? fribb, int? previous, int expected)
        {
            Assert.Equal(expected, AnimeScheduleUpcomingEpisodeUpdater.ChooseSeasonNumber(route, fribb, previous));
        }

        [Theory]
        [InlineData("TV", 12, true)]
        [InlineData("TV_SHORT", 12, true)]
        [InlineData("ONA", 12, true)]
        [InlineData("ONA", 1, false)]
        [InlineData("MOVIE", 1, false)]
        [InlineData("OVA", 2, false)]
        public void OnlyAnEpisodicEntryIsASeason(string format, int episodes, bool expected)
        {
            Assert.Equal(expected, ApiService.IsSeasonCandidate(new ApiService.AniListSeasonDetail { AniListId = 1, Format = format, Episodes = episodes }));
        }

        [Fact]
        public async Task SequelChain_GoesThroughAFilm_NotIntoASideStory()
        {
            var first = Random.Shared.Next(1_000_000_000, 2_000_000_000);
            var requested = new List<int>();
            var api = new ApiService(new HttpClient(new FakeHandler(request =>
            {
                using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().Result);
                var id = body.RootElement.GetProperty("variables").GetProperty("id").GetInt32();
                requested.Add(id);
                var (format, edges) = (id - first) switch
                {
                    0 => ("TV", Edge("SIDE_STORY", first + 9, "TV") + "," + Edge("SEQUEL", first + 1, "MOVIE")),
                    1 => ("MOVIE", Edge("SEQUEL", first + 2, "TV")),
                    _ => ("TV", string.Empty)
                };
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$$"""{"data":{"Media":{"id":{{{id}}},"type":"ANIME","format":"{{{format}}}","duration":24,"episodes":1,"relations":{"edges":[{{{edges}}}]} } } }""")
                };
            })), NullLogger.Instance);

            Assert.Equal(first + 2, (await api.GetSeasonByNumberAsync(first, 2))?.AniListId);
            Assert.DoesNotContain(first + 9, requested);
            Assert.Null(await api.GetSeasonByNumberAsync(first, 0));

            // From the cache the second time.
            var count = requested.Count;
            await api.GetSeasonByNumberAsync(first, 2);
            Assert.Equal(count, requested.Count);

            static string Edge(string relation, int id, string format) =>
                $$$"""{"relationType":"{{{relation}}}","node":{"id":{{{id}}},"type":"ANIME","format":"{{{format}}}"}}""";
        }
    }

    internal sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _send;

        public FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> send)
        {
            _send = send;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(_send(request));
    }
}
