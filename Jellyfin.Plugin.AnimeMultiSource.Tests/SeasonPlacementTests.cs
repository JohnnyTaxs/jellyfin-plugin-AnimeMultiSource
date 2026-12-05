using System.Collections.Generic;
using Jellyfin.Plugin.AnimeMultiSource.Providers;
using Xunit;

namespace Jellyfin.Plugin.AnimeMultiSource.Tests
{
    /// <summary>
    /// Placing a season from Fribb's rows of one TVDB series (AnimeListMapper.SelectSeasonMapping) and turning the row into
    /// a season entry (SeasonEntryResolver.FromMapping / FromFranchise).
    /// </summary>
    public class SeasonPlacementTests
    {
        // One TVDB series (Mushoku Tensei, 371310 here): season 2 is split by AniList into two entries.
        private const string SeriesRows = """
            [
              { "anilist_id": 108465, "mal_id": 39535, "kitsu_id": 42323, "tvdb_id": 371310, "season": { "tvdb": 1 }, "episode_offset": { "tvdb": 0 } },
              { "anilist_id": 127720, "mal_id": 45576, "tvdb_id": 371310, "season": { "tvdb": 1 }, "episode_offset": { "tvdb": 11 } },
              { "anilist_id": 166873, "mal_id": 55888, "tvdb_id": 371310, "season": { "tvdb": 2 }, "episode_offset": { "tvdb": 12 } },
              { "anilist_id": 146065, "mal_id": 51179, "tvdb_id": 371310, "season": { "tvdb": 2 } },
              { "anilist_id": 99999, "tvdb_id": 371310, "season": { "tvdb": 0 } }
            ]
            """;

        private static List<AnimeMapping> Rows() => FribbMappingParserTests.Parse(SeriesRows);

        [Fact]
        public void SeasonOneIsTheRowWithTheSmallestOffset()
        {
            var mapping = AnimeListMapper.SelectSeasonMapping(Rows(), 1, 108465);

            Assert.Equal(108465, mapping?.anilist_id);
        }

        [Fact]
        public void SplitSeasonIsOwnedByItsFirstPartEvenWhenListedLater()
        {
            // The row without episode_offset starts the season (offset 0); Part 2 starts after episode 12.
            var mapping = AnimeListMapper.SelectSeasonMapping(Rows(), 2, 108465);

            Assert.Equal(146065, mapping?.anilist_id);
        }

        [Fact]
        public void EqualOffsetsFallBackToTheLowestAniListId()
        {
            var rows = FribbMappingParserTests.Parse("""
                [
                  { "anilist_id": 30, "tvdb_id": 1, "season": { "tvdb": 1 } },
                  { "anilist_id": 20, "tvdb_id": 1, "season": { "tvdb": 1 } }
                ]
                """);

            Assert.Equal(20, AnimeListMapper.SelectSeasonMapping(rows, 1, 30)?.anilist_id);
        }

        [Fact]
        public void RowsThatDoNotIncludeTheSeriesAniListIdPlaceNothing()
        {
            // A .plexmatch AniList id that Fribb files under another TVDB series must not borrow this layout.
            Assert.Null(AnimeListMapper.SelectSeasonMapping(Rows(), 2, 5114));
        }

        [Fact]
        public void SeriesAniListIdMayBeAnyRowNotOnlySeasonOne()
        {
            Assert.Equal(146065, AnimeListMapper.SelectSeasonMapping(Rows(), 2, 166873)?.anilist_id);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(-1)]
        public void SpecialsAreNeverPlaced(int seasonNumber)
        {
            Assert.Null(AnimeListMapper.SelectSeasonMapping(Rows(), seasonNumber, 108465));
        }

        [Fact]
        public void UnknownSeasonOrSeriesIdPlacesNothing()
        {
            Assert.Null(AnimeListMapper.SelectSeasonMapping(Rows(), 3, 108465));
            Assert.Null(AnimeListMapper.SelectSeasonMapping(Rows(), 1, 0));
        }

        [Fact]
        public void RowsWithoutAniListIdAreIgnored()
        {
            var rows = FribbMappingParserTests.Parse("""
                [
                  { "mal_id": 1, "tvdb_id": 1, "season": { "tvdb": 1 } },
                  { "anilist_id": 50, "tvdb_id": 1, "season": { "tvdb": 1 }, "episode_offset": { "tvdb": 5 } }
                ]
                """);

            Assert.Equal(50, AnimeListMapper.SelectSeasonMapping(rows, 1, 50)?.anilist_id);
        }

        [Fact]
        public void MappingRowBecomesAnOwnedEntryFromTheMapping()
        {
            var entry = SeasonEntryResolver.FromMapping(AnimeListMapper.SelectSeasonMapping(Rows(), 1, 108465));

            Assert.NotNull(entry);
            Assert.Equal(108465, entry.AniListId);
            Assert.Equal(39535, entry.MalId);
            Assert.Equal(42323, entry.KitsuId);
            Assert.True(entry.OwnsEntry);
            Assert.True(entry.FromMapping);
            Assert.False(entry.FromApi);
        }

        [Fact]
        public void NoRowOrRowWithoutAniListIdGivesNoEntry()
        {
            Assert.Null(SeasonEntryResolver.FromMapping(null));
            Assert.Null(SeasonEntryResolver.FromMapping(new AnimeMapping { mal_id = 1 }));
        }

        private static ApiFranchise SplitFranchise()
        {
            // One long entry split across seasons 1-3 (Hunter x Hunter), and a movie mapped into season 1.
            var franchise = new ApiFranchise();
            for (var number = 1; number <= 3; number++)
            {
                var season = new ApiSeason { Number = number, Inferred = true };
                if (number == 1)
                {
                    season.Entries.Add(new AnimeCandidate { AniListId = 1, Type = "MOVIE" });
                }

                season.Entries.Add(new AnimeCandidate { AniListId = 11061, MalId = 11061, Type = "TV" });
                franchise.Seasons.Add(season);
            }

            return franchise;
        }

        [Fact]
        public void SplitFranchiseSeasonOwnsItsEntryOnlyWhenFirst()
        {
            var first = SeasonEntryResolver.FromFranchise(SplitFranchise(), 1);
            var second = SeasonEntryResolver.FromFranchise(SplitFranchise(), 2);

            Assert.Equal(11061, first?.AniListId);
            Assert.True(first?.OwnsEntry);
            Assert.True(first?.Inferred);
            Assert.True(first?.FromApi);
            Assert.Equal(11061, second?.AniListId);
            Assert.False(second?.OwnsEntry);
        }

        [Fact]
        public void FranchiseWithoutTheSeasonGivesNoEntry()
        {
            Assert.Null(SeasonEntryResolver.FromFranchise(SplitFranchise(), 4));
            Assert.Null(SeasonEntryResolver.FromFranchise(null, 1));
        }
    }
}
