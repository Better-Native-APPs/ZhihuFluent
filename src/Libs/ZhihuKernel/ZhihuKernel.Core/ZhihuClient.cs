using ZhihuKernel.Abstractions.Services;

namespace ZhihuKernel.Core;

public sealed class ZhihuClient(
    IZhihuAuthService auth,
    IZhihuFeedService feed,
    IZhihuHotService hot,
    IZhihuContentService content,
    IZhihuCommentService comments,
    IZhihuSearchService search,
    IZhihuCollectionService collections,
    IZhihuNotificationService notifications,
    IZhihuDocumentParser documentParser) : IZhihuClient
{
    public IZhihuAuthService Auth { get; } = auth;
    public IZhihuFeedService Feed { get; } = feed;
    public IZhihuHotService Hot { get; } = hot;
    public IZhihuContentService Content { get; } = content;
    public IZhihuCommentService Comments { get; } = comments;
    public IZhihuSearchService Search { get; } = search;
    public IZhihuCollectionService Collections { get; } = collections;
    public IZhihuNotificationService Notifications { get; } = notifications;
    public IZhihuDocumentParser DocumentParser { get; } = documentParser;
}
