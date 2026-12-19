using System.Text.Json;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;
using ZhihuKernel.Core.Http;

namespace ZhihuKernel.Core.Services;

public sealed class ZhihuNotificationService(ZhihuHttpSession session, IZhihuDocumentParser parser) : IZhihuNotificationService
{
    public async Task<ZhihuPagedResult<ZhihuNotificationItem>> GetRecentNotificationsAsync(int offset = 0, int limit = 15, CancellationToken cancellationToken = default) =>
        ZhihuJson.Page(await session.GetJsonAsync($"/api/v4/notifications/v2/recent?limit={limit}&entry_name=all&offset={offset}",
            cancellationToken).ConfigureAwait(false), Notification);

    private ZhihuNotificationItem Notification(JsonElement value)
    {
        var target = value.Get("target");
        var content = value.Get("content");
        var rawHtml = ZhihuJson.First(
            content.Text("html"),
            content.Text("text"),
            value.Text("summary"),
            content.ValueKind == JsonValueKind.String ? content.Text() : "");
        return new(
            value.Text("id"),
            value.Text("type"),
            parser.ExtractPlainText(ZhihuJson.First(value.Text("title"), content.Text("title"))),
            parser.ExtractPlainText(ZhihuJson.First(
                content.Text("text"),
                value.Text("summary"),
                content.ValueKind == JsonValueKind.String ? content.Text() : "",
                content.Text("html"))),
            ZhihuJson.Optional(ZhihuJson.First(target.Text("url"), value.Text("target_url"))),
            ZhihuJson.Optional(ZhihuJson.First(target.Text("id"), value.Text("target_id"))),
            ZhihuJson.Kind(ZhihuJson.First(target.Text("type"), value.Text("target_type"))),
            value.Time("created_time"),
            value.Flag("is_read") || value.Flag("read"),
            ZhihuJson.Optional(rawHtml));
    }
}
