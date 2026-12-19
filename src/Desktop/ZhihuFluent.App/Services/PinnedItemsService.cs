using System.Text.Json;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Core.Parsing;

namespace ZhihuFluent.App.Services;

public enum PinnedItemKind { Answer, Article, Question, Column, User, Link }

public sealed record PinnedItem(
    string Id,
    PinnedItemKind Kind,
    string Title,
    string Subtitle,
    string Url,
    string? ImageUrl,
    string? SecondaryId,
    DateTimeOffset PinnedAt);

/// <summary>Persistent quick-access items, independent of local and cloud bookmarks.</summary>
public sealed class PinnedItemsService
{
    private const int MaxItems = 60;
    private readonly object _gate = new();
    private readonly string _path = Path.Combine(AppSettingsService.DataDirectory, "pinned.json");
    private List<PinnedItem> _items = [];

    public IReadOnlyList<PinnedItem> Items
    {
        get { lock (_gate) return _items.ToArray(); }
    }

    public string? LoadError { get; }
    public event EventHandler? Changed;

    public PinnedItemsService()
    {
        try
        {
            if (!File.Exists(_path)) return;
            var loaded = JsonSerializer.Deserialize<List<PinnedItem>>(File.ReadAllText(_path), AppSettingsService.JsonOptions) ?? [];
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var urls = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in loaded.OrderByDescending(item => item?.PinnedAt))
            {
                if (item is null || string.IsNullOrWhiteSpace(item.Id) || !Enum.IsDefined(item.Kind) ||
                    !TryNormalizeUrl(item.Url, out var url) || ids.Contains(item.Id) || urls.Contains(url)) continue;
                ids.Add(item.Id);
                urls.Add(url);
                _items.Add(item with { Url = url });
                if (_items.Count == MaxItems) break;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            LoadError = $"固定栏读取失败：{ex.Message}";
        }
    }

    public bool IsPinned(string idOrUrl)
    {
        var key = (idOrUrl ?? "").Trim();
        TryNormalizeUrl(key, out var url);
        lock (_gate) return _items.Any(item => Matches(item, key, url));
    }

    public bool Pin(PinnedItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (string.IsNullOrWhiteSpace(item.Id) || !Enum.IsDefined(item.Kind) ||
            !TryNormalizeUrl(item.Url, out var url))
            throw new ArgumentException("固定项必须包含有效标识和 HTTP 或 HTTPS 链接。", nameof(item));

        bool added;
        lock (_gate)
        {
            var id = item.Id.Trim();
            var updated = _items.Where(existing => !Matches(existing, id, url)).ToList();
            added = updated.Count == _items.Count;
            updated.Insert(0, item with { Id = id, Url = url, PinnedAt = DateTimeOffset.Now });
            if (updated.Count > MaxItems) updated.RemoveRange(MaxItems, updated.Count - MaxItems);
            SaveFile(updated);
            _items = updated;
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return added;
    }

    public bool Unpin(string idOrUrl)
    {
        var key = (idOrUrl ?? "").Trim();
        TryNormalizeUrl(key, out var url);
        lock (_gate)
        {
            var updated = _items.Where(item => !Matches(item, key, url)).ToList();
            if (updated.Count == _items.Count) return false;
            SaveFile(updated);
            _items = updated;
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public void Clear()
    {
        lock (_gate)
        {
            if (_items.Count == 0) return;
            SaveFile([]);
            _items = [];
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static bool Matches(PinnedItem item, string id, string url) =>
        string.Equals(item.Id, id, StringComparison.Ordinal) ||
        (url.Length > 0 && string.Equals(item.Url, url, StringComparison.Ordinal));

    private void SaveFile(List<PinnedItem> items)
    {
        Directory.CreateDirectory(AppSettingsService.DataDirectory);
        var temporaryPath = _path + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(items, AppSettingsService.JsonOptions));
        File.Move(temporaryPath, _path, overwrite: true);
    }

    public static PinnedItem? CreateFromUrl(string rawInput, string? customTitle = null)
    {
        if (!TryNormalizeUrl(rawInput, out var url)) return null;
        var parsed = ZhihuLinkParser.Parse(url);
        var uri = new Uri(url);
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var isMainHost = uri.Host is "zhihu.com" or "www.zhihu.com" or "m.zhihu.com";
        var kind = PinnedItemKind.Link;
        var id = $"link:{uri.AbsoluteUri}";
        var title = uri.Host + (uri.AbsolutePath == "/" ? "" : uri.AbsolutePath);
        var subtitle = uri.Host;
        string? secondaryId = null;

        switch (parsed.Kind)
        {
            case ZhihuLinkTargetKind.Answer:
                kind = PinnedItemKind.Answer;
                id = $"answer:{parsed.IdOrQuery}";
                secondaryId = parsed.SecondaryId;
                title = $"知乎回答 #{parsed.IdOrQuery}";
                subtitle = "回答";
                break;
            case ZhihuLinkTargetKind.Article:
                kind = PinnedItemKind.Article;
                id = $"article:{parsed.IdOrQuery}";
                title = $"知乎专栏文章 #{parsed.IdOrQuery}";
                subtitle = "文章";
                break;
            case ZhihuLinkTargetKind.Question:
                kind = PinnedItemKind.Question;
                id = $"question:{parsed.IdOrQuery}";
                title = $"知乎问题 #{parsed.IdOrQuery}";
                subtitle = "问题";
                break;
            default:
                if ((uri.Host == "zhuanlan.zhihu.com" && segments.Length == 1 &&
                     !string.Equals(segments[0], "p", StringComparison.OrdinalIgnoreCase)) ||
                    (isMainHost && segments.Length == 2 &&
                     string.Equals(segments[0], "column", StringComparison.OrdinalIgnoreCase)))
                {
                    var slug = Uri.UnescapeDataString(segments[^1]);
                    kind = PinnedItemKind.Column;
                    id = $"column:{slug}";
                    title = $"知乎专栏：{slug}";
                    subtitle = "专栏";
                }
                else if (isMainHost && segments.Length >= 2 &&
                         (string.Equals(segments[0], "people", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(segments[0], "org", StringComparison.OrdinalIgnoreCase)))
                {
                    var token = Uri.UnescapeDataString(segments[1]);
                    kind = PinnedItemKind.User;
                    id = $"user:{token}";
                    title = $"知乎用户：{token}";
                    subtitle = "用户";
                }
                break;
        }

        if (!string.IsNullOrWhiteSpace(customTitle)) title = customTitle.Trim();
        return new PinnedItem(id, kind, title, subtitle, url, null, secondaryId, DateTimeOffset.Now);
    }

    public static PinnedItem FromFeedItem(ZhihuFeedItem item)
    {
        var targetId = string.IsNullOrWhiteSpace(item.TargetId) ? item.Id : item.TargetId;
        if (targetId.StartsWith("question:", StringComparison.Ordinal)) targetId = targetId["question:".Length..];
        var questionId = string.IsNullOrWhiteSpace(item.QuestionId) ? targetId : item.QuestionId;
        var url = item.Kind switch
        {
            ZhihuContentKind.Answer when !string.IsNullOrWhiteSpace(item.QuestionId) =>
                $"https://www.zhihu.com/question/{item.QuestionId}/answer/{targetId}",
            ZhihuContentKind.Answer => $"https://www.zhihu.com/answer/{targetId}",
            ZhihuContentKind.Article => $"https://zhuanlan.zhihu.com/p/{targetId}",
            ZhihuContentKind.Question => $"https://www.zhihu.com/question/{questionId}",
            ZhihuContentKind.Pin => $"https://www.zhihu.com/pin/{targetId}",
            _ => targetId
        };
        var pin = CreateFromUrl(url, item.Title) ??
            throw new ArgumentException("该内容没有可固定的有效链接。", nameof(item));
        var subtitle = pin.Kind switch
        {
            PinnedItemKind.Answer => "回答",
            PinnedItemKind.Article => "文章",
            PinnedItemKind.Question => "问题",
            _ when item.Kind == ZhihuContentKind.Pin => "想法",
            _ => pin.Subtitle
        };
        if (!string.IsNullOrWhiteSpace(item.Author.Name)) subtitle += $" · {item.Author.Name}";
        return pin with { Subtitle = subtitle, ImageUrl = item.ThumbnailUrl ?? item.Author.AvatarUrl };
    }

    public static PinnedItem FromQuestion(ZhihuQuestionDetail q) => new(
        $"question:{q.Id}", PinnedItemKind.Question, q.Title, "问题",
        $"https://www.zhihu.com/question/{q.Id}", null, null, DateTimeOffset.Now);

    public static PinnedItem FromUser(ZhihuUser user)
    {
        if (string.IsNullOrWhiteSpace(user.UrlToken))
            throw new ArgumentException("该用户没有可固定的主页标识。", nameof(user));
        var token = user.UrlToken.Trim();
        var title = string.IsNullOrWhiteSpace(user.Name) ? $"知乎用户：{token}" : user.Name;
        var subtitle = string.IsNullOrWhiteSpace(user.Headline) ? "用户" : $"用户 · {user.Headline}";
        return new PinnedItem($"user:{token}", PinnedItemKind.User, title, subtitle,
            $"https://www.zhihu.com/people/{Uri.EscapeDataString(token)}", user.AvatarUrl, null, DateTimeOffset.Now);
    }

    private static bool TryNormalizeUrl(string? rawInput, out string url)
    {
        url = "";
        if (string.IsNullOrWhiteSpace(rawInput)) return false;
        var candidate = rawInput.Trim();
        if (!candidate.Contains("://", StringComparison.Ordinal) && !candidate.StartsWith("/", StringComparison.Ordinal))
        {
            var host = candidate.Split('/', '?', '#')[0];
            if (host.Contains('.') && !candidate.Any(char.IsWhiteSpace)) candidate = "https://" + candidate;
        }
        var parsed = ZhihuLinkParser.Parse(candidate);
        if (!Uri.TryCreate(parsed.NormalizedUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || string.IsNullOrWhiteSpace(uri.Host)) return false;
        url = uri.AbsoluteUri;
        return true;
    }
}
