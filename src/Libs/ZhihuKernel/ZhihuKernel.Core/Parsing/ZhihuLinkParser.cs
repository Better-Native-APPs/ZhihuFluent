using ZhihuKernel.Abstractions.Models;

namespace ZhihuKernel.Core.Parsing;

public static class ZhihuLinkParser
{
    private const int MaxRedirectUnwrapHops = 2;

    public static ZhihuLinkTarget Parse(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
            return new ZhihuLinkTarget(ZhihuLinkTargetKind.External, "", null, "");

        var candidate = NormalizeRelativeUrl(rawUrl.Trim());
        if (!TryCreateHttpUri(candidate, out var uri))
            return new ZhihuLinkTarget(ZhihuLinkTargetKind.External, candidate, null, candidate);

        for (var hop = 0; hop < MaxRedirectUnwrapHops; hop++)
        {
            if (!string.Equals(uri.Host, "link.zhihu.com", StringComparison.OrdinalIgnoreCase))
                break;

            if (!TryGetQueryParameter(uri.Query, "target", decodePlusAsSpace: false, out var targetValue) ||
                string.IsNullOrWhiteSpace(targetValue))
            {
                break;
            }

            var unwrappedCandidate = NormalizeRelativeUrl(targetValue.Trim());
            if (!TryCreateHttpUri(unwrappedCandidate, out var nextUri))
                break;

            uri = nextUri;
        }

        var normalizedUrl = uri.AbsoluteUri;
        var host = uri.Host;
        var isMainHost =
            string.Equals(host, "zhihu.com", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(host, "www.zhihu.com", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(host, "m.zhihu.com", StringComparison.OrdinalIgnoreCase);
        var isZhuanlanHost = string.Equals(host, "zhuanlan.zhihu.com", StringComparison.OrdinalIgnoreCase);

        if (!isMainHost && !isZhuanlanHost)
            return new ZhihuLinkTarget(ZhihuLinkTargetKind.External, normalizedUrl, null, normalizedUrl);

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (isZhuanlanHost)
        {
            if (segments.Length == 2 &&
                string.Equals(segments[0], "p", StringComparison.OrdinalIgnoreCase) &&
                IsNumericId(segments[1]))
            {
                return new ZhihuLinkTarget(ZhihuLinkTargetKind.Article, segments[1], null, normalizedUrl);
            }

            return new ZhihuLinkTarget(ZhihuLinkTargetKind.External, normalizedUrl, null, normalizedUrl);
        }

        // Main Zhihu host: zhihu.com / www.zhihu.com / m.zhihu.com
        if (segments.Length == 4 &&
            string.Equals(segments[0], "question", StringComparison.OrdinalIgnoreCase) &&
            IsNumericId(segments[1]) &&
            string.Equals(segments[2], "answer", StringComparison.OrdinalIgnoreCase) &&
            IsNumericId(segments[3]))
        {
            return new ZhihuLinkTarget(ZhihuLinkTargetKind.Answer, segments[3], segments[1], normalizedUrl);
        }

        if (segments.Length == 2 &&
            string.Equals(segments[0], "answer", StringComparison.OrdinalIgnoreCase) &&
            IsNumericId(segments[1]))
        {
            return new ZhihuLinkTarget(ZhihuLinkTargetKind.Answer, segments[1], null, normalizedUrl);
        }

        if (segments.Length >= 2 &&
            string.Equals(segments[0], "question", StringComparison.OrdinalIgnoreCase) &&
            IsNumericId(segments[1]) &&
            (segments.Length == 2 || string.Equals(segments[2], "answers", StringComparison.OrdinalIgnoreCase)))
        {
            return new ZhihuLinkTarget(ZhihuLinkTargetKind.Question, segments[1], null, normalizedUrl);
        }

        if (segments.Length == 2 &&
            string.Equals(segments[0], "p", StringComparison.OrdinalIgnoreCase) &&
            IsNumericId(segments[1]))
        {
            return new ZhihuLinkTarget(ZhihuLinkTargetKind.Article, segments[1], null, normalizedUrl);
        }

        if (segments.Length == 1 &&
            string.Equals(segments[0], "search", StringComparison.OrdinalIgnoreCase) &&
            TryGetQueryParameter(uri.Query, "q", decodePlusAsSpace: true, out var query))
        {
            var trimmedQuery = query.Trim();
            if (trimmedQuery.Length > 0)
                return new ZhihuLinkTarget(ZhihuLinkTargetKind.Search, trimmedQuery, null, normalizedUrl);
        }

        return new ZhihuLinkTarget(ZhihuLinkTargetKind.External, normalizedUrl, null, normalizedUrl);
    }

    private static string NormalizeRelativeUrl(string url)
    {
        if (url.StartsWith("//", StringComparison.Ordinal))
            return "https:" + url;
        if (url.StartsWith("/", StringComparison.Ordinal))
            return "https://www.zhihu.com" + url;
        return url;
    }

    private static bool TryCreateHttpUri(string value, out Uri uri)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var parsed) &&
            (string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            uri = parsed;
            return true;
        }

        uri = null!;
        return false;
    }

    private static bool TryGetQueryParameter(string query, string key, bool decodePlusAsSpace, out string value)
    {
        value = "";
        if (string.IsNullOrEmpty(query))
            return false;

        var trimmed = query[0] == '?' ? query[1..] : query;
        foreach (var pair in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0)
                continue;

            var paramKey = pair[..eq];
            if (!string.Equals(paramKey, key, StringComparison.OrdinalIgnoreCase))
                continue;

            var rawValue = pair[(eq + 1)..];
            if (decodePlusAsSpace)
                rawValue = rawValue.Replace('+', ' ');

            try
            {
                value = Uri.UnescapeDataString(rawValue);
                return true;
            }
            catch (UriFormatException)
            {
                return false;
            }
        }

        return false;
    }

    private static bool IsNumericId(string segment)
    {
        if (string.IsNullOrEmpty(segment))
            return false;

        foreach (var ch in segment)
        {
            if (!char.IsAsciiDigit(ch))
                return false;
        }

        return true;
    }
}
