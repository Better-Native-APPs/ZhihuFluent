using ZhihuKernel.Abstractions.Models;

namespace ZhihuKernel.Core.Storage;

public static class ZhihuCookieParser
{
    /// <summary>Parses a Cookie header, preserving equals signs and quoted cookie values.</summary>
    public static ZhihuSessionCookies Parse(string rawCookieHeader)
    {
        ArgumentNullException.ThrowIfNull(rawCookieHeader);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var start = 0;
        var quoted = false;
        for (var i = 0; i <= rawCookieHeader.Length; i++)
        {
            if (i < rawCookieHeader.Length && rawCookieHeader[i] == '"')
                quoted = !quoted;
            if (i != rawCookieHeader.Length && (rawCookieHeader[i] != ';' || quoted))
                continue;
            var pair = rawCookieHeader[start..i].Trim();
            var separator = pair.IndexOf('=');
            if (separator > 0)
                values[pair[..separator].Trim()] = pair[(separator + 1)..].Trim();
            start = i + 1;
        }
        string Take(string name)
        {
            values.Remove(name, out var value);
            return value ?? "";
        }
        return new ZhihuSessionCookies(Take("z_c0"), Take("d_c0"), Take("_xsrf"), values);
    }
}
