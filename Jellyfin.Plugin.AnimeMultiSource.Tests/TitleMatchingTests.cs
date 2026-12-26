using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AnimeMultiSource.Providers;
using Xunit;

namespace Jellyfin.Plugin.AnimeMultiSource.Tests
{
    public class TitleMatchingTests
    {
        [Fact]
        public void Tokens_IgnoreAccentsPunctuationYearAndStopWords()
        {
            Assert.Equal(new[] { "pokemon", "first" }, TitleMatcher.Tokens("Pokémon: The First Movie (1998)"));
            Assert.Empty(TitleMatcher.Tokens(null));
        }

        [Fact]
        public void Series_TheExactTitleWinsOverASpinOff()
        {
            var decision = SeriesMatcher.Choose("Blue Lock", 2022, new[]
            {
                Entry(2, "Blue Lock Side Story", "TV", 2022),
                Entry(1, "Blue Lock", "TV", 2022)
            });

            Assert.True(decision.Accepted);
            Assert.Equal(1, decision.Best!.Candidate.AniListId);
        }

        [Fact]
        public void Series_TwoExactTitlesAreRefused_UntilTheYearDecides()
        {
            var entries = new[] { Entry(1, "Haruhi", "TV", 2006), Entry(2, "Haruhi", "TV", 2009) };

            Assert.False(SeriesMatcher.Choose("Haruhi", null, entries).Accepted);
            Assert.Equal(2, SeriesMatcher.TiedLeaders(SeriesMatcher.Rank("Haruhi", null, entries)).Count);
            var byYear = SeriesMatcher.Choose("Haruhi", 2009, entries);
            Assert.True(byYear.Accepted);
            Assert.Equal(2, byYear.Best!.Candidate.AniListId);
        }

        [Fact]
        public void Series_ALaterSeasonIsNeverTheRoot()
        {
            Assert.False(SeriesMatcher.Choose("Show", null, new[] { Entry(1, "Show 2nd Season", "TV", 2020) }).Accepted);
            Assert.True(SeriesMatcher.Choose("Show 2nd Season", null, new[] { Entry(1, "Show 2nd Season", "TV", 2020) }).Accepted);
        }

        [Fact]
        public void Movie_TheFilmWinsOverItsRecapAndClip()
        {
            var decision = MovieMatcher.Choose("Your Name", 2016, new[]
            {
                Entry(1, "Your Name Manner Movie", "MOVIE", 2016),
                Entry(2, "Your Name", "MUSIC", 2016),
                Entry(3, "Your Name", "MOVIE", 2016)
            });

            Assert.True(decision.Accepted);
            Assert.Equal(3, decision.Best!.Candidate.AniListId);
        }

        [Fact]
        public void Movie_AnotherTitleOrNoAnimeIdIsRefused()
        {
            Assert.False(MovieMatcher.Choose("Your Name", 2016, new[] { Entry(1, "Weathering With You", "MOVIE", 2019) }).Accepted);
            Assert.False(MovieMatcher.Choose("Your Name", 2016, new[] { new AnimeCandidate { Title = "Your Name", Type = "MOVIE", Year = 2016 } }).Accepted);
        }

        [Theory]
        [InlineData("https://artworks.thetvdb.com/b.jpg", HttpStatusCode.OK, 2)]
        [InlineData("/b.jpg", HttpStatusCode.OK, 2)]
        [InlineData("https://example.com/b.jpg", HttpStatusCode.BadRequest, 1)]
        [InlineData("http://127.0.0.1/b.jpg", HttpStatusCode.BadRequest, 1)]
        [InlineData("https://artworks.thetvdb.com/a.jpg", HttpStatusCode.BadRequest, 6)]
        public async Task ImageRedirects_StayOnAllowedHosts(string location, HttpStatusCode expected, int requests)
        {
            var seen = new List<string>();
            using var client = new HttpClient(new FakeHandler(request =>
            {
                seen.Add(request.RequestUri!.AbsolutePath);
                if (request.RequestUri.AbsolutePath == "/b.jpg")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }

                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
                return redirect;
            }));

            using var response = await ImageHttpClient.GetAsync(client, "https://artworks.thetvdb.com/a.jpg", null, CancellationToken.None);

            Assert.Equal(expected, response.StatusCode);
            Assert.Equal(requests, seen.Count);
        }

        [Fact]
        public async Task ImageTimeout_IsAnAnswer_ButTheCallersCancellationIsNot()
        {
            using var client = new HttpClient(new FakeHandler(_ => throw new TaskCanceledException()));
            const string url = "https://artworks.thetvdb.com/a.jpg";

            using var response = await ImageHttpClient.GetAsync(client, url, null, CancellationToken.None);
            Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ImageHttpClient.GetAsync(client, url, null, new CancellationToken(true)));
        }

        [Fact]
        public void EpisodeText_FallsBackPerField()
        {
            Assert.Equal("English", TvdbEpisodeProvider.FirstText(string.Empty, " ", "English", "Base"));
            Assert.Null(TvdbEpisodeProvider.FirstText(null, string.Empty));
        }

        private static AnimeCandidate Entry(long id, string title, string type, int year) =>
            new() { AniListId = id, Title = title, Type = type, Year = year };
    }
}
