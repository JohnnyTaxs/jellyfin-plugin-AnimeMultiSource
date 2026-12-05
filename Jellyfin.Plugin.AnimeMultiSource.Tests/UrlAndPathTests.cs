using Jellyfin.Plugin.AnimeMultiSource.Configuration;
using Jellyfin.Plugin.AnimeMultiSource.Providers;
using MediaBrowser.Model.Providers;
using Xunit;

namespace Jellyfin.Plugin.AnimeMultiSource.Tests
{
    public class ImageUrlValidatorTests
    {
        [Theory]
        [InlineData("https://s4.anilist.co/file/anilistcdn/media/anime/cover/large/bx21.jpg")]
        [InlineData("https://cdn.myanimelist.net/images/anime/1/1.jpg")]
        [InlineData("https://media.kitsu.app/anime/poster_images/1/large.jpg")]
        [InlineData("https://artworks.thetvdb.com/banners/posters/81797-1.jpg")]
        [InlineData("https://image.tmdb.org/t/p/original/x.jpg")]
        [InlineData("https://assets.fanart.tv/fanart/tv/81797/x.png")]
        [InlineData("https://ANILIST.CO/x.jpg")]
        public void KnownImageHostsOverHttpsAreAllowed(string url)
        {
            Assert.True(ImageUrlValidator.IsAllowed(url));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("not a url")]
        [InlineData("/relative/path.jpg")]
        [InlineData("http://s4.anilist.co/x.jpg")]
        [InlineData("ftp://anilist.co/x.jpg")]
        [InlineData("https://example.com/x.jpg")]
        [InlineData("https://evilanilist.co/x.jpg")]
        [InlineData("https://anilist.co.evil.com/x.jpg")]
        [InlineData("https://localhost/x.jpg")]
        [InlineData("https://127.0.0.1/x.jpg")]
        [InlineData("https://192.168.1.10/x.jpg")]
        [InlineData("https://10.0.0.1/x.jpg")]
        [InlineData("https://[::1]/x.jpg")]
        public void OtherUrlsAreRejected(string? url)
        {
            Assert.False(ImageUrlValidator.IsAllowed(url));
        }

        [Fact]
        public void FilterKeepsOnlyAllowedImages()
        {
            var images = new[]
            {
                new RemoteImageInfo { Url = "https://image.tmdb.org/a.jpg" },
                new RemoteImageInfo { Url = "http://image.tmdb.org/b.jpg" },
                new RemoteImageInfo { Url = "https://example.com/c.jpg" }
            };

            var kept = Assert.Single(ImageUrlValidator.Filter(images));
            Assert.Equal("https://image.tmdb.org/a.jpg", kept.Url);
        }
    }

    public class TvdbImageUrlTests
    {
        [Theory]
        // Not covered: a root-relative "/banners/..." path. On Linux and macOS Uri.TryCreate reads it as an absolute
        // file:// URI, so NormalizeImageUrl returns null there instead of an artworks.thetvdb.com URL.
        [InlineData("banners/posters/1.jpg", "https://artworks.thetvdb.com/banners/posters/1.jpg")]
        [InlineData("//artworks.thetvdb.com/x.jpg", "https://artworks.thetvdb.com/x.jpg")]
        [InlineData("https://artworks.thetvdb.com/x.jpg", "https://artworks.thetvdb.com/x.jpg")]
        [InlineData("http://artworks.thetvdb.com/x.jpg", null)]
        [InlineData("https://example.com/x.jpg", null)]
        [InlineData("  ", null)]
        public void RelativePathsAreResolvedAndOnlyAllowedUrlsReturned(string image, string? expected)
        {
            Assert.Equal(expected, TvdbApiClient.NormalizeImageUrl(image));
        }
    }

    public class ItemExclusionTests
    {
        private static PluginConfiguration Config(string excluded) => new() { ExcludedPaths = excluded };

        [Theory]
        [InlineData("/media/anime/Show", "/media/anime/Show")]
        [InlineData("/media/anime/Show/Season 1", "/media/anime/Show")]
        [InlineData("/media/anime/Show", "/media/other\n/media/anime/Show/\n")]
        [InlineData("D:\\Anime\\Show\\Season 1", "D:/Anime/Show")]
        [InlineData("d:/anime/show", "D:\\Anime\\Show")]
        public void PathsUnderAnExcludedFolderAreExcluded(string path, string excluded)
        {
            Assert.True(ItemExclusion.IsExcluded(path, Config(excluded)));
        }

        [Theory]
        [InlineData("/media/anime/Show 2", "/media/anime/Show")]
        [InlineData("/media/anime", "/media/anime/Show")]
        [InlineData("/media/anime/Show", "")]
        [InlineData("", "/media/anime/Show")]
        public void OtherPathsAreNotExcluded(string path, string excluded)
        {
            Assert.False(ItemExclusion.IsExcluded(path, Config(excluded)));
        }
    }
}
