using System.Text.Json;
using ZhihuKernel.Abstractions.Models;

namespace ZhihuFluent.App.Services;

/// <summary>Local reading bookmarks; cloud collections remain owned by the kernel.</summary>
public sealed class LocalBookmarkService
{
    private readonly string _path = Path.Combine(AppSettingsService.DataDirectory, "bookmarks.json");
    private List<ZhihuFeedItem> _items = [];
    public IReadOnlyList<ZhihuFeedItem> Items => _items;
    public string? LoadError { get; }

    public LocalBookmarkService()
    {
        try
        {
            if (File.Exists(_path))
                _items = JsonSerializer.Deserialize<List<ZhihuFeedItem>>(File.ReadAllText(_path), AppSettingsService.JsonOptions) ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            LoadError = $"本地收藏读取失败：{ex.Message}";
        }
    }

    public bool Contains(ZhihuFeedItem item) => _items.Any(x => x.Kind == item.Kind && x.TargetId == item.TargetId);

    public bool Toggle(ZhihuFeedItem item)
    {
        var updated = _items.ToList();
        var existing = updated.FindIndex(x => x.Kind == item.Kind && x.TargetId == item.TargetId);
        if (existing >= 0) updated.RemoveAt(existing);
        else updated.Insert(0, item);
        Directory.CreateDirectory(AppSettingsService.DataDirectory);
        File.WriteAllText(_path + ".tmp", JsonSerializer.Serialize(updated, AppSettingsService.JsonOptions));
        File.Move(_path + ".tmp", _path, overwrite: true);
        _items = updated;
        return existing < 0;
    }
}
