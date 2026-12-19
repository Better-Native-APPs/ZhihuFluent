using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;
using ZhihuKernel.Core.Http;

namespace ZhihuKernel.Core.Services;

public sealed class ZhihuSearchService(ZhihuHttpSession session, IZhihuDocumentParser parser) : IZhihuSearchService
{
    public async Task<ZhihuPagedResult<ZhihuFeedItem>> SearchAsync(string query, int offset = 0, int limit = 15, CancellationToken cancellationToken = default)
    {
        var result = await session.GetJsonAsync(
            $"/api/v4/search_v3?gk_version=gz-gaokao&t=general&q={Uri.EscapeDataString(query)}&correction=1&offset={offset}&limit={limit}&search_source=Normal",
            cancellationToken).ConfigureAwait(false);
        var page = ZhihuJson.Page(result, e => ZhihuJson.Feed(e, parser),
            e => e.Text("type") is not ("search_hot_query" or "wiki_box" or "kfc" or "ad") &&
                ZhihuJson.Target(e).Text("type") is not ("search_hot_query" or "wiki_box" or "kfc" or "ad"));
        var items = page.Items
            .Where(item => !string.IsNullOrWhiteSpace(item.Title) || !string.IsNullOrWhiteSpace(item.TargetId))
            .ToArray();
        return page with { Items = items };
    }
}
