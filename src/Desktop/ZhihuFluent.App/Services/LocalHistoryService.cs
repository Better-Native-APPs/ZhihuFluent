using System.Text.Json;
using ZhihuKernel.Abstractions.Models;

namespace ZhihuFluent.App.Services;

/// <summary>Local reading history persisted atomically under %LocalAppData%\ZhihuFluent\history.json.</summary>
public sealed class LocalHistoryService
{
    private const int MaxEntries = 200;

    private readonly string _path = Path.Combine(AppSettingsService.DataDirectory, "history.json");
    private readonly object _gate = new();
    private List<ZhihuFeedItem> _items = [];

    public IReadOnlyList<ZhihuFeedItem> Items => _items;
    public string? LoadError { get; }
    public event EventHandler? Changed;

    public LocalHistoryService()
    {
        try
        {
            if (File.Exists(_path))
            {
                var loaded = JsonSerializer.Deserialize<List<ZhihuFeedItem>>(File.ReadAllText(_path), AppSettingsService.JsonOptions) ?? [];
                if (loaded.Count > MaxEntries)
                    loaded.RemoveRange(MaxEntries, loaded.Count - MaxEntries);
                _items = loaded;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            LoadError = $"本地浏览历史读取失败：{ex.Message}";
        }
    }

    public void Record(ZhihuFeedItem item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.TargetId))
            return;

        var stamped = item with
        {
            ActionText = $"{DateTimeOffset.Now.ToLocalTime():MM-dd HH:mm} 阅读"
        };

        lock (_gate)
        {
            var updated = _items.ToList();
            var existing = updated.FindIndex(x =>
                x.Kind == stamped.Kind &&
                string.Equals(x.TargetId, stamped.TargetId, StringComparison.Ordinal));
            if (existing >= 0)
                updated.RemoveAt(existing);

            updated.Insert(0, stamped);
            if (updated.Count > MaxEntries)
                updated.RemoveRange(MaxEntries, updated.Count - MaxEntries);

            SaveLocked(updated);
            _items = updated;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Remove(ZhihuFeedItem item)
    {
        if (item is null)
            return;

        var removed = false;
        lock (_gate)
        {
            var updated = _items.ToList();
            var existing = updated.FindIndex(x =>
                x.Kind == item.Kind &&
                string.Equals(x.TargetId, item.TargetId, StringComparison.Ordinal));
            if (existing >= 0)
            {
                updated.RemoveAt(existing);
                SaveLocked(updated);
                _items = updated;
                removed = true;
            }
        }

        if (removed)
            Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Clear()
    {
        var hadItems = false;
        lock (_gate)
        {
            if (_items.Count > 0)
            {
                var empty = new List<ZhihuFeedItem>();
                SaveLocked(empty);
                _items = empty;
                hadItems = true;
            }
        }

        if (hadItems)
            Changed?.Invoke(this, EventArgs.Empty);
    }

    private void SaveLocked(List<ZhihuFeedItem> entries)
    {
        try
        {
            Directory.CreateDirectory(AppSettingsService.DataDirectory);
            var tempPath = _path + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(entries, AppSettingsService.JsonOptions));
            File.Move(tempPath, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Keep in-memory history functional even if disk persistence is temporarily blocked.
        }
    }
}
