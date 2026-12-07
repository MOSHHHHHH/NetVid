using System.Net;
using System.Text.RegularExpressions;

namespace NetVid;

public sealed record Result(Uri Url, string Title, string Description)
{
    public override string ToString() => string.IsNullOrWhiteSpace(Description) ? Title : $"{Title} — {Description}";
}

public static class Search
{
    public static Uri? Link(string? value)
    {
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length > 0) return null;
        if (uri.Host == "youtu.be" && Regex.IsMatch(uri.AbsolutePath, @"^/[\w-]+$")) return uri;
        if (uri.Host is not ("youtube.com" or "www.youtube.com" or "m.youtube.com")) return null;
        return uri.AbsolutePath is "/watch" or "/playlist" ||
            Regex.IsMatch(uri.AbsolutePath, @"^/(?:@[^/]+|(?:shorts|live|channel|c|user)/[\w-]+)(?:/(?:videos|shorts|streams|playlists))?/?$")
            ? uri : null;
    }

    public static Uri Google(string query, int offset = 0) =>
        new($"https://www.google.com/search?q={Uri.EscapeDataString(query + " site:youtube.com")}&hl=he&num=20&start={offset}");

    public static async Task<IReadOnlyList<Result>> Find(HttpClient client, string query, int offset, CancellationToken token)
    {
        using var response = await client.GetAsync(Google(query, offset), token);
        if (response.RequestMessage?.RequestUri?.AbsolutePath.StartsWith("/sorry") == true)
            throw new InvalidDataException();
        response.EnsureSuccessStatusCode();
        return Parse(await response.Content.ReadAsStringAsync(token));
    }

    public static IReadOnlyList<Result> Parse(string html)
    {
        if (Regex.IsMatch(html, @"recaptcha|id=[""']captcha|/sorry/index", RegexOptions.IgnoreCase))
            throw new InvalidDataException();
        var results = new Dictionary<string, Result>(StringComparer.Ordinal);
        foreach (Match anchor in Regex.Matches(html, @"<a\b[^>]*\bhref\s*=\s*(?:""([^""]+)""|'([^']+)')[^>]*>(.*?)</a>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(3)))
        {
            var target = WebUtility.HtmlDecode(anchor.Groups[1].Success ? anchor.Groups[1].Value : anchor.Groups[2].Value);
            if (target.StartsWith("/url?"))
            {
                var redirect = Regex.Match(target, @"[?&](?:q|url)=([^&]+)");
                if (redirect.Success) target = Uri.UnescapeDataString(redirect.Groups[1].Value);
            }
            var url = Link(target);
            var heading = Regex.Match(anchor.Groups[3].Value, @"<h3\b[^>]*>(.*?)</h3>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            if (url is null || !heading.Success) continue;
            var title = Plain(heading.Groups[1].Value);
            var following = html.AsSpan(anchor.Index + anchor.Length);
            var snippet = Regex.Match(following[..Math.Min(following.Length, 2200)].ToString(),
                @"<(?:div|span)\b[^>]*class=[""'][^""']*\b(?:VwiC3b|BNeawe)\b[^""']*[""'][^>]*>(.*?)</(?:div|span)>",
                RegexOptions.Singleline | RegexOptions.IgnoreCase);
            var key = Key(url);
            if (title.Length > 0) results.TryAdd(key, new(url, title, snippet.Success ? Plain(snippet.Groups[1].Value) : ""));
            if (results.Count == 20) break;
        }
        if (results.Count == 0) throw new InvalidDataException();
        return results.Values.ToArray();
    }

    public static string Key(Uri url)
    {
        if (url.Host == "youtu.be") return "v=" + url.AbsolutePath.Trim('/');
        var identity = Regex.Match(url.Query, @"[?&]((?:v|list)=[^&]+)");
        if (url.AbsolutePath == "/watch")
            identity = Regex.Match(url.Query, @"[?&](v=[^&]+)");
        if (url.AbsolutePath.StartsWith("/shorts/") || url.AbsolutePath.StartsWith("/live/"))
            return "v=" + url.Segments.Last().Trim('/');
        return identity.Success ? identity.Groups[1].Value : url.AbsolutePath.TrimEnd('/');
    }

    private static string Plain(string html) => WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]+>", "")).Trim();
}
