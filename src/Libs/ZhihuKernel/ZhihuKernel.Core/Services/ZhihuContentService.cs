using ZhihuKernel.Abstractions;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;
using ZhihuKernel.Core.Http;

namespace ZhihuKernel.Core.Services;

public sealed class ZhihuContentService(ZhihuHttpSession session, IZhihuDocumentParser parser) : IZhihuContentService
{
    private const string AnswerInclude =
        "content,voteup_count,comment_count,thanks_count,created_time,updated_time,ip_info," +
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
        try
        {
            return ZhihuJson.Article(await session.GetJsonAsync($"/api/v4/articles/{Uri.EscapeDataString(articleId)}",
                cancellationToken).ConfigureAwait(false), parser);
        }
        catch (ZhihuApiException ex) when (ex.HttpStatusCode is 401 or 403 or 404)
        {
            return ZhihuJson.Article(await session.GetJsonAsync($"https://zhuanlan.zhihu.com/api/articles/{Uri.EscapeDataString(articleId)}",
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
}
