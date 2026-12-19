using System.Text.Json;
using System.Text.Json.Serialization;

namespace ZhihuFluent.App.Services;

public enum ReadLayoutMode { ProgressiveSplit, AlwaysSplit, InlineExpand }
public enum ThemeMode { System, Light, Dark }

public sealed record AppSettings
{
    public int SettingsVersion { get; init; } = 2;
    public ReadLayoutMode ReadLayoutMode { get; init; } = ReadLayoutMode.ProgressiveSplit;
    public ThemeMode ThemeMode { get; init; } = ThemeMode.System;
    public double FontSize { get; init; } = 16;
    public double LineHeight { get; init; } = 28;
    public double ReadingWidth { get; init; } = 820;
    public bool UseSerifFont { get; init; }
    public bool CollapseImagesByDefault { get; init; } = false;
    public bool MinimizeToTrayOnClose { get; init; } = true;
    public bool EnableToastNotifications { get; init; } = true;
    public int PollIntervalMinutes { get; init; } = 5;
}

public sealed class AppSettingsService
{
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string DataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ZhihuFluent");
    private readonly string _path = Path.Combine(DataDirectory, "settings.json");
    public AppSettings Current { get; private set; } = new();
    public string? LoadError { get; }
    public event EventHandler? Changed;

    public AppSettingsService()
    {
        try
        {
            if (File.Exists(_path))
            {
                var raw = File.ReadAllText(_path);
                var loaded = JsonSerializer.Deserialize<AppSettings>(raw, JsonOptions) ?? new();
                var hasVersion = raw.Contains("\"SettingsVersion\"", StringComparison.Ordinal);
                if (!hasVersion || loaded.SettingsVersion < 2)
                {
                    loaded = loaded with { SettingsVersion = 2, CollapseImagesByDefault = false };
                    Current = Normalize(loaded);
                    try { SaveFile(Current); } catch { }
                }
                else
                {
                    Current = Normalize(loaded);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            LoadError = $"设置读取失败，已使用默认设置：{ex.Message}";
        }
    }

    public void Update(AppSettings settings)
    {
        var normalized = Normalize(settings with { SettingsVersion = 2 });
        SaveFile(normalized);
        Current = normalized;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void SaveFile(AppSettings normalized)
    {
        Directory.CreateDirectory(DataDirectory);
        var temporaryPath = _path + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(normalized, JsonOptions));
        File.Move(temporaryPath, _path, overwrite: true);
    }

    private static AppSettings Normalize(AppSettings value) => value with
    {
        ReadLayoutMode = Enum.IsDefined(value.ReadLayoutMode) ? value.ReadLayoutMode : ReadLayoutMode.ProgressiveSplit,
        ThemeMode = Enum.IsDefined(value.ThemeMode) ? value.ThemeMode : ThemeMode.System,
        FontSize = double.IsFinite(value.FontSize) ? Math.Clamp(value.FontSize, 12, 32) : 16,
        LineHeight = double.IsFinite(value.LineHeight) ? Math.Clamp(value.LineHeight, 20, 60) : 28,
        ReadingWidth = double.IsFinite(value.ReadingWidth) ? Math.Clamp(value.ReadingWidth, 480, 1100) : 820,
        PollIntervalMinutes = Math.Clamp(value.PollIntervalMinutes, 2, 60)
    };
}
