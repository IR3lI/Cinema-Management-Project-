using CineManagement.Common;
using Xunit;

namespace CineManagement.Tests;

public class YouTubeHelperTests
{
    [Theory]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ", "https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ?rel=0")]
    [InlineData("https://youtube.com/watch?v=dQw4w9WgXcQ&t=30s", "https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ?rel=0")]
    [InlineData("https://m.youtube.com/watch?v=dQw4w9WgXcQ", "https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ?rel=0")]
    [InlineData("https://youtu.be/dQw4w9WgXcQ", "https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ?rel=0")]
    [InlineData("https://youtu.be/dQw4w9WgXcQ?si=abc123", "https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ?rel=0")]
    [InlineData("https://www.youtube.com/embed/dQw4w9WgXcQ", "https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ?rel=0")]
    [InlineData("https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ", "https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ?rel=0")]
    [InlineData("https://www.youtube.com/shorts/dQw4w9WgXcQ", "https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ?rel=0")]
    [InlineData("https://www.youtube.com/live/dQw4w9WgXcQ", "https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ?rel=0")]
    [InlineData("  https://www.youtube.com/watch?v=2GXHMS2DBzE  ", "https://www.youtube-nocookie.com/embed/2GXHMS2DBzE?rel=0")]
    public void GetEmbedUrl_ValidYouTubeUrls_ReturnsNoCookieEmbedUrl(string inputUrl, string expectedEmbedUrl)
    {
        var result = YouTubeHelper.GetEmbedUrl(inputUrl);
        Assert.Equal(expectedEmbedUrl, result);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-url")]
    [InlineData("javascript:alert(1)")]
    [InlineData("https://evil.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://youtube.com.evil.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/watch?v=short")]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ!")]
    [InlineData("ftp://www.youtube.com/watch?v=dQw4w9WgXcQ")]
    public void GetEmbedUrl_InvalidOrUntrustedUrls_ReturnsNull(string? inputUrl)
    {
        var result = YouTubeHelper.GetEmbedUrl(inputUrl);
        Assert.Null(result);
    }

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ", true)]
    [InlineData("http://vimeo.com/123456", true)]
    [InlineData("  https://example.com/trailer.mp4  ", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("data:text/html,<script>alert(1)</script>", false)]
    [InlineData("ftp://example.com/video.mp4", false)]
    [InlineData("/relative/path", false)]
    public void IsSafeHttpUrl_ValidatesHttpAndHttpsSchemesOnly(string? inputUrl, bool expected)
    {
        Assert.Equal(expected, YouTubeHelper.IsSafeHttpUrl(inputUrl));
    }

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ", "https://i.ytimg.com/vi/dQw4w9WgXcQ/hqdefault.jpg")]
    [InlineData("https://youtu.be/2GXHMS2DBzE", "https://i.ytimg.com/vi/2GXHMS2DBzE/hqdefault.jpg")]
    [InlineData("https://evil.com/watch?v=dQw4w9WgXcQ", null)]
    public void GetThumbnailUrl_ReturnsThumbnailForValidYouTubeUrls(string inputUrl, string? expectedThumbnailUrl)
    {
        Assert.Equal(expectedThumbnailUrl, YouTubeHelper.GetThumbnailUrl(inputUrl));
    }
}
