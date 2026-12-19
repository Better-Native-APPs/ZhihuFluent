namespace ZhihuKernel.Abstractions.Models;

public enum ZhihuContentKind
{
    Answer,
    Article,
    Question,
    Pin
}

public enum ZhihuVoteType
{
    Neutral,
    Up,
    Down
}

public enum QrScanStatus
{
    Waiting,
    ScannedPendingConfirm,
    Confirmed,
    Expired,
    RiskBlocked
}

public sealed record ZhihuSessionCookies(
    string Zc0,
    string Dc0,
    string Xsrf,
    IReadOnlyDictionary<string, string>? Extra = null)
{
    public bool HasAuthToken => !string.IsNullOrWhiteSpace(Zc0);
}

public sealed record ZhihuUser(
    string Id,
    string UrlToken,
    string Name,
    string Headline,
    string AvatarUrl,
    int FollowerCount = 0,
    int FollowingCount = 0,
    int AnswerCount = 0,
    int ArticlesCount = 0,
    int VoteupCount = 0);

public sealed record ZhihuFeedItem(
    string Id,
    ZhihuContentKind Kind,
    string Title,
    string Excerpt,
    string RawHtml,
    string QuestionId,
    string TargetId,
    ZhihuUser Author,
    int VoteupCount,
    int CommentCount,
    int ThanksCount,
    DateTimeOffset CreatedTime,
    DateTimeOffset UpdatedTime,
    string? ThumbnailUrl = null,
    string? ActionText = null,
    IReadOnlyList<string>? Topics = null,
    ZhihuVoteType UserVote = ZhihuVoteType.Neutral);

public sealed record ZhihuHotItem(
    int Rank,
    string Id,
    string QuestionId,
    string Title,
    string Excerpt,
    string DetailText,
    string? ThumbnailUrl,
    int AnswerCount,
    string? CardLabel = null);

public sealed record ZhihuQuestionDetail(
    string Id,
    string Title,
    string DetailHtml,
    ZhihuDocument DetailDocument,
    int AnswerCount,
    int FollowerCount,
    int VisitCount,
    IReadOnlyList<string> Topics,
    int CommentCount = 0,
    bool IsFollowing = false);

public sealed record ZhihuSegmentMark(
    int StartIndex,
    int EndIndex,
    int LikeCount,
    int CommentCount,
    bool IsLiked,
    IReadOnlyList<string> SegmentIds,
    bool IsSpan = false);

public sealed record ZhihuSegmentInfo(
    string Pid,
    string Text,
    IReadOnlyList<ZhihuSegmentMark> Marks);

public sealed record ZhihuAnswerDetail(
    string Id,
    string QuestionId,
    string QuestionTitle,
    int QuestionAnswerCount,
    ZhihuUser Author,
    string RawHtml,
    ZhihuDocument Document,
    int VoteupCount,
    int CommentCount,
    DateTimeOffset CreatedTime,
    DateTimeOffset UpdatedTime,
    IReadOnlyList<string> Topics,
    ZhihuVoteType UserVote = ZhihuVoteType.Neutral,
    string? IpInfo = null,
    bool IsThanked = false,
    IReadOnlyList<ZhihuSegmentInfo>? SegmentInfos = null);

public sealed record ZhihuArticleDetail(
    string Id,
    string Title,
    ZhihuUser Author,
    string RawHtml,
    ZhihuDocument Document,
    int VoteupCount,
    int CommentCount,
    DateTimeOffset CreatedTime,
    DateTimeOffset UpdatedTime,
    IReadOnlyList<string> Topics,
    string? IpInfo = null,
    bool IsLiked = false,
    IReadOnlyList<ZhihuSegmentInfo>? SegmentInfos = null);

public sealed record ZhihuVideoStream(string VideoId, string PlayUrl, string? Quality = null, string? PosterUrl = null, string? Title = null, double DurationSeconds = 0);

public sealed record ZhihuComment(
    string Id,
    ZhihuUser Author,
    string Content,
    int LikeCount,
    bool IsLiked,
    DateTimeOffset CreatedTime,
    string? ReplyToAuthor = null,
    int ChildCommentCount = 0,
    IReadOnlyList<ZhihuComment>? ChildComments = null,
    string? RawHtml = null,
    string? IpLocation = null);

public sealed record ZhihuCollection(
    string Id,
    string Title,
    string Description,
    int ItemCount,
    int FollowerCount,
    bool IsPublic);

public sealed record ZhihuNotificationItem(
    string Id,
    string Type,
    string Title,
    string Summary,
    string? TargetUrl,
    string? TargetId,
    ZhihuContentKind TargetKind,
    DateTimeOffset CreatedTime,
    bool IsRead,
    string? RawHtml = null);

public sealed record ZhihuPagedResult<T>(
    IReadOnlyList<T> Items,
    bool IsEnd,
    string? NextUrl,
    int? TotalCount = null);

public sealed record QrLoginSession(
    string Token,
    string LoginLink,
    DateTimeOffset CreatedAt);

public sealed record QrPollResult(
    QrScanStatus Status,
    string? Message = null,
    ZhihuSessionCookies? Cookies = null,
    ZhihuUser? User = null,
    string? RedirectUrl = null);

public enum ZhihuCalloutKind
{
    Note,
    Tip,
    Important,
    Warning,
    Caution
}

public enum ZhihuTableAlignment
{
    Default,
    Left,
    Center,
    Right
}

public sealed record CalloutBlock(
    ZhihuCalloutKind Kind,
    string? Title,
    IReadOnlyList<ZhihuBlock> Blocks) : ZhihuBlock;

public sealed record TaskListItem(
    bool? IsChecked,
    IReadOnlyList<ZhihuBlock> Blocks,
    int IndentLevel = 0);

public sealed record TaskListBlock(
    IReadOnlyList<TaskListItem> Items) : ZhihuBlock;

public sealed record OrderedListBlock(
    int StartNumber,
    IReadOnlyList<IReadOnlyList<ZhihuBlock>> Items) : ZhihuBlock;

public sealed record RichTableCell(
    IReadOnlyList<ZhihuInline> Inlines,
    string PlainText);

public sealed record RichTableBlock(
    IReadOnlyList<IReadOnlyList<RichTableCell>> Headers,
    IReadOnlyList<IReadOnlyList<RichTableCell>> Rows,
    IReadOnlyList<ZhihuTableAlignment> Alignments) : ZhihuBlock;

public sealed record FootnoteEntry(
    string Id,
    string Label,
    IReadOnlyList<ZhihuInline> Inlines,
    string? Url = null);

public sealed record FootnotesBlock(
    IReadOnlyList<FootnoteEntry> Entries) : ZhihuBlock;

public sealed record DetailsBlock(
    IReadOnlyList<ZhihuInline> Summary,
    IReadOnlyList<ZhihuBlock> Blocks,
    bool IsOpen = false) : ZhihuBlock;

public sealed record HighlightInline(IReadOnlyList<ZhihuInline> Children) : ZhihuInline;

public sealed record SuperscriptInline(IReadOnlyList<ZhihuInline> Children) : ZhihuInline;

public sealed record SubscriptInline(IReadOnlyList<ZhihuInline> Children) : ZhihuInline;

public sealed record UnderlineInline(IReadOnlyList<ZhihuInline> Children) : ZhihuInline;

public sealed record KeyboardInline(string Key) : ZhihuInline;

public sealed record FootnoteRefInline(
    string Id,
    string Label,
    string? CitationText = null,
    string? Url = null) : ZhihuInline;

public sealed record ImageInline(
    string Url,
    string? Alt = null) : ZhihuInline;

public enum ZhihuLinkTargetKind
{
    External,
    Answer,
    Question,
    Article,
    Search
}

public sealed record ZhihuLinkTarget(
    ZhihuLinkTargetKind Kind,
    string IdOrQuery,
    string? SecondaryId = null,
    string NormalizedUrl = "");
