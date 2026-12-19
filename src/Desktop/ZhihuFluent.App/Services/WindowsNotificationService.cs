using System.Text.Json;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;

namespace ZhihuFluent.App.Services;

public sealed class WindowsNotificationService : IDisposable
{
    private readonly IZhihuAuthService _auth;
    private readonly IZhihuNotificationService _notifications;
    private readonly AppSettingsService _settings;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly string _ledgerPath = Path.Combine(AppSettingsService.DataDirectory, "notified-ids.json");
    private readonly HashSet<string> _notified = new(StringComparer.Ordinal);
    private CancellationTokenSource? _pollCancellation;
    private CancellationTokenSource? _sessionCancellation;
    private Task? _pollTask;
    private MainWindow? _window;
    private bool _registered;
    private bool _disposed;
    private bool _ledgerAvailable = true;
    private int _pollInterval;
    private bool _toastsEnabled;
    public string? LastError { get; private set; }
    public int UnreadCount { get; private set; }
    public event EventHandler? Updated;

    public WindowsNotificationService(IZhihuAuthService auth, IZhihuNotificationService notifications, AppSettingsService settings)
    {
        _auth = auth;
        _notifications = notifications;
        _settings = settings;
        try
        {
            if (File.Exists(_ledgerPath))
                _notified.UnionWith(JsonSerializer.Deserialize<string[]>(File.ReadAllText(_ledgerPath)) ?? []);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Do not re-notify old items if the durable deduplication ledger cannot be read.
            LastError = $"通知去重记录读取失败，推送已暂停：{ex.Message}";
            _ledgerAvailable = false;
        }
    }

    public void Start(MainWindow window)
    {
        if (_disposed || _window is not null || !_auth.IsAuthenticated) return;
        _window = window;
        _sessionCancellation = new CancellationTokenSource();
        if (!_ledgerAvailable) window.ShowNotice("推送已暂停", LastError ?? "通知去重记录不可用。");
        try
        {
            AppNotificationManager.Default.NotificationInvoked += OnNotificationInvoked;
            AppNotificationManager.Default.Register();
            _registered = true;
        }
        catch (Exception ex)
        {
            LastError = $"Windows 通知注册不可用：{ex.Message}";
            window.ShowNotice("Windows 推送不可用", LastError);
        }
        _settings.Changed += OnSettingsChanged;
        _auth.AuthStateChanged += OnAuthStateChanged;
        RestartPolling();
    }

    private void OnSettingsChanged(object? sender, EventArgs args)
    {
        if (_pollInterval != _settings.Current.PollIntervalMinutes ||
            _toastsEnabled != _settings.Current.EnableToastNotifications)
            RestartPolling();
    }
    private void OnAuthStateChanged(object? sender, ZhihuUser? user) => RestartPolling();

    private void RestartPolling()
    {
        _pollCancellation?.Cancel();
        _pollCancellation?.Dispose();
        _pollCancellation = null;
        _pollInterval = _settings.Current.PollIntervalMinutes;
        _toastsEnabled = _settings.Current.EnableToastNotifications;
        if (_disposed || _window is null || _sessionCancellation is null ||
            !_auth.IsAuthenticated || !_settings.Current.EnableToastNotifications) return;
        _pollCancellation = CancellationTokenSource.CreateLinkedTokenSource(_sessionCancellation.Token);
        _pollTask = PollAsync(_pollCancellation.Token);
    }

    private async Task PollAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(_settings.Current.PollIntervalMinutes));
        try
        {
            await RefreshAsync(cancellationToken);
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                try { await RefreshAsync(cancellationToken); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    LastError = ex.Message;
                    RaiseUpdated();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            LastError = ex.Message;
            RaiseUpdated();
        }
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || _window is null || _sessionCancellation is null || !_auth.IsAuthenticated) return;
        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, _sessionCancellation.Token);
        cancellationToken = linkedCancellation.Token;
        await _refreshGate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = await _notifications.GetRecentNotificationsAsync(limit: 30, cancellationToken: cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            UnreadCount = page.Items.Count(x => !x.IsRead);
            if (_registered && _ledgerAvailable && _settings.Current.EnableToastNotifications)
            {
                var fresh = page.Items.Where(x => !x.IsRead && !_notified.Contains(x.Id))
                    .OrderByDescending(x => x.CreatedTime).Take(3).ToArray();
                // Commit before showing: crashes or sleep cannot cause repeated toasts after restart.
                foreach (var item in fresh) _notified.Add(item.Id);
                if (fresh.Length > 0) SaveLedger();
                foreach (var item in fresh)
                {
                    var builder = new AppNotificationBuilder()
                        .AddText(item.Title).AddText(item.Summary)
                        .AddArgument("targetId", item.TargetId ?? "")
                        .AddArgument("targetKind", item.TargetKind.ToString())
                        .AddArgument("targetUrl", item.TargetUrl ?? "");
                    AppNotificationManager.Default.Show(builder.BuildNotification());
                }
            }
            if (_ledgerAvailable && _registered) LastError = null;
            RaiseUpdated();
        }
        finally { _refreshGate.Release(); }
    }

    public bool SendTestNotification()
    {
        if (!_registered)
        {
            _window?.ShowNotice("Windows 推送不可用", LastError ?? "通知尚未注册。");
            return false;
        }
        try
        {
            AppNotificationManager.Default.Show(new AppNotificationBuilder()
                .AddText("ZhihuFluent").AddText("这是一条 Windows 原生测试通知。").AddArgument("test", "1").BuildNotification());
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            _window?.ShowNotice("测试推送失败", ex.Message);
            return false;
        }
    }

    private void SaveLedger()
    {
        Directory.CreateDirectory(AppSettingsService.DataDirectory);
        File.WriteAllText(_ledgerPath + ".tmp", JsonSerializer.Serialize(_notified));
        File.Move(_ledgerPath + ".tmp", _ledgerPath, overwrite: true);
    }

    private void RaiseUpdated()
    {
        var window = _window;
        window?.DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(window, _window)) Updated?.Invoke(this, EventArgs.Empty);
        });
    }

    private void OnNotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
    {
        var arguments = args.Arguments;
        var window = _window;
        if (window is null || _disposed) return;
        window.DispatcherQueue.TryEnqueue(async () =>
        {
            if (!ReferenceEquals(window, _window) || _disposed) return;
            try
            {
                window.RestoreWindow();
                if (arguments.TryGetValue("targetId", out var id) && !string.IsNullOrWhiteSpace(id) &&
                    arguments.TryGetValue("targetKind", out var kindText) &&
                    Enum.TryParse<ZhihuContentKind>(kindText, out var kind) &&
                    kind is ZhihuContentKind.Answer or ZhihuContentKind.Article or ZhihuContentKind.Question)
                    window.OpenTarget(kind, id);
                else if (arguments.TryGetValue("targetUrl", out var url) &&
                    Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http")
                    await Windows.System.Launcher.LaunchUriAsync(uri);
            }
            catch (Exception ex) { window.ShowNotice("无法打开通知", ex.Message); }
        });
    }

    public void Stop()
    {
        var window = _window;
        _window = null;
        _sessionCancellation?.Cancel();
        _sessionCancellation?.Dispose();
        _sessionCancellation = null;
        _pollCancellation?.Cancel();
        _pollCancellation?.Dispose();
        _pollCancellation = null;
        _settings.Changed -= OnSettingsChanged;
        _auth.AuthStateChanged -= OnAuthStateChanged;
        if (window is not null) AppNotificationManager.Default.NotificationInvoked -= OnNotificationInvoked;
        if (_registered)
        {
            try { AppNotificationManager.Default.Unregister(); }
            catch (Exception ex) { LastError = ex.Message; }
            _registered = false;
        }
        UnreadCount = 0;
        GC.KeepAlive(_pollTask);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
