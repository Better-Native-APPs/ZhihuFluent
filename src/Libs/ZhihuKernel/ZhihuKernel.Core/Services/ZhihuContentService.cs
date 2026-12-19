using ZhihuKernel.Abstractions;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;
using ZhihuKernel.Core.Http;

namespace ZhihuKernel.Core.Services;

public sealed class ZhihuContentService(ZhihuHttpSession session, IZhihuDocumentParser parser) : IZhihuContentService
{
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
