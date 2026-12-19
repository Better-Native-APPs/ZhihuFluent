using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using ZhihuKernel.Abstractions;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;
using ZhihuKernel.Core.Http;

[assembly: InternalsVisibleTo("ZhihuKernel.Tests")]

namespace ZhihuKernel.Core.Services;

public sealed class ZhihuContentService(ZhihuHttpSession session, IZhihuDocumentParser parser) : IZhihuContentService
{
    private static readonly string[] VideoQualities = ["FHD", "HD", "SD", "LD"];

    private const string AnswerInclude =
        "content,voteup_count,comment_count,thanks_count,created_time,updated_time,ip_info,segment_infos," +
        "author,author.follower_count,author.answer_count,author.articles_count," +
        "question,question.answer_count,question.follower_count," +
        "relationship.voting,relationship.is_thanked,relationship.is_nothelp";

    public async Task<ZhihuQuestionDetail> GetQuestionAsync(string questionId, CancellationToken cancellationToken = default) =>
        ZhihuJson.Question(await session.GetJsonAsync(
            $"/api/v4/questions/{Uri.EscapeDataString(questionId)}?include=detail,answer_count,follower_count,visit_count,topics,comment_count,relationship.is_following",
            cancellationToken).ConfigureAwait(false), parser);

    public async Task<ZhihuAnswerDetail> GetAnswerAsync(string answerId, CancellationToken cancellationToken = default) =>
        ZhihuJson.Answer(await session.GetJsonAsync($"/api/v4/answers/{Uri.EscapeDataString(answerId)}?include={AnswerInclude}",
            cancellationToken).ConfigureAwait(false), parser);

    public async Task<ZhihuPagedResult<ZhihuAnswerDetail>> GetQuestionAnswersAsync(
        string questionId,
        int offset = 0,
        int limit = 10,
        string sortBy = "default",
        CancellationToken cancellationToken = default)
    {
        var sort = Uri.EscapeDataString(string.IsNullOrWhiteSpace(sortBy) ? "default" : sortBy);
        return ZhihuJson.Page(await session.GetJsonAsync(
            $"/api/v4/questions/{Uri.EscapeDataString(questionId)}/answers?include={AnswerInclude}&offset={offset}&limit={limit}&sort_by={sort}",
            cancellationToken).ConfigureAwait(false), e => ZhihuJson.Answer(e, parser));
    }

    public async Task<ZhihuArticleDetail> GetArticleAsync(string articleId, CancellationToken cancellationToken = default)
    {
        var escapedId = Uri.EscapeDataString(articleId);
        try
        {
            return ZhihuJson.Article(await session.GetJsonAsync($"/api/v4/articles/{escapedId}?include=segment_infos",
                cancellationToken).ConfigureAwait(false), parser);
        }
        catch (ZhihuApiException ex) when (ex.HttpStatusCode is 401 or 403 or 404)
        {
            return ZhihuJson.Article(await session.GetJsonAsync($"https://zhuanlan.zhihu.com/api/articles/{escapedId}?include=segment_infos",
                cancellationToken).ConfigureAwait(false), parser);
        }
    }

    public async Task<ZhihuVideoStream?> GetVideoStreamAsync(string videoId, CancellationToken cancellationToken = default)
    {
        videoId = SanitizeVideoId(videoId);
        if (videoId.Length == 0)
            return null;

        if (await TryFetchLensVideoAsync(videoId, cancellationToken).ConfigureAwait(false) is { } lensStream)
            return lensStream;

        JsonElement json;
        try
        {
            json = await session.GetJsonAsync($"/api/v4/zvideos/{Uri.EscapeDataString(videoId)}",
                cancellationToken).ConfigureAwait(false);
        }
        catch (ZhihuApiException ex) when (ex.HttpStatusCode == 404)
        {
            return null;
        }

        var video = json.Get("video");
        var resolvedId = SanitizeVideoId(ZhihuJson.First(video.Text("video_id"), video.Text("id")));
        if (ParseVideoStream(resolvedId.Length == 0 ? videoId : resolvedId, json) is { } stream)
            return stream;

        if (resolvedId.Length == 0 || resolvedId == videoId)
            return null;

        var resolved = await TryFetchLensVideoAsync(resolvedId, cancellationToken).ConfigureAwait(false);
        return resolved is null ? null : resolved with
        {
            Title = resolved.Title ?? ZhihuJson.Optional(ZhihuJson.First(video.Text("title"), json.Text("title"))),
            PosterUrl = resolved.PosterUrl ?? ReadVideoPoster(video, json),
            DurationSeconds = resolved.DurationSeconds > 0 ? resolved.DurationSeconds : ReadVideoDuration(video, json)
        };
    }

    private async Task<ZhihuVideoStream?> TryFetchLensVideoAsync(string lensId, CancellationToken ct)
    {
        try
        {
            var json = await session.GetJsonAsync($"https://lens.zhihu.com/api/v4/videos/{Uri.EscapeDataString(lensId)}",
                ct, headers: new Dictionary<string, string>
                {
                    ["Referer"] = "https://www.zhihu.com/",
                    ["Origin"] = "https://www.zhihu.com"
                }, signFirst: false).ConfigureAwait(false);
            return ParseVideoStream(lensId, json);
        }
        catch (ZhihuApiException)
        {
            // A zvideo ID can be different from its underlying Lens video ID.
            return null;
        }
    }

    internal static ZhihuVideoStream? ParseVideoStream(string videoId, JsonElement json)
    {
        var video = json.Get("video");
        var best = new[] { video.Get("playlist_v2"), video.Get("playlist"), json.Get("playlist_v2"), json.Get("playlist") }
            .SelectMany(ReadVideoPlaylist)
            .OrderByDescending(entry => entry.IsMp4)
            .ThenBy(entry => entry.QualityRank)
            .FirstOrDefault();
        if (best.Url is null)
            return null;

        return new ZhihuVideoStream(videoId, best.Url, best.Quality, ReadVideoPoster(video, json),
            ZhihuJson.Optional(ZhihuJson.First(video.Text("title"), json.Text("title"))), ReadVideoDuration(video, json));
    }

    private static IEnumerable<(string Url, string? Quality, int QualityRank, bool IsMp4)> ReadVideoPlaylist(JsonElement playlist)
    {
        if (playlist.ValueKind != JsonValueKind.Object)
            yield break;

        if (ReadVideoEntry(playlist, null) is { } direct)
            yield return direct;
        foreach (var entry in playlist.EnumerateObject())
            if (ReadVideoEntry(entry.Value, entry.Name) is { } candidate)
                yield return candidate;
    }

    private static (string Url, string? Quality, int QualityRank, bool IsMp4)? ReadVideoEntry(JsonElement entry, string? key)
    {
        var url = entry.Text("play_url").Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return null;

        var quality = key ?? ZhihuJson.Optional(entry.Text("quality"));
        var rank = Array.FindIndex(VideoQualities, known => string.Equals(quality, known, StringComparison.OrdinalIgnoreCase));
        var isMp4 = entry.Text("format").Equals("mp4", StringComparison.OrdinalIgnoreCase) ||
            url.Contains(".mp4", StringComparison.OrdinalIgnoreCase);
        return (url, rank < 0 ? quality : VideoQualities[rank], rank < 0 ? VideoQualities.Length : rank, isMp4);
    }

    private static string? ReadVideoPoster(JsonElement video, JsonElement root)
    {
        var cover = video.Get("cover_info");
        var fallback = root.Get("cover_info");
        return ZhihuJson.Optional(ZhihuJson.ImageUrl(ZhihuJson.First(
            CoverThumbnail(cover), cover.Text("url"), CoverThumbnail(fallback), fallback.Text("url")).Trim()));
    }

    private static double ReadVideoDuration(JsonElement video, JsonElement root)
    {
        var raw = ZhihuJson.First(video.Text("duration"), root.Text("duration"));
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) &&
            double.IsFinite(seconds) && seconds > 0 ? seconds : 0;
    }

    private static string CoverThumbnail(JsonElement cover)
    {
        var thumbnail = cover.Get("thumbnail");
        return thumbnail.ValueKind == JsonValueKind.String ? thumbnail.Text() : thumbnail.Text("url");
    }

    private static string SanitizeVideoId(string? id)
    {
        var value = id?.Trim() ?? "";
        return value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? value : "";
    }

    public async Task<ZhihuPagedResult<ZhihuFeedItem>> GetMemberAnswersAsync(string urlToken, int offset = 0, int limit = 15, CancellationToken cancellationToken = default) =>
        ZhihuJson.Page(await session.GetJsonAsync(
            $"/api/v4/members/{Uri.EscapeDataString(urlToken)}/answers?include=data[*].excerpt,content,voteup_count,comment_count,created_time,updated_time,question,author,thumbnail_info&offset={offset}&limit={limit}&sort_by=created",
            cancellationToken).ConfigureAwait(false), e => ZhihuJson.Feed(e, parser));

    public async Task<ZhihuPagedResult<ZhihuFeedItem>> GetMemberArticlesAsync(string urlToken, int offset = 0, int limit = 15, CancellationToken cancellationToken = default) =>
        ZhihuJson.Page(await session.GetJsonAsync(
            $"/api/v4/members/{Uri.EscapeDataString(urlToken)}/articles?include=data[*].excerpt,content,voteup_count,comment_count,created,updated,author,image_url&offset={offset}&limit={limit}&sort_by=created",
            cancellationToken).ConfigureAwait(false), e => ZhihuJson.Feed(e, parser));

    public async Task<bool> VoteAnswerAsync(string answerId, ZhihuVoteType voteType, CancellationToken cancellationToken = default)
    {
        var type = voteType switch
        {
            ZhihuVoteType.Up => "up",
            ZhihuVoteType.Down => "down",
            ZhihuVoteType.Neutral => "neutral",
            _ => throw new ArgumentOutOfRangeException(nameof(voteType))
        };
        await session.PostJsonAsync($"/api/v4/answers/{Uri.EscapeDataString(answerId)}/voters", new { type }, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> SetFollowMemberAsync(string urlToken, bool follow, CancellationToken cancellationToken = default)
    {
        var url = $"/api/v4/members/{Uri.EscapeDataString(urlToken)}/followers";
        if (follow)
            await session.PostJsonAsync(url, new { }, cancellationToken).ConfigureAwait(false);
        else
            await session.DeleteAsync(url, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> ThankAnswerAsync(string answerId, bool thank, CancellationToken cancellationToken = default)
    {
        var url = $"/api/v4/answers/{Uri.EscapeDataString(answerId)}/thankers";
        if (thank)
            await session.PostJsonAsync(url, new { }, cancellationToken).ConfigureAwait(false);
        else
            await session.DeleteAsync(url, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> SetFollowQuestionAsync(string questionId, bool follow, CancellationToken cancellationToken = default)
    {
        var url = $"/api/v4/questions/{Uri.EscapeDataString(questionId)}/followers";
        if (follow)
            await session.PostJsonAsync(url, new { }, cancellationToken).ConfigureAwait(false);
        else
            await session.DeleteAsync(url, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> VoteGoodQuestionAsync(string questionId, bool good, CancellationToken cancellationToken = default)
    {
        var url = $"/api/v4/questions/{Uri.EscapeDataString(questionId)}/good_question";
        if (good)
            await session.PostJsonAsync(url, new { }, cancellationToken).ConfigureAwait(false);
        else
            await session.DeleteAsync(url, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<string?> SetSegmentReactionAsync(
        ZhihuContentKind targetKind,
        string targetId,
        string paragraphId,
        int startOffset,
        int endOffset,
        string content,
        IReadOnlyList<string>? segmentIds,
        bool like,
        CancellationToken cancellationToken = default)
    {
        var resource = targetKind switch
        {
            ZhihuContentKind.Answer => "answers",
            ZhihuContentKind.Article => "articles",
            _ => throw new ArgumentOutOfRangeException(nameof(targetKind), targetKind, "Segment reactions only support answers and articles.")
        };
        var url = $"https://www.zhihu.com/api/v4/reaction/{resource}/{Uri.EscapeDataString(targetId)}/segment_reaction";
        var joinedSegIds = segmentIds is null
            ? ""
            : string.Join(",", segmentIds.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()));

        if (like)
        {
            var position = new
            {
                start = new { paragraph_id = paragraphId, offset = startOffset },
                end = new { paragraph_id = paragraphId, offset = endOffset }
            };
            object body = string.IsNullOrEmpty(joinedSegIds)
                ? new { content, position }
                : new { seg_id = joinedSegIds, content, position };
            var result = await session.PostJsonAsync(url, body, cancellationToken).ConfigureAwait(false);
            return ZhihuJson.Optional(ZhihuJson.First(
                result.Get("payload").Text("segId"),
                result.Get("payload").Text("seg_id"),
                result.Text("segId"),
                result.Text("seg_id")));
        }

        await session.DeleteJsonAsync(url, new { seg_ids = joinedSegIds }, cancellationToken).ConfigureAwait(false);
        return null;
    }
}
