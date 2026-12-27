using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AnimeMultiSource.Providers;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.AnimeMultiSource.Tests
{
    // No network: every HttpClient here answers from a handler. ApiService keeps static caches (also on disk), so each test
    // uses a random id.
    public class ProviderFailureTests
    {
        private static int NewId() => Random.Shared.Next(1_000_000_000, int.MaxValue);

        [Fact]
        public async Task UserAgent_DoesNotGrow_OnASharedClient()
        {
            var userAgent = string.Empty;
            var client = new HttpClient(new Handler((request, _) =>
            {
                userAgent = request.Headers.UserAgent.ToString();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }));

            for (var i = 0; i < 50; i++)
            {
                _ = new ApiService(client, NullLogger.Instance);
            }

            using var response = await client.GetAsync("http://test.invalid/");
            Assert.Equal("Jellyfin-AnimeMultiSource-Plugin/1.0", userAgent);
        }

        [Fact]
        public async Task Root_IsNotCached_WhenAniListFails()
        {
            var requests = 0;
            var api = new ApiService(new HttpClient(new Handler((_, _) =>
            {
                requests++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            })), NullLogger.Instance);
            var id = NewId();

            Assert.Equal(id, await api.GetRootAniListIdAsync(id));
            Assert.Equal(id, await api.GetRootAniListIdAsync(id));
            Assert.Equal(2, requests);
        }

        [Fact]
        public async Task SeasonDetail_IsNull_OnATimeoutThatIsNotTheCallers()
        {
            var api = new ApiService(new HttpClient(new Handler((_, _) => throw new TaskCanceledException())), NullLogger.Instance);

            Assert.Null(await api.GetAniListSeasonDetailAsync(NewId()));
        }

        [Fact]
        public async Task SeasonDetail_Throws_WhenTheCallerCancels()
        {
            using var cancelled = new CancellationTokenSource();
            var api = new ApiService(new HttpClient(new Handler((_, token) =>
            {
                cancelled.Cancel();
                throw new TaskCanceledException();
            })), NullLogger.Instance);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => api.GetAniListSeasonDetailAsync(NewId(), cancellationToken: cancelled.Token));
        }

        [Fact]
        public async Task AniDb_IsNotAskedAgain_AfterAnUnusableAnswer()
        {
            var requests = 0;
            var api = new ApiService(new HttpClient(new Handler((_, _) =>
            {
                requests++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<error>Anime not found</error>") });
            })), NullLogger.Instance);
            var id = NewId();

            Assert.Empty(await api.GetAniDbTagsAsync(id, "client", "1"));
            Assert.Empty(await api.GetAniDbTagsAsync(id, "client", "1"));
            Assert.Equal(1, requests);
        }

        [Fact]
        public async Task AniDb_CountsACancelledRequestAsAnAccess()
        {
            var requests = 0;
            using var cancelled = new CancellationTokenSource();
            var api = new ApiService(new HttpClient(new Handler((_, _) =>
            {
                requests++;
                cancelled.Cancel();
                throw new TaskCanceledException();
            })), NullLogger.Instance);
            var id = NewId();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => api.GetAniDbTagsAsync(id, "client", "1", cancellationToken: cancelled.Token));
            Assert.Empty(await api.GetAniDbTagsAsync(id, "client", "1"));
            Assert.Equal(1, requests);
        }

        [Fact]
        public async Task Mal_WaitsAsLongAsAsked_AndDoesNotRepeatARefusal()
        {
            var id = NewId();
            var times = new List<DateTimeOffset>();
            var statuses = new Queue<HttpStatusCode>(new[] { HttpStatusCode.TooManyRequests, HttpStatusCode.OK, HttpStatusCode.Forbidden, HttpStatusCode.OK });
            var api = new ApiService(new HttpClient(new Handler((request, _) =>
            {
                Assert.Equal($"https://api.tenrai.org/v1/anime/{id}", request.RequestUri!.AbsoluteUri);
                times.Add(DateTimeOffset.UtcNow);
                var response = new HttpResponseMessage(statuses.Dequeue()) { Content = new StringContent("{\"data\":{\"title\":\"A\",\"score\":null,\"genres\":[]}}") };
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(3));
                }

                return Task.FromResult(response);
            })), NullLogger.Instance);

            Assert.Equal("A", (await api.GetJikanAnimeAsync(id))?.Title);
            Assert.True(times[1] - times[0] >= TimeSpan.FromSeconds(3));
            Assert.Null(await api.GetJikanAnimeAsync(id));
            Assert.Equal(3, times.Count);

            // The good answer also clears the failure, which is shared by every test.
            Assert.NotNull(await api.GetJikanAnimeAsync(id));
        }

        [Fact]
        public async Task Mal_ARequestAlreadyQueued_WaitsToo()
        {
            var times = new List<DateTimeOffset>();
            var release = new TaskCompletionSource();
            var api = new ApiService(new HttpClient(new Handler(async (_, _) =>
            {
                times.Add(DateTimeOffset.UtcNow);
                var response = new HttpResponseMessage(times.Count == 1 ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK) { Content = new StringContent("{\"data\":{}}") };
                if (times.Count == 1)
                {
                    await release.Task;
                    response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(3));
                }

                return response;
            })), NullLogger.Instance);

            // The first lookup holds the gate until it is released, so the second is in the queue when the 429 arrives.
            var lookups = new[] { api.GetJikanAnimeAsync(NewId()), api.GetJikanAnimeAsync(NewId()) };
            release.SetResult();
            var answers = await Task.WhenAll(lookups);

            Assert.All(answers, Assert.NotNull);
            Assert.Equal(3, times.Count);
            Assert.True(times[1] - times[0] >= TimeSpan.FromSeconds(3));
        }

        [Fact]
        public void MalPeople_AreTheJapaneseCast_WrittenLikeAniLists()
        {
            const string json = """
                {"data":[
                  {"character":{"name":"Makise, Kurisu"},"voice_actors":[
                    {"language":"Japanese","person":{"name":"Imai, Asami","images":{"jpg":{"image_url":"https://cdn.myanimelist.net/a.jpg"}}}},
                    {"language":"English","person":{"name":"Rial, Trina"}}]},
                  {"character":{"name":"Fern"},"role":"Main","favorites":null,"voice_actors":[{"language":"Japanese","person":{"name":"Nobody"}}]},
                  {"character":{"name":"Extra"},"voice_actors":[]}]}
                """;
            var people = ApiService.ParseJikanPeople(System.Text.Json.JsonSerializer.Deserialize<JikanCharactersResponse>(json)!.Data);

            Assert.Equal(new[] { "Nobody as Voice - Fern", "Asami Imai as Voice - Kurisu Makise" }, people.Select(p => $"{p.Name} as {p.Role}").ToArray());
            Assert.Equal("https://cdn.myanimelist.net/a.jpg", people[1].ImageUrl);
        }

        [Theory]
        [InlineData(8.31, 79, 8.31)]
        [InlineData(null, 79, 7.9)]
        [InlineData(null, null, null)]
        public void Score_IsMals_AniListsOnlyWithoutOne(double? mal, int? aniList, double? expected)
        {
            var loader = new EntryDetailsLoader(new ApiService(new HttpClient(), NullLogger.Instance), NullLogger.Instance);

            var details = loader.Build(new JikanAnime { Score = mal }, new AniListMedia { AverageScore = aniList }, null, new Configuration.PluginConfiguration());

            Assert.Equal(expected, details.CommunityRating);
        }

        [Fact]
        public void FanartNullLists_BecomeEmpty()
        {
            var answer = System.Text.Json.JsonSerializer.Deserialize<FanartTvResponse>("{\"hdtvlogo\":null}");

            Assert.Empty(answer!.HdTvLogos);
        }

        [Fact]
        public void SpinOff_IsAnotherSeries_OnlyWhenBothTvdbIdsAreKnown()
        {
            var boruto = new AnimeMapping { anilist_id = 97938, tvdb_id = 321285 };
            var naruto = new AnimeMapping { anilist_id = 20, tvdb_id = 78857 };

            Assert.True(AnimeListMapper.AreInDifferentSeries(boruto, naruto));
            Assert.False(AnimeListMapper.AreInDifferentSeries(naruto, naruto));
            Assert.False(AnimeListMapper.AreInDifferentSeries(boruto, new AnimeMapping()));
            Assert.False(AnimeListMapper.AreInDifferentSeries(boruto, null));
        }

        [Fact]
        public void TmdbSeriesIds_NeverContainAMovieId()
        {
            var mappings = new AnimeListMapper(new HttpClient(), NullLogger.Instance).ParseMappings(
                """[{"themoviedb_id":{"movie":[1]}},{"themoviedb_id":{"tv":2}},{"type":"MOVIE","themoviedb_id":3},{"type":"TV","themoviedb_id":4},{}]""", "test");

            Assert.Equal(new long[] { 2, 4 }, mappings.SelectMany(m => m.TmdbSeriesIds).ToArray());
        }

        [Theory]
        [InlineData(8, null, "7d")]
        [InlineData(8, 1, null)]
        [InlineData(8, 20, null)]
        [InlineData(8, 200, "7d")]
        [InlineData(91, null, "3mo")]
        [InlineData(30, null, null)]
        public void TagRefreshStage_RunsAgainForALaterSeason(int daysSinceAdded, int? daysSinceRun, string? expected)
        {
            var now = new DateTime(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);
            var done = daysSinceRun is int days ? new[] { "7d@" + now.AddDays(-days).ToString("O") } : Array.Empty<string>();

            Assert.Equal(expected, AnimeTagRefreshTask.ChooseStage(now.AddDays(-daysSinceAdded), now, done));
        }

        private sealed class Handler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _send;

            public Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
            {
                _send = send;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => _send(request, cancellationToken);
        }
    }
}
