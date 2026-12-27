using System.Net.Http;
using Jellyfin.Plugin.AnimeMultiSource.Providers;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.AnimeMultiSource.Tests
{
    public class DescriptionTextTests
    {
        [Fact]
        public void BreaksBecomeNewlinesTagsAreRemovedAndEntitiesDecoded()
        {
            var text = DescriptionText.StripHtml("<i>Fullmetal</i> Alchemist<br>Edward &amp; Alphonse<BR />&quot;Equivalent exchange&quot;");

            Assert.Equal("Fullmetal Alchemist\nEdward & Alphonse\n\"Equivalent exchange\"", text);
        }

        [Fact]
        public void ResultIsTrimmed()
        {
            Assert.Equal("Text", DescriptionText.StripHtml("  <p>Text</p><br>  "));
        }

        [Fact]
        public void NullPassesThrough()
        {
            Assert.Null(DescriptionText.StripHtmlOrNull(null));
            Assert.Equal("a", DescriptionText.StripHtmlOrNull("<b>a</b>"));
        }
    }

    public class SeasonNumberParserTests
    {
        [Theory]
        [InlineData("Season 1", 1)]
        [InlineData("Saison 2", 2)]
        [InlineData("Staffel 03", 3)]
        [InlineData("Temporada 4", 4)]
        [InlineData("Stagione 5", 5)]
        [InlineData("Sezon 6", 6)]
        [InlineData("S07", 7)]
        [InlineData("season10", 10)]
        [InlineData("Specials", 0)]
        [InlineData(" specials ", 0)]
        public void LocalizedSeasonFoldersAreNumbered(string name, int expected)
        {
            Assert.Equal(expected, SeasonNumberParser.TryParse(name));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("Extras")]
        [InlineData("Seasons")]
        public void OtherNamesHaveNoNumber(string? name)
        {
            Assert.Null(SeasonNumberParser.TryParse(name));
        }
    }

    public class MalCreditTests
    {
        [Theory]
        [InlineData("A tale begins.\n\n[Written by MAL Rewrite]", "A tale begins.")]
        [InlineData("A tale begins.\r\n[written by MAL rewrite] \n", "A tale begins.")]
        [InlineData("A tale begins.\n\n(Source: ANN)", "A tale begins.\n\n(Source: ANN)")]
        [InlineData("[Written by MAL Rewrite] is a credit.", "[Written by MAL Rewrite] is a credit.")]
        [InlineData("[Written by MAL Rewrite]", null)]
        [InlineData("", null)]
        [InlineData(null, null)]
        public void OnlyTheClosingCreditIsRemoved(string? synopsis, string? expected)
        {
            Assert.Equal(expected, DescriptionText.StripMalCredit(synopsis));
        }
    }

    public class JikanDurationTests
    {
        [Theory]
        [InlineData("24 min per ep", "24")]
        [InlineData("1 hr 46 min", "106")]
        [InlineData("2 hr", "120")]
        [InlineData("23 min", "23")]
        [InlineData("Unknown", null)]
        [InlineData("", null)]
        [InlineData(null, null)]
        public void DurationIsReadInMinutes(string? duration, string? expected)
        {
            // The constructor only stores the client; ParseJikanDuration makes no request.
            using var httpClient = new HttpClient();
            var service = new ApiService(httpClient, NullLogger.Instance);

            Assert.Equal(expected, service.ParseJikanDuration(duration));
        }
    }

    public class KitsuAgeRatingTests
    {
        [Theory]
        [InlineData("G", null, "G - All Ages")]
        [InlineData("PG", "Children", "PG - Children")]
        [InlineData("PG", "Teens 13 or older", "PG-13 - Teens 13 or older")]
        [InlineData("pg", null, "PG-13 - Teens 13 or older")]
        [InlineData("R", "Violence, Profanity", "R - 17+ (violence & profanity)")]
        [InlineData("R", "Violence, Nudity", "R+ - Mild Nudity")]
        [InlineData("R18", null, "Rx - Hentai")]
        [InlineData(null, null, null)]
        [InlineData("X", null, null)]
        public void KitsuRatingUsesJikanWording(string? rating, string? guide, string? expected)
        {
            Assert.Equal(expected, KitsuAgeRating.ToJikanStyle(rating, guide));
        }
    }
}
