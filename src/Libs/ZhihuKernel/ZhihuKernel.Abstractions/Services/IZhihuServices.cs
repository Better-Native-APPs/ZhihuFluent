using ZhihuKernel.Abstractions.Models;

namespace ZhihuKernel.Abstractions.Services;

public interface IZhihuCookieStore
{
    Task<ZhihuSessionCookies?> LoadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(ZhihuSessionCookies cookies, CancellationToken cancellationToken = default);
    Task ClearAsync(CancellationToken cancellationToken = default);
}

public interface IZhihuDocumentParser
{
    ZhihuDocument Parse(string html);
    string ExtractPlainText(string html, int maxLength = 220);
}

public interface IZhihuAuthService
{
    ZhihuUser? CurrentUser { get; }
    bool IsAuthenticated { get; }
    event EventHandler<ZhihuUser?>? AuthStateChanged;
    event EventHandler? SessionExpired;

    Task<ZhihuUser?> TryRestoreSessionAsync(CancellationToken cancellationToken = default);
    Task<ZhihuUser> GetCurrentUserAsync(CancellationToken cancellationToken = default);
    Task<bool> RefreshSessionAsync(CancellationToken cancellationToken = default);
    void ApplyPreLoginCookies(string rawCookieHeader);
    Task<ZhihuUser> CompleteWebSignInAsync(string rawCookieHeader, CancellationToken cancellationToken = default);
    Task<QrLoginSession> CreateQrLoginAsync(CancellationToken cancellationToken = default);
    Task<QrPollResult> PollQrLoginAsync(QrLoginSession session, CancellationToken cancellationToken = default);
    Task<byte[]?> GetSignInCaptchaImageAsync(CancellationToken cancellationToken = default);
    Task<ZhihuUser> SignInWithPasswordAsync(string username, string password, string? captchaText = null, CancellationToken cancellationToken = default);
    Task SendSmsCodeAsync(string phoneNumber, string? captchaText = null, CancellationToken cancellationToken = default);
    Task<ZhihuUser> SignInWithSmsAsync(string phoneNumber, string smsCode, CancellationToken cancellationToken = default);
    Task<ZhihuUser> SignInWithCookieStringAsync(string rawCookieHeader, CancellationToken cancellationToken = default);
    ZhihuSessionCookies ExportCookies();
    Task SignOutAsync(CancellationToken cancellationToken = default);
}

public interface IZhihuFeedService
{
    Task<ZhihuPagedResult<ZhihuFeedItem>> GetRecommendFeedAsync(string? nextUrl = null, int limit = 15, CancellationToken cancellationToken = default);
    Task<ZhihuPagedResult<ZhihuFeedItem>> GetFollowingFeedAsync(string? nextUrl = null, int limit = 15, CancellationToken cancellationToken = default);
}

public interface IZhihuHotService
{
    Task<IReadOnlyList<ZhihuHotItem>> GetHotListAsync(int limit = 50, CancellationToken cancellationToken = default);
}

public interface IZhihuContentService
{
    Task<ZhihuQuestionDetail> GetQuestionAsync(string questionId, CancellationToken cancellationToken = default);
    Task<ZhihuAnswerDetail> GetAnswerAsync(string answerId, CancellationToken cancellationToken = default);
    Task<ZhihuPagedResult<ZhihuAnswerDetail>> GetQuestionAnswersAsync(string questionId, int offset = 0, int limit = 10, string sortBy = "default", CancellationToken cancellationToken = default);
    Task<ZhihuArticleDetail> GetArticleAsync(string articleId, CancellationToken cancellationToken = default);
    Task<ZhihuVideoStream?> GetVideoStreamAsync(string videoId, CancellationToken cancellationToken = default);
    Task<ZhihuPagedResult<ZhihuFeedItem>> GetMemberAnswersAsync(string urlToken, int offset = 0, int limit = 15, CancellationToken cancellationToken = default);
    Task<ZhihuPagedResult<ZhihuFeedItem>> GetMemberArticlesAsync(string urlToken, int offset = 0, int limit = 15, CancellationToken cancellationToken = default);
    Task<bool> VoteAnswerAsync(string answerId, ZhihuVoteType voteType, CancellationToken cancellationToken = default);
    Task<bool> SetFollowMemberAsync(string urlToken, bool follow, CancellationToken cancellationToken = default);
    Task<bool> ThankAnswerAsync(string answerId, bool thank, CancellationToken cancellationToken = default);
    Task<bool> SetFollowQuestionAsync(string questionId, bool follow, CancellationToken cancellationToken = default);
    Task<bool> VoteGoodQuestionAsync(string questionId, bool good, CancellationToken cancellationToken = default);
    Task<string?> SetSegmentReactionAsync(
        ZhihuContentKind targetKind,
        string targetId,
        string paragraphId,
        int startOffset,
        int endOffset,
        string content,
        IReadOnlyList<string>? segmentIds,
        bool like,
        CancellationToken cancellationToken = default);
}

public interface IZhihuCommentService
{
    Task<ZhihuPagedResult<ZhihuComment>> GetCommentsAsync(
        ZhihuContentKind targetKind,
        string targetId,
        string? nextUrl = null,
        int limit = 20,
        string orderBy = "score",
        CancellationToken cancellationToken = default);

    Task<ZhihuPagedResult<ZhihuComment>> GetSegmentCommentsAsync(
        ZhihuContentKind targetKind,
        string targetId,
        string segmentId,
        string? nextUrl = null,
        int limit = 20,
        string orderBy = "score",
        CancellationToken cancellationToken = default);

    Task<ZhihuPagedResult<ZhihuComment>> GetChildCommentsAsync(
        string rootCommentId,
        string? nextUrl = null,
        int limit = 20,
        CancellationToken cancellationToken = default);

    Task<ZhihuComment> PostCommentAsync(
        ZhihuContentKind targetKind,
        string targetId,
        string content,
        string? replyCommentId = null,
        CancellationToken cancellationToken = default);
}

public interface IZhihuSearchService
{
    Task<ZhihuPagedResult<ZhihuFeedItem>> SearchAsync(
        string query,
        int offset = 0,
        int limit = 15,
        CancellationToken cancellationToken = default);
}

public interface IZhihuCollectionService
{
    Task<ZhihuPagedResult<ZhihuCollection>> GetMyCollectionsAsync(int offset = 0, int limit = 20, CancellationToken cancellationToken = default);
    Task<ZhihuPagedResult<ZhihuFeedItem>> GetCollectionItemsAsync(string collectionId, int offset = 0, int limit = 20, CancellationToken cancellationToken = default);
}

public interface IZhihuNotificationService
{
    Task<ZhihuPagedResult<ZhihuNotificationItem>> GetRecentNotificationsAsync(int offset = 0, int limit = 15, CancellationToken cancellationToken = default);
}

public interface IZhihuClient
{
    IZhihuAuthService Auth { get; }
    IZhihuFeedService Feed { get; }
    IZhihuHotService Hot { get; }
    IZhihuContentService Content { get; }
    IZhihuCommentService Comments { get; }
    IZhihuSearchService Search { get; }
    IZhihuCollectionService Collections { get; }
    IZhihuNotificationService Notifications { get; }
    IZhihuDocumentParser DocumentParser { get; }
}
