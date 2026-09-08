using System.Text.RegularExpressions;

namespace CineManagement.Common;

public static partial class YouTubeHelper
{
    private static readonly HashSet<string> AllowedHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "youtube.com",
        "www.youtube.com",
        "m.youtube.com",
        "youtu.be",
        "youtube-nocookie.com",
        "www.youtube-nocookie.com"
    };

    [GeneratedRegex("^[a-zA-Z0-9_-]{11}$", RegexOptions.Compiled)]
    private static partial Regex VideoIdRegex();

    public static bool IsSafeHttpUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return false;

        return string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
    }

    public static string? GetEmbedUrl(string? url)
    {
        var videoId = ExtractVideoId(url);
        return videoId is null ? null : $"https://www.youtube-nocookie.com/embed/{videoId}?rel=0";
    }

    public static string? GetThumbnailUrl(string? url)
    {
        var videoId = ExtractVideoId(url);
        return videoId is null ? null : $"https://i.ytimg.com/vi/{videoId}/hqdefault.jpg";
    }

    public static string? ExtractVideoId(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return null;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!AllowedHosts.Contains(uri.Host))
            return null;

        var segments = uri.AbsolutePath
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        string? candidate = null;

        if (string.Equals(uri.Host, "youtu.be", StringComparison.OrdinalIgnoreCase))
        {
            if (segments.Length >= 1)
                candidate = segments[0];
        }
        else if (segments.Length >= 1 && string.Equals(segments[0], "watch", StringComparison.OrdinalIgnoreCase))
        {
            candidate = GetQueryParam(uri.Query, "v");
        }
        else if (segments.Length >= 2 && (
            string.Equals(segments[0], "embed", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(segments[0], "shorts", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(segments[0], "live", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(segments[0], "v", StringComparison.OrdinalIgnoreCase)))
        {
            candidate = segments[1];
        }

        return candidate != null && VideoIdRegex().IsMatch(candidate) ? candidate : null;
    }

    private static string? GetQueryParam(string query, string key)
    {
        if (string.IsNullOrEmpty(query))
            return null;

        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = pair.Split('=', 2);
            if (kv.Length == 2 && string.Equals(Uri.UnescapeDataString(kv[0]), key, StringComparison.Ordinal))
            {
                return Uri.UnescapeDataString(kv[1]);
            }
        }

        return null;
    }
}
