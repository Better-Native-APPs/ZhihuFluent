using System.Runtime.ExceptionServices;
using ZhihuKernel.Abstractions;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;
using ZhihuKernel.Core.Http;

namespace ZhihuKernel.Core.Services;

public sealed class ZhihuCommentService(ZhihuHttpSession session, IZhihuDocumentParser parser) : IZhihuCommentService
{
    private static string Resource(ZhihuContentKind kind) => kind switch
    {
        ZhihuContentKind.Answer => "answers",
        ZhihuContentKind.Article => "articles",
        ZhihuContentKind.Question => "questions",
        ZhihuContentKind.Pin => "pins",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported content kind.")
    };

    private static string NormalizeNextUrl(string url)
    {
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            url = "https://" + url[7..];
        if (url.StartsWith("https://zhihu.com/", StringComparison.OrdinalIgnoreCase))
            url = "https://www.zhihu.com/" + url["https://zhihu.com/".Length..];
        return url;
    }

    private static bool ShouldFallback(ZhihuApiException ex) =>
        ex.Kind is not (ZhihuErrorKind.RiskControlChallenge or ZhihuErrorKind.Unauthorized or ZhihuErrorKind.RateOrAnomalyLimited) &&
        (ex.HttpStatusCode is 400 or 403 or 404 ||
         ex.ZhihuErrorCode == 10003 ||
         ex.Kind is ZhihuErrorKind.NotFound or ZhihuErrorKind.SignatureRequired);

    public async Task<ZhihuPagedResult<ZhihuComment>> GetCommentsAsync(
        ZhihuContentKind targetKind,
        string targetId,
        string? nextUrl = null,
        int limit = 20,
        string orderBy = "score",
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (nextUrl is not null)
            {
                return ZhihuJson.Page(
                    await session.GetJsonAsync(NormalizeNextUrl(nextUrl), cancellationToken, signFirst: true).ConfigureAwait(false),
                    e => ZhihuJson.Comment(e, parser));
            }

            var resource = Resource(targetKind);
            var id = Uri.EscapeDataString(targetId);
            var order = Uri.EscapeDataString(string.IsNullOrWhiteSpace(orderBy) ? "score" : orderBy);
            string[] endpoints =
            [
                $"/api/v4/comment_v5/{resource}/{id}/root_comment?order_by={order}&limit={limit}&offset=",
                $"/api/v4/{resource}/{id}/root_comments?order=normal&limit={limit}&offset=0&status=open",
                $"/api/v4/{resource}/{id}/comments?limit={limit}&offset=0"
            ];

            ZhihuApiException? lastException = null;
            foreach (var endpoint in endpoints)
            {
                try
                {
                    return ZhihuJson.Page(
                        await session.GetJsonAsync(endpoint, cancellationToken, signFirst: true).ConfigureAwait(false),
                        e => ZhihuJson.Comment(e, parser));
                }
                catch (ZhihuApiException ex) when (ShouldFallback(ex))
                {
                    lastException = ex;
                }
            }

            if (lastException is not null)
            {
                if (lastException.Kind == ZhihuErrorKind.NotFound)
                    return new(Array.Empty<ZhihuComment>(), true, null);
                ExceptionDispatchInfo.Capture(lastException).Throw();
            }

            return new(Array.Empty<ZhihuComment>(), true, null);
        }
        catch (ZhihuApiException ex) when (ex.Kind == ZhihuErrorKind.NotFound)
        {
            return new(Array.Empty<ZhihuComment>(), true, null);
        }
    }

    public async Task<ZhihuPagedResult<ZhihuComment>> GetSegmentCommentsAsync(
        ZhihuContentKind targetKind,
        string targetId,
        string segmentId,
        string? nextUrl = null,
        int limit = 20,
        string orderBy = "score",
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (nextUrl is not null)
            {
                return ZhihuJson.Page(
                    await session.GetJsonAsync(NormalizeNextUrl(nextUrl), cancellationToken, signFirst: true).ConfigureAwait(false),
                    e => ZhihuJson.Comment(e, parser));
            }

            var resource = Resource(targetKind);
            var id = Uri.EscapeDataString(targetId);
            var seg = Uri.EscapeDataString(segmentId);
            var order = Uri.EscapeDataString(string.IsNullOrWhiteSpace(orderBy) ? "score" : orderBy);
            string[] endpoints =
            [
                $"https://www.zhihu.com/api/v4/comment_v5/{resource}/{id}/segment/root_comment?segment_id={seg}&order_by={order}&limit={limit}&offset=",
                $"https://zhihu.com/api/v4/comment_v5/{resource}/{id}/segment/root_comment?segment_id={seg}&order_by={order}&limit={limit}&offset="
            ];

            ZhihuApiException? lastException = null;
            foreach (var endpoint in endpoints)
            {
                try
                {
                    return ZhihuJson.Page(
                        await session.GetJsonAsync(endpoint, cancellationToken, signFirst: true).ConfigureAwait(false),
                        e => ZhihuJson.Comment(e, parser));
                }
                catch (ZhihuApiException ex) when (ShouldFallback(ex))
                {
                    lastException = ex;
                }
            }

            if (lastException is not null)
            {
                if (lastException.Kind == ZhihuErrorKind.NotFound)
                    return new(Array.Empty<ZhihuComment>(), true, null);
                ExceptionDispatchInfo.Capture(lastException).Throw();
            }

            return new(Array.Empty<ZhihuComment>(), true, null);
        }
        catch (ZhihuApiException ex) when (ex.Kind == ZhihuErrorKind.NotFound)
        {
            return new(Array.Empty<ZhihuComment>(), true, null);
        }
    }

    public async Task<ZhihuPagedResult<ZhihuComment>> GetChildCommentsAsync(
        string rootCommentId,
        string? nextUrl = null,
        int limit = 20,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (nextUrl is not null)
            {
                return ZhihuJson.Page(
                    await session.GetJsonAsync(NormalizeNextUrl(nextUrl), cancellationToken, signFirst: true).ConfigureAwait(false),
                    e => ZhihuJson.Comment(e, parser));
            }

            var id = Uri.EscapeDataString(rootCommentId);
            string[] endpoints =
            [
                $"/api/v4/comment_v5/comment/{id}/child_comment?limit={limit}&order_by=ts",
                $"/api/v4/comments/{id}/child_comments?limit={limit}"
            ];

            ZhihuApiException? lastException = null;
            foreach (var endpoint in endpoints)
            {
                try
                {
                    return ZhihuJson.Page(
                        await session.GetJsonAsync(endpoint, cancellationToken, signFirst: true).ConfigureAwait(false),
                        e => ZhihuJson.Comment(e, parser));
                }
                catch (ZhihuApiException ex) when (ShouldFallback(ex))
                {
                    lastException = ex;
                }
            }

            if (lastException is not null)
            {
                if (lastException.Kind == ZhihuErrorKind.NotFound)
                    return new(Array.Empty<ZhihuComment>(), true, null);
                ExceptionDispatchInfo.Capture(lastException).Throw();
            }

            return new(Array.Empty<ZhihuComment>(), true, null);
        }
        catch (ZhihuApiException ex) when (ex.Kind == ZhihuErrorKind.NotFound)
        {
            return new(Array.Empty<ZhihuComment>(), true, null);
        }
    }

    public async Task<ZhihuComment> PostCommentAsync(ZhihuContentKind targetKind, string targetId, string content,
        string? replyCommentId = null, CancellationToken cancellationToken = default)
    {
        var resource = Resource(targetKind);
        var endpoint = replyCommentId is null ? "root_comment" : "child_comment";
        object body = replyCommentId is null
            ? new { content }
            : new { content, reply_comment_id = replyCommentId };
        var result = await session.PostJsonAsync($"/api/v4/comment_v5/{resource}/{Uri.EscapeDataString(targetId)}/{endpoint}",
            body, cancellationToken).ConfigureAwait(false);
        return ZhihuJson.Comment(result.Get("data").ValueKind == System.Text.Json.JsonValueKind.Object ? result.Get("data") : result, parser);
    }
}
