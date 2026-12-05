using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using Jellyfin.Plugin.AnimeMultiSource.Providers;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.AnimeMultiSource.Tests
{
    /// <summary>Fribb's anime-lists records, parsed one by one (AnimeListMapper.ParseMappings).</summary>
    public class FribbMappingParserTests
    {
        internal static List<AnimeMapping> Parse(string json)
        {
            // The HttpClient is never used: ParseMappings only reads the string it is given.
            using var httpClient = new HttpClient();
            var mapper = new AnimeListMapper(httpClient, NullLogger.Instance);
            return mapper.ParseMappings(json, "test");
        }

        [Fact]
        public void MalformedRecordIsSkippedAndTheOthersAreKept()
        {
            var mappings = Parse("""
                [
                  { "anilist_id": 1, "tvdb_id": 100 },
                  { "anilist_id": { "not": "a number" }, "tvdb_id": 101 },
                  "not an object",
                  { "anilist_id": 3, "tvdb_id": 102 }
                ]
                """);

            Assert.Equal(new long?[] { 1, 3 }, mappings.ConvertAll(m => m.anilist_id));
        }

        [Fact]
        public void RootThatIsNotAnArrayIsRejected()
        {
            Assert.Throws<JsonException>(() => Parse("""{ "anilist_id": 1 }"""));
        }

        [Fact]
        public void NumericStringsAndLegacyTvdbKeyAreRead()
        {
            var mapping = Assert.Single(Parse("""
                [ { "anilist_id": "21", "mal_id": "21", "kitsu_id": "12", "thetvdb_id": "81797", "imdb_id": ["tt0388629"] } ]
                """));

            Assert.Equal(21, mapping.anilist_id);
            Assert.Equal(21, mapping.mal_id);
            Assert.Equal(12, mapping.kitsu_id);
            Assert.Equal(81797, mapping.TvdbId);
            Assert.Equal(new[] { "tt0388629" }, mapping.imdb_id);
        }

        [Fact]
        public void CurrentTvdbKeyWinsOverLegacyKey()
        {
            var mapping = Assert.Single(Parse("""[ { "anilist_id": 1, "tvdb_id": 2, "thetvdb_id": 3 } ]"""));

            Assert.Equal(2, mapping.TvdbId);
        }

        [Theory]
        [InlineData("123", 123L)]
        [InlineData("\"456\"", 456L)]
        [InlineData("[789, 1]", 789L)]
        [InlineData("{ \"movie\": [372058] }", 372058L)]
        [InlineData("{ \"tv\": 1429 }", 1429L)]
        [InlineData("{ \"tv\": [1429], \"movie\": [5] }", 1429L)]
        [InlineData("{ \"tv\": [], \"movie\": 7 }", 7L)]
        [InlineData("\"abc\"", null)]
        [InlineData("{ \"tv\": [] }", null)]
        [InlineData("null", null)]
        public void TmdbIdFormsAreRead(string tmdbJson, long? expected)
        {
            var mapping = Assert.Single(Parse($$"""[ { "anilist_id": 1, "themoviedb_id": {{tmdbJson}} } ]"""));

            // Read after ParseMappings disposed its JsonDocument: the element must have been cloned.
            Assert.Equal(expected, mapping.PreferredTmdbId);
        }

        [Fact]
        public void MissingTmdbIdIsNull()
        {
            var mapping = Assert.Single(Parse("""[ { "anilist_id": 1 } ]"""));

            Assert.Null(mapping.PreferredTmdbId);
        }

        [Theory]
        [InlineData("{ \"tvdb\": 2, \"tmdb\": 1 }", 2)]
        [InlineData("{ \"tvdb\": \"3\" }", 3)]
        [InlineData("{ \"tmdb\": 2 }", null)]
        [InlineData("[2]", null)]
        public void TvdbSeasonIsReadFromTheSeasonObject(string seasonJson, int? expected)
        {
            var mapping = Assert.Single(Parse($$"""[ { "anilist_id": 1, "season": {{seasonJson}} } ]"""));

            Assert.Equal(expected, mapping.TvdbSeason);
        }

        [Fact]
        public void EpisodeOffsetDefaultsToZero()
        {
            var mappings = Parse("""
                [
                  { "anilist_id": 1, "season": { "tvdb": 1 } },
                  { "anilist_id": 2, "season": { "tvdb": 1 }, "episode_offset": { "tvdb": 12 } }
                ]
                """);

            Assert.Equal(0, mappings[0].TvdbEpisodeOffset);
            Assert.Equal(12, mappings[1].TvdbEpisodeOffset);
        }
    }
}
