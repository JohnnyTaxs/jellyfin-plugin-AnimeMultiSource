using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.AnimeMultiSource.Providers
{
    public class FanartTvResponse
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("thetvdb_id")]
        public string? TvdbId { get; set; }

        [JsonPropertyName("tvposter")]
        public List<FanartImage> TvPosters { get; set => field = value ?? new(); } = new();

        [JsonPropertyName("clearart")]
        public List<FanartImage> ClearArt { get; set => field = value ?? new(); } = new();

        [JsonPropertyName("showbackground")]
        public List<FanartImage> ShowBackgrounds { get; set => field = value ?? new(); } = new();

        [JsonPropertyName("tvbanner")]
        public List<FanartImage> TvBanners { get; set => field = value ?? new(); } = new();

        [JsonPropertyName("hdtvlogo")]
        public List<FanartImage> HdTvLogos { get; set => field = value ?? new(); } = new();

        [JsonPropertyName("clearlogo")]
        public List<FanartImage> ClearLogos { get; set => field = value ?? new(); } = new();

        [JsonPropertyName("tvthumb")]
        public List<FanartImage> TvThumbs { get; set => field = value ?? new(); } = new();

        [JsonPropertyName("seasonposter")]
        public List<FanartSeasonImage> SeasonPosters { get; set => field = value ?? new(); } = new();

        [JsonPropertyName("seasonbanner")]
        public List<FanartSeasonImage> SeasonBanners { get; set => field = value ?? new(); } = new();

        [JsonPropertyName("seasonthumb")]
        public List<FanartSeasonImage> SeasonThumbs { get; set => field = value ?? new(); } = new();
    }

    public class FanartMovieResponse
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("tmdb_id")]
        public string? TmdbId { get; set; }

        [JsonPropertyName("imdb_id")]
        public string? ImdbId { get; set; }

        [JsonPropertyName("movieposter")]
        public List<FanartImage> MoviePosters { get; set => field = value ?? new(); } = new();

        [JsonPropertyName("moviebackground")]
        public List<FanartImage> MovieBackgrounds { get; set => field = value ?? new(); } = new();

        [JsonPropertyName("hdmovielogo")]
        public List<FanartImage> HdMovieLogos { get; set => field = value ?? new(); } = new();

        [JsonPropertyName("movielogo")]
        public List<FanartImage> MovieLogos { get; set => field = value ?? new(); } = new();

        [JsonPropertyName("hdmovieclearart")]
        public List<FanartImage> HdMovieClearArt { get; set => field = value ?? new(); } = new();

        [JsonPropertyName("movieart")]
        public List<FanartImage> MovieArt { get; set => field = value ?? new(); } = new();

        [JsonPropertyName("moviebanner")]
        public List<FanartImage> MovieBanners { get; set => field = value ?? new(); } = new();

        [JsonPropertyName("moviethumb")]
        public List<FanartImage> MovieThumbs { get; set => field = value ?? new(); } = new();

        [JsonPropertyName("moviedisc")]
        public List<FanartImage> MovieDiscs { get; set => field = value ?? new(); } = new();
    }

    public class FanartImage
    {
        [JsonPropertyName("url")]
        public string? Url { get; set; }

        [JsonPropertyName("lang")]
        public string? Language { get; set; }
    }

    public class FanartSeasonImage : FanartImage
    {
        [JsonPropertyName("season")]
        public string? Season { get; set; }
    }
}
