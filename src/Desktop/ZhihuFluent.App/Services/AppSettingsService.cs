using System.Text.Json;
using System.Text.Json.Serialization;

namespace ZhihuFluent.App.Services;

public enum ReadLayoutMode { ProgressiveSplit, AlwaysSplit, InlineExpand }
public enum ThemeMode { System, Light, Dark }

public sealed record AppSettings
{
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
                Current = Normalize(JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_path), JsonOptions) ?? new());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            LoadError = $"设置读取失败，已使用默认设置：{ex.Message}";
        }
    }

    public void Update(AppSettings settings)
    {
        var normalized = Normalize(settings);
        Directory.CreateDirectory(DataDirectory);
        var temporaryPath = _path + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(normalized, JsonOptions));
        File.Move(temporaryPath, _path, overwrite: true);
        Current = normalized;
        Changed?.Invoke(this, EventArgs.Empty);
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
