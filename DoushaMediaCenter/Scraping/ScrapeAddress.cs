using System.Text.RegularExpressions;

namespace DoushaMediaCenter.Scraping;

/// <summary>Web addresses of works, given in place of their ids.</summary>
public static partial class ScrapeAddress
{
    [GeneratedRegex(@"^/(movie|tv)/\d", RegexOptions.IgnoreCase)]
    private static partial Regex TmdbPath();

    [GeneratedRegex(@"[?&/]c?id=([^/&#]+)")]
    private static partial Regex DmmId();

    /// <summary>The address in the text, also without "https://"; null for an id.</summary>
    public static Uri? Parse(string? text)
    {
        text = text?.Trim() ?? "";
        if (!text.Contains("://"))
        {
            // "www.site.com/x": a host with a dot before the first slash.
            var slash = text.IndexOf('/');
            if (slash <= 0 || !text[..slash].Contains('.'))
                return null;
            text = "https://" + text;
        }
        return Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.Host.Contains('.') ? uri : null;
    }

    /// <summary>Which of the provider keys the address belongs to; null for an id or an address of another site.</summary>
    public static string? FindProvider(string? text, IEnumerable<string> keys)
    {
        if (Parse(text) is not { } uri)
            return null;
        if (IsHost(uri, "themoviedb.org"))
        {
            var match = TmdbPath().Match(uri.AbsolutePath);
            if (!match.Success)
                return null;
            var key = match.Groups[1].Value.Equals("tv", StringComparison.OrdinalIgnoreCase) ? "TmdbSeries" : "TmdbMovie";
            return keys.Contains(key) ? key : null;
        }
        return keys.FirstOrDefault(k => MetaTubeSites.Find(k) is { } site && IsHost(uri, site.Host));
    }

    /// <summary>The id in a FANZA address (video.dmm.co.jp is unknown to the server's lookup by address); null otherwise.</summary>
    internal static string? FanzaId(Uri uri) =>
        IsHost(uri, "dmm.co.jp") && DmmId().Match(uri.PathAndQuery) is { Success: true } m ? Uri.UnescapeDataString(m.Groups[1].Value) : null;

    /// <summary>The address with the host spelled as the server knows it ("javbus.com" is "www.javbus.com").</summary>
    internal static string ForServer(Uri uri)
    {
        var site = MetaTubeSites.All.FirstOrDefault(s => Bare(s.Host) == Bare(uri.Host));
        return site == null ? uri.AbsoluteUri : new UriBuilder(uri) { Host = site.Host }.Uri.AbsoluteUri;
    }

    private static string Bare(string host) => host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..].ToLowerInvariant() : host.ToLowerInvariant();

    private static bool IsHost(Uri uri, string host) =>
        Bare(uri.Host) == Bare(host) || uri.Host.EndsWith("." + Bare(host), StringComparison.OrdinalIgnoreCase);
}
