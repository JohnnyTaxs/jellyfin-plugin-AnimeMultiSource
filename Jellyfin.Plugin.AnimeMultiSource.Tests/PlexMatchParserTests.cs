using Jellyfin.Plugin.AnimeMultiSource.Providers;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.AnimeMultiSource.Tests
{
    public class PlexMatchParserTests
    {
        private static PlexMatchData Parse(string content) => new PlexMatchParser(NullLogger.Instance).ParsePlexMatch(content);

        [Fact]
        public void IdHintsAreRead()
        {
            var data = Parse("title: Frieren\r\nyear: 2023\r\nanilistid: 154587\r\nmalid: 52991\r\ntmdbid: 209867\r\ntvdbid: 424536\r\nimdbid: tt22248376\r\n");

            Assert.Equal("Frieren", data.Title);
            Assert.Equal(2023, data.Year);
            Assert.Equal(154587, data.AniListId);
            Assert.Equal(52991, data.MalId);
            Assert.Equal(209867, data.TmdbId);
            Assert.Equal("424536", data.TvdbId);
            Assert.Equal("tt22248376", data.ImdbId);
        }

        [Fact]
        public void KeysAreCaseInsensitiveAndAliasesAccepted()
        {
            var data = Parse("Show: Mushishi\nTheMovieDbId: 1234\nAniListID: 457");

            Assert.Equal("Mushishi", data.Title);
            Assert.Equal(1234, data.TmdbId);
            Assert.Equal(457, data.AniListId);
        }

        [Theory]
        [InlineData("guid: anilist://21", 21L, null, null, "")]
        [InlineData("guid: mal://5114", null, 5114L, null, "")]
        [InlineData("guid: tmdb://37854?lang=en", null, null, 37854L, "")]
        [InlineData("guid: com.plexapp.agents.thetvdb://81797/", null, null, null, "81797")]
        [InlineData("guid: tvdb://81797#x", null, null, null, "81797")]
        public void GuidHintsAreRead(string line, long? aniList, long? mal, long? tmdb, string tvdb)
        {
            var data = Parse(line);

            Assert.Equal(aniList, data.AniListId);
            Assert.Equal(mal, data.MalId);
            Assert.Equal(tmdb, data.TmdbId);
            Assert.Equal(tvdb, data.TvdbId);
        }

        [Fact]
        public void InvalidValuesAndUnknownLinesAreIgnored()
        {
            var data = Parse("anilistid: abc\nmalid:\nnonsense line\nyear: soon\nguid: anilist://\nunknown: 1");

            Assert.Null(data.AniListId);
            Assert.Null(data.MalId);
            Assert.Null(data.Year);
            Assert.Equal(string.Empty, data.Title);
        }
    }
}
