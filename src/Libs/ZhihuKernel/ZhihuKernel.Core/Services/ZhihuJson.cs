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
    internal static string ImageUrl(string value) => value.StartsWith("//", StringComparison.Ordinal) ? "https:" + value : value;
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
        value.Number("articles_count"), value.Number("voteup_count"));
    internal static IReadOnlyList<string> Topics(JsonElement value) =>
        value.Get("topics").Elements().Select(t => First(t.Text("name"), t.ValueKind == JsonValueKind.String ? t.Text() : "")).ToArray();
    internal static ZhihuVoteType Vote(JsonElement value)
    {
        var voting = value.Get("relationship").Text("voting");
        return voting switch { "1" or "up" => ZhihuVoteType.Up, "-1" or "down" => ZhihuVoteType.Down, _ => ZhihuVoteType.Neutral };
    }

    internal static ZhihuPagedResult<T> Page<T>(JsonElement root, Func<JsonElement, T> map,
        Func<JsonElement, bool>? filter = null)
    {
        var paging = root.Get("paging");
        var next = Optional(paging.Text("next"));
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
        return new(First(entry.Text("id"), target.Text("id")), kind, title, excerpt, html,
            kind == ZhihuContentKind.Question ? target.Text("id") : question.Text("id"), target.Text("id"),
            User(target.Get("author")), target.Number("voteup_count"), target.Number("comment_count"), target.Number("thanks_count"),
            target.Time("created_time"), target.Time("updated_time"),
            Optional(ImageUrl(First(target.Get("thumbnail").Text("url"),
                target.Get("thumbnail").ValueKind == JsonValueKind.String ? target.Text("thumbnail") : "", target.Text("image_url")))),
            Optional(First(entry.Text("action_text"), entry.Get("action").Text("text"))), Topics(target), Vote(target));
    }

    internal static ZhihuAnswerDetail Answer(JsonElement value, IZhihuDocumentParser parser)
    {
        var question = value.Get("question");
        var html = value.Text("content");
        return new(value.Text("id"), question.Text("id"), question.Text("title"), question.Number("answer_count"),
            User(value.Get("author")), html, parser.Parse(html), value.Number("voteup_count"), value.Number("comment_count"),
            value.Time("created_time"), value.Time("updated_time"), Topics(value), Vote(value));
    }

    internal static ZhihuArticleDetail Article(JsonElement value, IZhihuDocumentParser parser)
    {
        var html = value.Text("content");
        return new(value.Text("id"), value.Text("title"), User(value.Get("author")), html, parser.Parse(html),
            value.Number("voteup_count"), value.Number("comment_count"),
            value.Get("created_time").ValueKind == JsonValueKind.Undefined ? value.Time("created") : value.Time("created_time"),
            value.Get("updated_time").ValueKind == JsonValueKind.Undefined ? value.Time("updated") : value.Time("updated_time"), Topics(value));
    }

    internal static ZhihuComment Comment(JsonElement value, IZhihuDocumentParser parser)
    {
        var author = value.Get("author");
        if (author.Get("member").ValueKind == JsonValueKind.Object)
            author = author.Get("member");
        var reply = value.Get("reply_to_author");
        var children = value.Get("child_comments");
        return new(value.Text("id"), User(author), parser.ExtractPlainText(value.Text("content"), int.MaxValue),
            value.Number("like_count"), value.Flag("is_liked") || value.Flag("voting"), value.Time("created_time"),
            Optional(First(reply.Text("name"), reply.Get("member").Text("name"))),
            value.Number("child_comment_count"), children.Elements().Select(c => Comment(c, parser)).ToArray());
    }
}
