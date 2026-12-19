using System.Text.Json;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;

namespace ZhihuKernel.Core.Services;

internal static class ZhihuJson
{
    internal static JsonElement Get(this JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var child) ? child : default;
    internal static string Text(this JsonElement value) => value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? "" : value.ToString();
    internal static string Text(this JsonElement value, string name) => value.Get(name).Text();
    internal static int Number(this JsonElement value, string name) => int.TryParse(value.Text(name), out var n) ? n : 0;
    internal static bool Flag(this JsonElement value, string name) => value.Get(name).ValueKind == JsonValueKind.True || value.Text(name) == "1";
    internal static IEnumerable<JsonElement> Elements(this JsonElement value) =>
        value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : Enumerable.Empty<JsonElement>();
    internal static IEnumerable<JsonElement> Data(this JsonElement value) =>
        value.ValueKind == JsonValueKind.Array ? value.Elements() : value.Get("data").Elements();
    internal static DateTimeOffset Time(this JsonElement value, string name)
    {
        if (long.TryParse(value.Text(name), out var seconds) && seconds is >= -62135596800 and <= 253402300799)
            return DateTimeOffset.FromUnixTimeSeconds(seconds);
        return DateTimeOffset.TryParse(value.Text(name), out var date) ? date : DateTimeOffset.UnixEpoch;
    }
    internal static string First(params string[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? "";
    internal static string? Optional(string value) => value.Length == 0 ? null : value;
    internal static string ImageUrl(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        if (value.StartsWith("//", StringComparison.Ordinal)) return "https:" + value;
        if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return "https://" + value[7..];
        return value;
    }
    internal static ZhihuContentKind Kind(string value) => value switch
    {
        "article" => ZhihuContentKind.Article,
        "question" => ZhihuContentKind.Question,
        "pin" => ZhihuContentKind.Pin,
        _ => ZhihuContentKind.Answer
    };
    internal static ZhihuUser User(JsonElement value) => new(
        value.Text("id"), value.Text("url_token"), First(value.Text("name"), "知乎用户"),
        value.Text("headline"), ImageUrl(First(value.Text("avatar_url"), value.Text("avatar_url_template").Replace("{size}", "l"))),
        value.Number("follower_count"), value.Number("following_count"), value.Number("answer_count"),
        value.Get("articles_count").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
            ? value.Number("articles_count")
            : value.Number("article_count"),
        value.Number("voteup_count"));
    internal static IReadOnlyList<string> Topics(JsonElement value) =>
        value.Get("topics").Elements().Select(t => First(t.Text("name"), t.ValueKind == JsonValueKind.String ? t.Text() : "")).ToArray();
    internal static ZhihuVoteType Vote(JsonElement value)
    {
        var voting = value.Get("relationship").Text("voting");
        return voting switch { "1" or "up" => ZhihuVoteType.Up, "-1" or "down" => ZhihuVoteType.Down, _ => ZhihuVoteType.Neutral };
    }
    internal static string? IpInfo(JsonElement value)
    {
        var prop = value.Get("ip_info");
        var raw = prop.ValueKind == JsonValueKind.Object
            ? First(prop.Text("text"), prop.Text("ip_info"), prop.Text("location"))
            : prop.Text();
        raw = raw.Trim();
        if (raw.Length == 0)
            return null;
        if (raw.StartsWith("IP 属地", StringComparison.OrdinalIgnoreCase))
            raw = raw["IP 属地".Length..];
        else if (raw.StartsWith("IP属地", StringComparison.OrdinalIgnoreCase))
            raw = raw["IP属地".Length..];
        raw = raw.TrimStart(' ', '：', ':').Trim();
        return raw.Length == 0 ? null : raw;
    }

    internal static ZhihuPagedResult<T> Page<T>(JsonElement root, Func<JsonElement, T> map,
        Func<JsonElement, bool>? filter = null)
    {
        var paging = root.Get("paging");
        var rawNext = paging.Text("next");
        if (rawNext.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            rawNext = "https://" + rawNext[7..];
        var next = Optional(rawNext);
        int? total = int.TryParse(First(paging.Text("totals"), root.Text("totals")), out var count) ? count : null;
        return new(root.Data().Where(e => filter?.Invoke(e) ?? true).Select(map).ToArray(), paging.Get("is_end").ValueKind == JsonValueKind.Undefined
            ? next is null : paging.Flag("is_end"), next, total);
    }

    internal static JsonElement Target(JsonElement value)
    {
        var target = value.Get("target");
        if (target.ValueKind == JsonValueKind.Object)
            return target;
        var searchObject = value.Get("object");
        if (searchObject.ValueKind == JsonValueKind.Object)
            return searchObject;
        var content = value.Get("content");
        return content.ValueKind == JsonValueKind.Object ? content : value;
    }

    internal static bool IsReadableFeedEntry(JsonElement entry)
    {
        var entryType = entry.Text("type");
        if (entryType is "feed_advert" or "ad" or "zvideo" or "live" or "commercial")
            return false;
        var target = Target(entry);
        var targetType = target.Text("type");
        if (targetType is "ad" or "feed_advert" or "zvideo" or "live" or "drama")
            return false;
        var question = target.Get("question");
        var title = First(entry.Get("highlight").Text("title"), target.Text("title"), question.Text("title"), question.Text("name"),
            targetType == "question" ? target.Text("name") : "");
        return !string.IsNullOrWhiteSpace(title);
    }

    internal static ZhihuFeedItem Feed(JsonElement entry, IZhihuDocumentParser parser)
    {
        var target = Target(entry);
        var kind = Kind(target.Text("type"));
        var question = target.Get("question");
        var html = target.Text("content");
        var highlight = entry.Get("highlight");
        var rawTitle = First(highlight.Text("title"), target.Text("title"), question.Text("title"), question.Text("name"),
            kind == ZhihuContentKind.Question ? target.Text("name") : "");
        var title = parser.ExtractPlainText(rawTitle, 240);
        var excerpt = parser.ExtractPlainText(First(highlight.Text("description"), target.Text("excerpt"), target.Text("excerpt_new"), html));
        var thumbInfoUrl = target.Get("thumbnail_info").Get("thumbnails").Elements().FirstOrDefault().Text("url");
        var entryThumbUrl = entry.Get("thumbnail_info").Get("thumbnails").Elements().FirstOrDefault().Text("url");
        var thumb = Optional(ImageUrl(First(
            target.Get("thumbnail").Text("url"),
            target.Get("thumbnail").ValueKind == JsonValueKind.String ? target.Text("thumbnail") : "",
            thumbInfoUrl,
            target.Text("image_url"),
            entryThumbUrl,
            entry.Text("thumbnail"))));
        return new(First(entry.Text("id"), target.Text("id")), kind, title, excerpt, html,
            kind == ZhihuContentKind.Question ? target.Text("id") : question.Text("id"), target.Text("id"),
            User(target.Get("author")), target.Number("voteup_count"), target.Number("comment_count"), target.Number("thanks_count"),
            target.Time("created_time"), target.Time("updated_time"),
            thumb,
            Optional(First(entry.Text("action_text"), entry.Get("action").Text("text"))), Topics(target), Vote(target));
    }

    internal static ZhihuQuestionDetail Question(JsonElement value, IZhihuDocumentParser parser)
    {
        var detail = value.Text("detail");
        var relationship = value.Get("relationship");
        var isFollowing = relationship.Flag("is_following") || value.Flag("is_following");
        return new(
            value.Text("id"),
            First(value.Text("title"), value.Text("name")),
            detail,
            parser.Parse(detail),
            value.Number("answer_count"),
            value.Number("follower_count"),
            value.Number("visit_count"),
            Topics(value),
            value.Number("comment_count"),
            isFollowing);
    }

    internal static ZhihuAnswerDetail Answer(JsonElement value, IZhihuDocumentParser parser)
    {
        var question = value.Get("question");
        var html = value.Text("content");
        var relationship = value.Get("relationship");
        var isThanked = relationship.Flag("is_thanked") || value.Flag("is_thanked");
        return new(value.Text("id"), question.Text("id"), question.Text("title"), question.Number("answer_count"),
            User(value.Get("author")), html, parser.Parse(html), value.Number("voteup_count"), value.Number("comment_count"),
            value.Time("created_time"), value.Time("updated_time"), Topics(value), Vote(value), IpInfo(value), isThanked);
    }

    internal static ZhihuArticleDetail Article(JsonElement value, IZhihuDocumentParser parser)
    {
        var html = value.Text("content");
        var relationship = value.Get("relationship");
        var isLiked = value.Flag("is_liked") || value.Flag("liked") || relationship.Flag("is_liked") ||
                      Vote(value) == ZhihuVoteType.Up || value.Text("voting") is "1" or "up";
        return new(value.Text("id"), value.Text("title"), User(value.Get("author")), html, parser.Parse(html),
            value.Number("voteup_count"), value.Number("comment_count"),
            value.Get("created_time").ValueKind == JsonValueKind.Undefined ? value.Time("created") : value.Time("created_time"),
            value.Get("updated_time").ValueKind == JsonValueKind.Undefined ? value.Time("updated") : value.Time("updated_time"),
            Topics(value), IpInfo(value), isLiked);
    }

    internal static ZhihuComment Comment(JsonElement value, IZhihuDocumentParser parser)
    {
        var author = value.Get("author");
        if (author.Get("member").ValueKind == JsonValueKind.Object)
            author = author.Get("member");
        var reply = value.Get("reply_to_author");
        var rawHtml = value.Text("content");
        var likeCount = value.Get("like_count").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
            ? value.Number("like_count")
            : value.Number("vote_count");
        var isLiked = value.Flag("liked") || value.Flag("is_liked") || value.Flag("voting");
        string? ipLocation = null;
        foreach (var tag in value.Get("comment_tag").Elements())
        {
            if (tag.ValueKind == JsonValueKind.Object &&
                string.Equals(tag.Text("type"), "ip_info", StringComparison.OrdinalIgnoreCase))
            {
                ipLocation = Optional(tag.Text("text"));
                if (ipLocation is not null)
                    break;
            }
        }
        var childComments = value.Get("child_comments")
            .Elements()
            .Where(c => c.ValueKind == JsonValueKind.Object)
            .Select(c => Comment(c, parser))
            .ToArray();
        return new(
            value.Text("id"),
            User(author),
            parser.ExtractPlainText(rawHtml, int.MaxValue),
            likeCount,
            isLiked,
            value.Time("created_time"),
            Optional(First(reply.Text("name"), reply.Get("member").Text("name"))),
            value.Number("child_comment_count"),
            childComments,
            rawHtml,
            ipLocation);
    }
}
