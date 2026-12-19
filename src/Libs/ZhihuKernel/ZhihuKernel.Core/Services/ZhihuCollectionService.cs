using ZhihuKernel.Abstractions;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;
using ZhihuKernel.Core.Http;

namespace ZhihuKernel.Core.Services;

public sealed class ZhihuCollectionService(ZhihuHttpSession session, IZhihuAuthService auth, IZhihuDocumentParser parser) : IZhihuCollectionService
{
    public async Task<ZhihuPagedResult<ZhihuCollection>> GetMyCollectionsAsync(int offset = 0, int limit = 20, CancellationToken cancellationToken = default)
    {
        var user = auth.CurrentUser ?? throw new ZhihuApiException(ZhihuErrorKind.Unauthorized, "请先登录后查看收藏夹。");
        return ZhihuJson.Page(await session.GetJsonAsync(
            $"/api/v4/members/{Uri.EscapeDataString(user.UrlToken)}/favlists?offset={offset}&limit={limit}",
            cancellationToken).ConfigureAwait(false), e => new ZhihuCollection(e.Text("id"), e.Text("title"),
                e.Text("description"), e.Number("item_count"), e.Number("follower_count"), e.Flag("is_public")));
    }

    public async Task<ZhihuPagedResult<ZhihuFeedItem>> GetCollectionItemsAsync(string collectionId, int offset = 0, int limit = 20, CancellationToken cancellationToken = default) =>
        ZhihuJson.Page(await session.GetJsonAsync($"/api/v4/collections/{Uri.EscapeDataString(collectionId)}/items?offset={offset}&limit={limit}",
            cancellationToken).ConfigureAwait(false), e => ZhihuJson.Feed(e, parser));
}
