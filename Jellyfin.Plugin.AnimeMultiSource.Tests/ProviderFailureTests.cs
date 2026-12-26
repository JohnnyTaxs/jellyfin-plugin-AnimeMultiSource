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
        public async Task JikanStills_ReadPagesOnlyUntilTheEpisodeIsFound()
        {
            var pages = new List<string>();
            var client = new HttpClient(new Handler((request, _) =>
            {
                var page = int.Parse(request.RequestUri!.Query.Split('=')[1], System.Globalization.CultureInfo.InvariantCulture);
                pages.Add(request.RequestUri.Query);
                var json = "{\"pagination\":{\"has_next_page\":" + (page < 3 ? "true" : "false") + "},\"data\":[{\"episode\":\"Episode " + page
                    + "\",\"images\":{\"jpg\":{\"image_url\":\"https://cdn.myanimelist.net/" + page + ".jpg\"}}}]}";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
            }));
            var id = NewId();
            Task<string?> Still(int episode) => JikanEpisodeImageLookup.GetImageUrlAsync(client, NullLogger.Instance, id, episode, CancellationToken.None);

            Assert.Equal("https://cdn.myanimelist.net/2.jpg", await Still(2));
            Assert.Equal("https://cdn.myanimelist.net/1.jpg", await Still(1));
            Assert.Equal(2, pages.Count);
            Assert.Null(await Still(9));
            Assert.Null(await Still(8));
            Assert.Equal(new[] { "?page=1", "?page=2", "?page=3" }, pages.ToArray());
        }

        [Fact]
        public async Task JikanStills_OfAnotherAnime_DoNotWaitForASlowOne()
        {
            var slowId = NewId();
            var release = new TaskCompletionSource();
            var client = new HttpClient(new Handler(async (request, _) =>
            {
                if (request.RequestUri!.AbsolutePath.Contains("/" + slowId + "/", StringComparison.Ordinal))
                {
                    await release.Task;
                }

                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"data\":[]}") };
            }));

            var slow = JikanEpisodeImageLookup.GetImageUrlAsync(client, NullLogger.Instance, slowId, 1, CancellationToken.None);
            Assert.Null(await JikanEpisodeImageLookup.GetImageUrlAsync(client, NullLogger.Instance, NewId(), 1, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.False(slow.IsCompleted);
            release.SetResult();
            Assert.Null(await slow);
        }

        [Fact]
        public void FanartNullLists_BecomeEmpty()
        {
            var answer = System.Text.Json.JsonSerializer.Deserialize<FanartTvResponse>("{\"hdtvlogo\":null}");

            Assert.Empty(answer!.HdTvLogos);
        }

        [Fact]
        public void JikanPage_KeepsOnlyLabelledEpisodesWithAnAllowedImage()
        {
            const string json = """
                {"pagination":{"has_next_page":true},"data":[
                  {"mal_id":900,"episode":"Episode 2","images":{"jpg":{"image_url":"https://cdn.myanimelist.net/2.jpg"}}},
                  {"mal_id":3,"episode":"Special","images":{"jpg":{"image_url":"https://cdn.myanimelist.net/3.jpg"}}},
                  {"mal_id":4,"episode":"Episode 4","images":{"jpg":{"image_url":"https://example.com/4.jpg"}}},
                  {"mal_id":5,"episode":"Episode 5","images":{"jpg":{"image_url":null}}}]}
                """;
            var images = new Dictionary<int, string>();

            Assert.True(JikanEpisodeImageLookup.ReadPage(json, images));
            Assert.Equal(new[] { 2 }, images.Keys.ToArray());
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
