using System.Text.Json;
using ZhihuKernel.Abstractions;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;
using ZhihuKernel.Core.Http;

namespace ZhihuKernel.Core.Services;

public sealed class ZhihuHotService(ZhihuHttpSession session, IZhihuDocumentParser parser) : IZhihuHotService
{
    public async Task<IReadOnlyList<ZhihuHotItem>> GetHotListAsync(int limit = 50, CancellationToken cancellationToken = default)
    {
        string[] routes =
        [
            $"https://api.zhihu.com/topstory/hot-list?limit={limit}",
            $"https://www.zhihu.com/api/v3/feed/topstory/hot-lists/total?limit={limit}",
            $"https://www.zhihu.com/api/v4/creators/rank/hot?domain=0&limit={limit}"
        ];
        ZhihuApiException? failure = null;
        for (var route = 0; route < routes.Length; route++)
        {
            try
            {
                var root = await session.GetJsonAsync(routes[route], cancellationToken).ConfigureAwait(false);
                var items = root.Data().Select((entry, index) => Hot(entry, index + 1)).ToArray();
                if (items.Length > 0 || route == routes.Length - 1)
                    return items;
            }
            catch (ZhihuApiException ex) when (route < routes.Length - 1)
            {
                failure = ex;
            }
        }
        throw failure!;
    }

    private ZhihuHotItem Hot(JsonElement entry, int rank)
    {
        var target = ZhihuJson.Target(entry);
        var question = target.Get("question");
        var link = ZhihuJson.First(target.Get("link").Text("url"), target.Text("url"));
        var id = ZhihuJson.First(question.Text("id"), target.Text("id"), link.Split('?', '#')[0].Split('/').LastOrDefault() ?? "");
        return new(rank, ZhihuJson.First(entry.Text("id"), id), id,
            ZhihuJson.First(target.Get("title_area").Text("text"), question.Text("title"), target.Text("title")),
            parser.ExtractPlainText(ZhihuJson.First(target.Get("excerpt_area").Text("text"), target.Text("excerpt"))),
            ZhihuJson.First(target.Get("metrics_area").Text("text"), entry.Text("detail_text"), target.Text("detail_text"), entry.Text("hot_value")),
            ZhihuJson.Optional(ZhihuJson.ImageUrl(ZhihuJson.First(target.Get("image_area").Text("url"), target.Text("thumbnail"),
                entry.Get("children").Elements().FirstOrDefault().Text("thumbnail")))),
            target.Number("answer_count") == 0 ? question.Number("answer_count") : target.Number("answer_count"),
            ZhihuJson.Optional(ZhihuJson.First(entry.Text("card_label"), entry.Get("label").Text("text"))));
    }
}
