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
        _ => throw new ArgumentException("Comments are supported for answers and articles.", nameof(kind))
    };

    public async Task<ZhihuPagedResult<ZhihuComment>> GetCommentsAsync(ZhihuContentKind targetKind, string targetId,
        string? nextUrl = null, int limit = 20, CancellationToken cancellationToken = default)
    {
        var resource = Resource(targetKind);
        var id = Uri.EscapeDataString(targetId);
        try
        {
            try
            {
                return ZhihuJson.Page(await session.GetJsonAsync(nextUrl ??
                    $"/api/v4/comment_v5/{resource}/{id}/root_comment?order_by=score&limit={limit}",
                    cancellationToken).ConfigureAwait(false), e => ZhihuJson.Comment(e, parser));
            }
            catch (ZhihuApiException ex) when (nextUrl is null && ex.HttpStatusCode is 403 or 404)
            {
                return ZhihuJson.Page(await session.GetJsonAsync($"/api/v4/{resource}/{id}/comments?limit={limit}",
                    cancellationToken).ConfigureAwait(false), e => ZhihuJson.Comment(e, parser));
            }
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
