using ZhihuKernel.Abstractions;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;
using ZhihuKernel.Core.Http;

namespace ZhihuKernel.Core.Services;

public sealed class ZhihuFeedService(ZhihuHttpSession session, IZhihuDocumentParser parser) : IZhihuFeedService
{
    public async Task<ZhihuPagedResult<ZhihuFeedItem>> GetRecommendFeedAsync(string? nextUrl = null, int limit = 15, CancellationToken cancellationToken = default)
    {
        var appUrl = $"https://api.zhihu.com/topstory/recommend?limit={limit}";
        if (!session.HasAuthToken && (nextUrl is null || new Uri(new Uri("https://www.zhihu.com"), nextUrl).Host != "api.zhihu.com"))
            return ZhihuJson.Page(await session.GetJsonAsync(appUrl, cancellationToken).ConfigureAwait(false), e => ZhihuJson.Feed(e, parser), ZhihuJson.IsReadableFeedEntry);
        try
        {
            var root = await session.GetJsonAsync(nextUrl ??
                $"https://www.zhihu.com/api/v3/feed/topstory/recommend?page_number=1&limit={limit}&action=down&desktop=true", cancellationToken).ConfigureAwait(false);
            return ZhihuJson.Page(root, e => ZhihuJson.Feed(e, parser), ZhihuJson.IsReadableFeedEntry);
        }
        catch (ZhihuApiException ex) when (ex.HttpStatusCode is 401 or 403)
        {
            return ZhihuJson.Page(await session.GetJsonAsync(appUrl, cancellationToken).ConfigureAwait(false), e => ZhihuJson.Feed(e, parser), ZhihuJson.IsReadableFeedEntry);
        }
    }

    public async Task<ZhihuPagedResult<ZhihuFeedItem>> GetFollowingFeedAsync(string? nextUrl = null, int limit = 15, CancellationToken cancellationToken = default) =>
        ZhihuJson.Page(await session.GetJsonAsync(nextUrl ?? $"https://www.zhihu.com/api/v3/moments?limit={limit}&desktop=true",
            cancellationToken).ConfigureAwait(false), e => ZhihuJson.Feed(e, parser), ZhihuJson.IsReadableFeedEntry);
}
