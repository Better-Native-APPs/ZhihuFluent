using DevWinUI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.System;
using Windows.UI.Core;
using WinUIEx;
using ZhihuFluent.App.Pages;
using ZhihuFluent.App.Rendering;
using ZhihuFluent.App.Services;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;
using FluentIconVariant = FluentIcons.Common.IconVariant;
using FluentSymbol = FluentIcons.Common.Symbol;
using FluentSymbolIcon = FluentIcons.WinUI.SymbolIcon;
using TextBox = Microsoft.UI.Xaml.Controls.TextBox;

namespace ZhihuFluent.App;

public sealed partial class MainWindow : Window
{
    private readonly AppSettingsService _settings;
    private readonly IZhihuAuthService _auth;
    private readonly WindowsNotificationService _notifications;
    private readonly PinnedItemsService _pinnedItems;
    private readonly TrayService _tray = new();
    private readonly List<string> _recentSearches = [];
    private static readonly string[] SearchSuggestions = ["Windows 11", "人工智能", "阅读", "科技", "生活方式"];
    private XamlRoot? _titleBarRoot;
    private RectInt32[] _titleBarRegions = [];
    private CancellationTokenSource? _avatarCancellation;
    private CancellationTokenSource? _menuRefreshCancellation;
    private CancellationTokenSource? _noticeDismissCancellation;
    private CancellationTokenSource? _pinnerAvatarCancellation;
    private ImageSource? _avatarSource;
    private PersonPicture? _flyoutAvatar;
    private TextBlock? _flyoutUserName;
    private TextBlock? _flyoutUserHeadline;
    private TextBlock? _flyoutAnswerCount;
    private TextBlock? _flyoutFollowingCount;
    private TextBlock? _flyoutFollowerCount;
    private Flyout? _pinnerFlyout;
    private ElementTheme _pinnerFlyoutTheme = ElementTheme.Default;
    private bool _pinnerFlyoutOpen;
    private Border? _pinnerCountBadge;
    private TextBlock? _pinnerCountBadgeText;
    private Button? _pinnerClearButton;
    private TextBox? _pinnerUrlBox;
    private TextBox? _pinnerTitleBox;
    private TextBlock? _pinnerErrorText;
    private ScrollViewer? _pinnerScrollViewer;
    private StackPanel? _pinnerListHost;
    private StackPanel? _pinnerEmptyState;
    private Button? _activePageRefreshButton;
    private bool _ready;
    private bool _closed;
    private bool _suppressNavSelection;
    private bool _refreshing;
    private bool _signingOut;

    public MainWindow()
    {
        InitializeComponent();
        _settings = App.Services.GetRequiredService<AppSettingsService>();
        _auth = App.Services.GetRequiredService<IZhihuAuthService>();
        _notifications = App.Services.GetRequiredService<WindowsNotificationService>();
        _pinnedItems = App.Services.GetRequiredService<PinnedItemsService>();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        this.CenterOnScreen(1440, 920);
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
        if (File.Exists(iconPath)) AppWindow.SetIcon(iconPath);
        AppWindow.Closing += OnClosing;
        AppWindow.Changed += OnAppWindowChanged;
        Closed += OnClosed;
        AppRoot.Loaded += OnRootLoaded;
        AppRoot.ActualThemeChanged += OnActualThemeChanged;
        _settings.Changed += OnSettingsChanged;
        _auth.AuthStateChanged += OnAuthStateChanged;
        _notifications.Updated += OnNotificationsUpdated;
        _pinnedItems.Changed += OnPinnedItemsChanged;
        ApplyTheme();
        UpdateSearchSuggestions("");
        ApplyAccountDisplay(_auth.CurrentUser);
        UpdateUnreadDot();
        UpdatePinnerBadge();
        _ready = true;
        NavView.SelectedItem = NavView.MenuItems[0];
        UpdateNavIconVariants();
    }

    private async void OnRootLoaded(object sender, RoutedEventArgs args)
    {
        _titleBarRoot = AppRoot.XamlRoot;
        if (_titleBarRoot is not null) _titleBarRoot.Changed += OnTitleBarRootChanged;
        UpdateTitleBarRegions();
        try { if (!_tray.IsAvailable) _tray.Initialize(this, _notifications); }
        catch (Exception ex) { ShowNotice("托盘初始化失败", ex.Message); }
        if (_settings.LoadError is { } error) ShowNotice("设置", error);
        if (_pinnedItems.LoadError is { } pinnedError) ShowNotice("固定栏", pinnedError);
        await UpdateAccountAsync(_auth.CurrentUser);
    }

    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (!App.Current.IsExiting && _settings.Current.MinimizeToTrayOnClose && _tray.IsAvailable)
        {
            args.Cancel = true;
            this.Hide();
        }
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _closed = true;
        _avatarCancellation?.Cancel();
        _avatarCancellation?.Dispose();
        _avatarCancellation = null;
        _menuRefreshCancellation?.Cancel();
        _menuRefreshCancellation?.Dispose();
        _menuRefreshCancellation = null;
        _noticeDismissCancellation?.Cancel();
        _noticeDismissCancellation?.Dispose();
        _noticeDismissCancellation = null;
        _pinnerAvatarCancellation?.Cancel();
        _pinnerAvatarCancellation?.Dispose();
        _pinnerAvatarCancellation = null;
        _settings.Changed -= OnSettingsChanged;
        _auth.AuthStateChanged -= OnAuthStateChanged;
        _notifications.Updated -= OnNotificationsUpdated;
        _pinnedItems.Changed -= OnPinnedItemsChanged;
        AppRoot.ActualThemeChanged -= OnActualThemeChanged;
        _pinnerFlyout = null;
        if (_activePageRefreshButton is not null)
        {
            _activePageRefreshButton.Click -= PageRefreshButton_Click;
            _activePageRefreshButton = null;
        }
        AppWindow.Changed -= OnAppWindowChanged;
        if (_titleBarRoot is not null) _titleBarRoot.Changed -= OnTitleBarRootChanged;
        DisposeTray();
    }

    public void DisposeTray() => _tray.Dispose();

    public void RestoreWindow()
    {
        this.Show();
        this.Restore();
        Activate();
    }

    public void ShowNotice(string title, string message)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed) return;
            CancelNoticeAutoDismiss();
            WindowNotice.Severity = InfoBarSeverity.Informational;
            WindowNotice.Title = title;
            WindowNotice.Message = message;
            WindowNotice.Visibility = Visibility.Visible;
            WindowNotice.IsOpen = true;
            var announcement = string.IsNullOrWhiteSpace(title) ? message : $"{title}：{message}";
            AccessibilityAnnouncer.Announce(WindowNotice, announcement, "ZhihuFluent.Notice");
        });
    }

    private void ShowTransientNotice(string title, string message, InfoBarSeverity severity = InfoBarSeverity.Informational, int durationMs = 3200)
    {
        if (_closed) return;
        CancelNoticeAutoDismiss();
        var cts = new CancellationTokenSource();
        _noticeDismissCancellation = cts;
        var token = cts.Token;

        WindowNotice.Severity = severity;
        WindowNotice.Title = title;
        WindowNotice.Message = message;
        WindowNotice.Visibility = Visibility.Visible;
        WindowNotice.IsOpen = true;

        _ = AutoDismissNoticeAsync(durationMs, token);
    }

    private async Task AutoDismissNoticeAsync(int durationMs, CancellationToken token)
    {
        try
        {
            await Task.Delay(durationMs, token);
            if (token.IsCancellationRequested || _closed) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (token.IsCancellationRequested || _closed) return;
                WindowNotice.IsOpen = false;
                WindowNotice.Visibility = Visibility.Collapsed;
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void CancelNoticeAutoDismiss()
    {
        _noticeDismissCancellation?.Cancel();
        _noticeDismissCancellation?.Dispose();
        _noticeDismissCancellation = null;
    }

    private void WindowNotice_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        CancelNoticeAutoDismiss();
        WindowNotice.Visibility = Visibility.Collapsed;
    }

    public void PinItemWithFeedback(PinnedItem item)
    {
        bool added;
        try
        {
            added = _pinnedItems.Pin(item);
        }
        catch (Exception ex)
        {
            ShowNotice("固定失败", ex.Message);
            return;
        }

        var title = added ? "已固定到顶栏" : "已置顶固定项";
        var announcement = added ? $"已固定到顶栏：{item.Title}" : $"已置顶固定项：{item.Title}";

        void Notify()
        {
            if (_closed) return;
            AccessibilityAnnouncer.Announce(PinnerButton, announcement, "ZhihuFluent.Pin");
            ShowTransientNotice(title, item.Title, InfoBarSeverity.Success);
        }

        if (DispatcherQueue.HasThreadAccess)
            Notify();
        else
            DispatcherQueue.TryEnqueue(Notify);
    }

    private void OnPinnedItemsChanged(object? sender, EventArgs args)
    {
        void Refresh()
        {
            if (_closed) return;
            UpdatePinnerBadge();
            if (_pinnerFlyoutOpen)
                RebuildPinnerList();
        }

        if (DispatcherQueue.HasThreadAccess)
            Refresh();
        else
            DispatcherQueue.TryEnqueue(Refresh);
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args)
    {
        if (_closed) return;
        UpdatePinnerBadge();
    }

    private void UpdatePinnerBadge()
    {
        if (_closed) return;
        var count = _pinnedItems.Items.Count;
        var previousVisibility = PinnerCountText.Visibility;

        if (count > 0)
        {
            PinnerCountText.Text = count.ToString();
            PinnerCountText.Visibility = Visibility.Visible;
            PinnerIcon.IconVariant = FluentIconVariant.Filled;
            var accentBrush = ResourceBrush("AccentTextFillColorPrimaryBrush");
            if (accentBrush is not null)
            {
                PinnerIcon.Foreground = accentBrush;
                PinnerCountText.Foreground = accentBrush;
            }
            AutomationProperties.SetName(PinnerButton, $"固定栏，共 {count} 项");
            ToolTipService.SetToolTip(PinnerButton, $"固定栏（已固定 {count} 项）");
        }
        else
        {
            PinnerCountText.Text = "";
            PinnerCountText.Visibility = Visibility.Collapsed;
            PinnerIcon.IconVariant = FluentIconVariant.Regular;
            var primaryBrush = ResourceBrush("TextFillColorPrimaryBrush");
            if (primaryBrush is not null)
            {
                PinnerIcon.Foreground = primaryBrush;
                PinnerCountText.Foreground = primaryBrush;
            }
            else
            {
                PinnerIcon.ClearValue(IconElement.ForegroundProperty);
                PinnerCountText.ClearValue(TextBlock.ForegroundProperty);
            }
            AutomationProperties.SetName(PinnerButton, "固定栏");
            ToolTipService.SetToolTip(PinnerButton, "固定栏（稍后阅读与快捷固定）");
        }

        if (previousVisibility != PinnerCountText.Visibility && _ready)
            DispatcherQueue.TryEnqueue(UpdateTitleBarRegions);
    }

    private void PinnerButton_Click(object sender, RoutedEventArgs args)
    {
        if (_closed || !PinnerButton.IsLoaded || PinnerButton.XamlRoot is null) return;
        var flyout = EnsurePinnerFlyout();
        HidePinnerError();
        RebuildPinnerList();
        try
        {
            flyout.ShowAt(PinnerButton);
        }
        catch
        {
            // Ignore detached element flyout races.
        }
    }

    private Flyout EnsurePinnerFlyout()
    {
        var currentTheme = AppRoot.ActualTheme;
        if (_pinnerFlyout is not null && _pinnerFlyoutTheme == currentTheme)
            return _pinnerFlyout;

        _pinnerFlyoutTheme = currentTheme;

        var root = new StackPanel
        {
            Width = 368,
            Spacing = 10
        };
        AutomationProperties.SetName(root, "固定栏面板");

        // Header row
        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleGroup = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleGroup.Children.Add(new TextBlock
        {
            Text = "固定栏",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });

        _pinnerCountBadgeText = new TextBlock
        {
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = ResourceBrush("TextFillColorSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center
        };
        _pinnerCountBadge = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(7, 1, 7, 1),
            Background = ResourceBrush("SubtleFillColorSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Child = _pinnerCountBadgeText
        };
        AutomationProperties.SetAccessibilityView(_pinnerCountBadge, AccessibilityView.Raw);
        titleGroup.Children.Add(_pinnerCountBadge);
        Grid.SetColumn(titleGroup, 0);
        headerGrid.Children.Add(titleGroup);

        _pinnerClearButton = new Button
        {
            Content = "清空",
            Style = ResourceStyle("FluentSubtleButtonStyle"),
            Padding = new Thickness(8, 4, 8, 4),
            CornerRadius = new CornerRadius(4),
            FontSize = 12,
            Foreground = ResourceBrush("TextFillColorSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetAutomationId(_pinnerClearButton, "Pinner_ClearButton");
        AutomationProperties.SetName(_pinnerClearButton, "清空固定栏");
        _pinnerClearButton.Click += (_, _) =>
        {
            _pinnedItems.Clear();
            AccessibilityAnnouncer.Announce(PinnerButton, "已清空固定栏", "ZhihuFluent.Pin");
        };
        Grid.SetColumn(_pinnerClearButton, 2);
        headerGrid.Children.Add(_pinnerClearButton);
        root.Children.Add(headerGrid);

        // Quick-Pin bar
        var quickPinPanel = new StackPanel { Spacing = 6 };

        var urlRow = new Grid { ColumnSpacing = 6 };
        urlRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        urlRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        urlRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _pinnerUrlBox = new TextBox
        {
            PlaceholderText = "粘贴链接（文章 / 专栏 / 用户 / 任意网址）",
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetAutomationId(_pinnerUrlBox, "Pinner_UrlInput");
        AutomationProperties.SetName(_pinnerUrlBox, "固定链接输入框");
        _pinnerUrlBox.TextChanged += (_, _) => HidePinnerError();
        _pinnerUrlBox.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                TryQuickPin();
            }
        };
        Grid.SetColumn(_pinnerUrlBox, 0);
        urlRow.Children.Add(_pinnerUrlBox);

        var pasteIcon = new FluentSymbolIcon
        {
            Symbol = FluentSymbol.ClipboardPaste,
            FontSize = 15,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        AutomationProperties.SetAccessibilityView(pasteIcon, AccessibilityView.Raw);
        var pasteButton = new Button
        {
            Style = ResourceStyle("FluentSubtleButtonStyle"),
            Width = 32,
            Height = 32,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Center,
            Content = pasteIcon
        };
        ToolTipService.SetToolTip(pasteButton, "从剪贴板粘贴并固定");
        AutomationProperties.SetAutomationId(pasteButton, "Pinner_PasteButton");
        AutomationProperties.SetName(pasteButton, "从剪贴板粘贴并固定");
        pasteButton.Click += async (_, _) => await PasteAndPinAsync();
        Grid.SetColumn(pasteButton, 1);
        urlRow.Children.Add(pasteButton);

        var addButton = new Button
        {
            Content = "固定",
            Style = ResourceStyle("AccentButtonStyle"),
            Height = 32,
            Padding = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetAutomationId(addButton, "Pinner_AddButton");
        AutomationProperties.SetName(addButton, "固定链接");
        addButton.Click += (_, _) => TryQuickPin();
        Grid.SetColumn(addButton, 2);
        urlRow.Children.Add(addButton);

        quickPinPanel.Children.Add(urlRow);

        _pinnerTitleBox = new TextBox
        {
            PlaceholderText = "自定义标题（可选，留空自动识别）",
            FontSize = 12
        };
        AutomationProperties.SetAutomationId(_pinnerTitleBox, "Pinner_TitleInput");
        AutomationProperties.SetName(_pinnerTitleBox, "自定义标题输入框");
        _pinnerTitleBox.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                TryQuickPin();
            }
        };
        quickPinPanel.Children.Add(_pinnerTitleBox);

        _pinnerErrorText = new TextBlock
        {
            FontSize = 11.5,
            Foreground = ResourceBrush("SystemFillColorCriticalBrush") ?? ResourceBrush("TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetLiveSetting(_pinnerErrorText, AutomationLiveSetting.Polite);
        quickPinPanel.Children.Add(_pinnerErrorText);

        root.Children.Add(quickPinPanel);

        // Subtle divider
        var divider = new Border
        {
            Height = 1,
            Margin = new Thickness(0, 2, 0, 0),
            Background = ResourceBrush("DividerStrokeColorDefaultBrush")
        };
        AutomationProperties.SetAccessibilityView(divider, AccessibilityView.Raw);
        root.Children.Add(divider);

        // Pinned items list
        _pinnerListHost = new StackPanel { Spacing = 4 };
        _pinnerScrollViewer = new ScrollViewer
        {
            MaxHeight = 420,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            ZoomMode = ZoomMode.Disabled,
            Content = _pinnerListHost
        };
        root.Children.Add(_pinnerScrollViewer);

        // Calm empty state
        var emptyIcon = new FluentSymbolIcon
        {
            Symbol = FluentSymbol.Pin,
            FontSize = 20,
            Opacity = 0.65,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetAccessibilityView(emptyIcon, AccessibilityView.Raw);
        var emptyIconBadge = new Border
        {
            Width = 44,
            Height = 44,
            CornerRadius = new CornerRadius(22),
            Background = ResourceBrush("SubtleFillColorSecondaryBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = emptyIcon
        };
        AutomationProperties.SetAccessibilityView(emptyIconBadge, AccessibilityView.Raw);

        _pinnerEmptyState = new StackPanel
        {
            Spacing = 6,
            Padding = new Thickness(12, 26, 12, 26),
            HorizontalAlignment = HorizontalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        _pinnerEmptyState.Children.Add(emptyIconBadge);
        _pinnerEmptyState.Children.Add(new TextBlock
        {
            Text = "暂无固定内容",
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 0)
        });
        _pinnerEmptyState.Children.Add(new TextBlock
        {
            Text = "可粘贴任意专栏、用户、文章或网页链接，或在卡片右键/阅读页中一键固定。",
            FontSize = 12,
            Foreground = ResourceBrush("TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            MaxWidth = 280
        });
        root.Children.Add(_pinnerEmptyState);

        var flyout = new Flyout
        {
            Placement = FlyoutPlacementMode.BottomEdgeAlignedRight,
            ShouldConstrainToRootBounds = true,
            Content = root
        };
        flyout.Opened += (_, _) => _pinnerFlyoutOpen = true;
        flyout.Closed += (_, _) =>
        {
            _pinnerFlyoutOpen = false;
            _pinnerAvatarCancellation?.Cancel();
            _pinnerAvatarCancellation?.Dispose();
            _pinnerAvatarCancellation = null;
        };

        _pinnerFlyout = flyout;
        return flyout;
    }

    private void RebuildPinnerList()
    {
        if (_pinnerListHost is null || _pinnerScrollViewer is null || _pinnerEmptyState is null)
            return;

        _pinnerAvatarCancellation?.Cancel();
        _pinnerAvatarCancellation?.Dispose();
        _pinnerAvatarCancellation = new CancellationTokenSource();
        var token = _pinnerAvatarCancellation.Token;

        var items = _pinnedItems.Items;
        var count = items.Count;

        if (_pinnerCountBadge is not null && _pinnerCountBadgeText is not null)
        {
            _pinnerCountBadgeText.Text = count.ToString();
            _pinnerCountBadge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        if (_pinnerClearButton is not null)
            _pinnerClearButton.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;

        _pinnerListHost.Children.Clear();

        if (count == 0)
        {
            _pinnerScrollViewer.Visibility = Visibility.Collapsed;
            _pinnerEmptyState.Visibility = Visibility.Visible;
            return;
        }

        _pinnerEmptyState.Visibility = Visibility.Collapsed;
        _pinnerScrollViewer.Visibility = Visibility.Visible;

        foreach (var item in items)
            _pinnerListHost.Children.Add(BuildPinnedItemRow(item, token));
    }

    private Grid BuildPinnedItemRow(PinnedItem item, CancellationToken token)
    {
        var kindLabel = GetPinnedItemKindLabel(item.Kind);
        var displayTitle = string.IsNullOrWhiteSpace(item.Title) ? item.Url : item.Title;
        var subtitleText = FormatPinnedSubtitle(item, kindLabel);

        var rowGrid = new Grid { ColumnSpacing = 4 };
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var contentGrid = new Grid { ColumnSpacing = 10 };
        contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Left visual: PersonPicture for users with avatar URL, otherwise crisp rounded SymbolIcon badge
        if (item.Kind == PinnedItemKind.User && !string.IsNullOrWhiteSpace(item.ImageUrl))
        {
            var avatar = new PersonPicture
            {
                Width = 34,
                Height = 34,
                DisplayName = displayTitle,
                VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetAccessibilityView(avatar, AccessibilityView.Raw);
            Grid.SetColumn(avatar, 0);
            contentGrid.Children.Add(avatar);
            _ = LoadPinnedUserAvatarAsync(avatar, item.ImageUrl, token);
        }
        else
        {
            var badgeIcon = new FluentSymbolIcon
            {
                Symbol = GetPinnedItemSymbol(item.Kind),
                FontSize = 16,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetAccessibilityView(badgeIcon, AccessibilityView.Raw);
            var iconBadge = new Border
            {
                Width = 34,
                Height = 34,
                CornerRadius = new CornerRadius(8),
                Background = ResourceBrush("SubtleFillColorSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Child = badgeIcon
            };
            AutomationProperties.SetAccessibilityView(iconBadge, AccessibilityView.Raw);
            Grid.SetColumn(iconBadge, 0);
            contentGrid.Children.Add(iconBadge);
        }

        // Center text block
        var textStack = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center
        };
        textStack.Children.Add(new TextBlock
        {
            Text = displayTitle,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            MaxLines = 2,
            TextWrapping = TextWrapping.WrapWholeWords,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        textStack.Children.Add(new TextBlock
        {
            Text = subtitleText,
            FontSize = 11.5,
            Foreground = ResourceBrush("TextFillColorSecondaryBrush"),
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        Grid.SetColumn(textStack, 1);
        contentGrid.Children.Add(textStack);

        // Column 0: Main open button + right-click ContextFlyout
        var openButton = new Button
        {
            Style = ResourceStyle("FluentSubtleButtonStyle"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(10, 8, 10, 8),
            CornerRadius = new CornerRadius(6),
            Content = contentGrid
        };
        ToolTipService.SetToolTip(openButton, item.Url);
        AutomationProperties.SetName(openButton, $"打开{kindLabel}：{displayTitle}");
        openButton.Click += async (_, _) =>
        {
            _pinnerFlyout?.Hide();
            await OpenPinnedItemAsync(item);
        };

        var contextMenu = new MenuFlyout();
        var openMenuItem = new MenuFlyoutItem
        {
            Text = "打开",
            Icon = new FluentSymbolIcon { Symbol = FluentSymbol.Open }
        };
        openMenuItem.Click += async (_, _) =>
        {
            _pinnerFlyout?.Hide();
            await OpenPinnedItemAsync(item);
        };
        var copyMenuItem = new MenuFlyoutItem
        {
            Text = "复制链接",
            Icon = new FluentSymbolIcon { Symbol = FluentSymbol.Copy }
        };
        copyMenuItem.Click += (_, _) =>
        {
            NativeZhihuDocumentRenderer.CopyToClipboard(item.Url);
            AccessibilityAnnouncer.Announce(PinnerButton, $"已复制链接：{displayTitle}", "ZhihuFluent.Pin");
            ShowTransientNotice("已复制链接", displayTitle, InfoBarSeverity.Informational, 2400);
        };
        var unpinMenuItem = new MenuFlyoutItem
        {
            Text = "取消固定",
            Icon = new FluentSymbolIcon { Symbol = FluentSymbol.PinOff }
        };
        unpinMenuItem.Click += (_, _) =>
        {
            _pinnedItems.Unpin(item.Id);
            AccessibilityAnnouncer.Announce(PinnerButton, $"已取消固定：{displayTitle}", "ZhihuFluent.Pin");
        };
        contextMenu.Items.Add(openMenuItem);
        contextMenu.Items.Add(copyMenuItem);
        contextMenu.Items.Add(new MenuFlyoutSeparator());
        contextMenu.Items.Add(unpinMenuItem);
        openButton.ContextFlyout = contextMenu;

        Grid.SetColumn(openButton, 0);
        rowGrid.Children.Add(openButton);

        // Column 1: Dedicated inline unpin button (sibling, never nested)
        var dismissIcon = new FluentSymbolIcon
        {
            Symbol = FluentSymbol.Dismiss,
            FontSize = 12,
            Foreground = ResourceBrush("TextFillColorSecondaryBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetAccessibilityView(dismissIcon, AccessibilityView.Raw);
        var unpinButton = new Button
        {
            Style = ResourceStyle("FluentSubtleButtonStyle"),
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center,
            Content = dismissIcon
        };
        ToolTipService.SetToolTip(unpinButton, "取消固定");
        AutomationProperties.SetName(unpinButton, $"取消固定：{displayTitle}");
        unpinButton.Click += (_, _) =>
        {
            _pinnedItems.Unpin(item.Id);
            AccessibilityAnnouncer.Announce(PinnerButton, $"已取消固定：{displayTitle}", "ZhihuFluent.Pin");
        };
        Grid.SetColumn(unpinButton, 1);
        rowGrid.Children.Add(unpinButton);

        return rowGrid;
    }

    private async Task LoadPinnedUserAvatarAsync(PersonPicture target, string imageUrl, CancellationToken token)
    {
        try
        {
            var image = await ZhihuImageLoader.LoadAsync(imageUrl, 72, token);
            if (token.IsCancellationRequested || _closed || image is null) return;
            target.ProfilePicture = image;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch
        {
            // Keep initials fallback if avatar download fails.
        }
    }

    private void TryQuickPin()
    {
        if (_pinnerUrlBox is null || _pinnerTitleBox is null) return;
        var rawUrl = _pinnerUrlBox.Text?.Trim() ?? "";
        var customTitle = string.IsNullOrWhiteSpace(_pinnerTitleBox.Text) ? null : _pinnerTitleBox.Text.Trim();
        if (rawUrl.Length == 0)
        {
            ShowPinnerError("请输入或粘贴需要固定的链接");
            _pinnerUrlBox.Focus(FocusState.Programmatic);
            return;
        }

        var item = PinnedItemsService.CreateFromUrl(rawUrl, customTitle);
        if (item is null)
        {
            ShowPinnerError("无法识别该链接，请输入有效的网址（如 zhihu.com 或 https://...）");
            _pinnerUrlBox.Focus(FocusState.Programmatic);
            return;
        }

        HidePinnerError();
        try
        {
            var added = _pinnedItems.Pin(item);
            _pinnerUrlBox.Text = "";
            _pinnerTitleBox.Text = "";
            AccessibilityAnnouncer.Announce(
                PinnerButton,
                added ? $"已固定到顶栏：{item.Title}" : $"已置顶固定项：{item.Title}",
                "ZhihuFluent.Pin");
        }
        catch (Exception ex)
        {
            ShowPinnerError($"固定失败：{ex.Message}");
        }
    }

    private async Task PasteAndPinAsync()
    {
        if (_pinnerUrlBox is null) return;
        try
        {
            var content = Clipboard.GetContent();
            if (content is null || !content.Contains(StandardDataFormats.Text))
            {
                ShowPinnerError("剪贴板中没有可用的文本链接");
                return;
            }

            var text = (await content.GetTextAsync())?.Trim() ?? "";
            if (text.Length == 0)
            {
                ShowPinnerError("剪贴板内容为空");
                return;
            }

            _pinnerUrlBox.Text = text;
            TryQuickPin();
        }
        catch (Exception ex)
        {
            ShowPinnerError($"读取剪贴板失败：{ex.Message}");
        }
    }

    private async Task OpenPinnedItemAsync(PinnedItem item)
    {
        try
        {
            var opened = await ZhihuLinkRouter.OpenUrlAsync(item.Url);
            if (!opened && !_closed)
                ShowNotice("无法打开固定项", item.Url);
        }
        catch (Exception ex)
        {
            if (!_closed) ShowNotice("无法打开固定项", ex.Message);
        }
    }

    private void ShowPinnerError(string message)
    {
        if (_pinnerErrorText is null) return;
        _pinnerErrorText.Text = message;
        _pinnerErrorText.Visibility = Visibility.Visible;
    }

    private void HidePinnerError()
    {
        if (_pinnerErrorText is null) return;
        _pinnerErrorText.Text = "";
        _pinnerErrorText.Visibility = Visibility.Collapsed;
    }

    private static FluentSymbol GetPinnedItemSymbol(PinnedItemKind kind) => kind switch
    {
        PinnedItemKind.Answer => FluentSymbol.DocumentText,
        PinnedItemKind.Article => FluentSymbol.BookOpen,
        PinnedItemKind.Question => FluentSymbol.QuestionCircle,
        PinnedItemKind.Column => FluentSymbol.Library,
        PinnedItemKind.User => FluentSymbol.Person,
        _ => FluentSymbol.Link
    };

    private static string GetPinnedItemKindLabel(PinnedItemKind kind) => kind switch
    {
        PinnedItemKind.Answer => "回答",
        PinnedItemKind.Article => "文章",
        PinnedItemKind.Question => "问题",
        PinnedItemKind.Column => "专栏",
        PinnedItemKind.User => "用户",
        _ => "链接"
    };

    private static string FormatPinnedSubtitle(PinnedItem item, string kindLabel)
    {
        var subtitle = (item.Subtitle ?? "").Trim();
        if (subtitle.Length == 0 || string.Equals(subtitle, kindLabel, StringComparison.Ordinal))
            return kindLabel;
        if (subtitle.StartsWith($"{kindLabel} ·", StringComparison.Ordinal) ||
            subtitle.StartsWith($"{kindLabel}·", StringComparison.Ordinal))
            return subtitle;
        return $"{kindLabel} · {subtitle}";
    }

    private static Brush? ResourceBrush(string key) =>
        Application.Current.Resources.TryGetValue(key, out var value) && value is Brush brush ? brush : null;

    private static Style? ResourceStyle(string key) =>
        Application.Current.Resources.TryGetValue(key, out var value) && value is Style style ? style : null;

    private void OnAuthStateChanged(object? sender, ZhihuUser? user) =>
        DispatcherQueue.TryEnqueue(async () => await UpdateAccountAsync(user));

    private void ApplyAccountDisplay(ZhihuUser? user)
    {
        var name = user?.Name ?? "知乎用户";
        var headline = string.IsNullOrWhiteSpace(user?.Headline) ? "尚未填写个人简介" : user.Headline;
        AccountAvatar.DisplayName = name;
        AccountAvatar.ProfilePicture = _avatarSource;
        ToolTipService.SetToolTip(AccountButton, user is null ? "我的账号" : name);
        AutomationProperties.SetName(AccountButton, user is null ? "我的账号" : $"我的账号：{name}");

        if (_flyoutAvatar is not null)
        {
            _flyoutAvatar.DisplayName = name;
            _flyoutAvatar.ProfilePicture = _avatarSource;
        }
        if (_flyoutUserName is not null) _flyoutUserName.Text = name;
        if (_flyoutUserHeadline is not null) _flyoutUserHeadline.Text = headline;
        if (_flyoutAnswerCount is not null) _flyoutAnswerCount.Text = user is null ? "—" : FormatCompactCount(user.AnswerCount);
        if (_flyoutFollowingCount is not null) _flyoutFollowingCount.Text = user is null ? "—" : FormatCompactCount(user.FollowingCount);
        if (_flyoutFollowerCount is not null) _flyoutFollowerCount.Text = user is null ? "—" : FormatCompactCount(user.FollowerCount);

        MenuAnswersItem.KeyboardAcceleratorTextOverride = user is null ? "" : FormatCompactCount(user.AnswerCount);
        MenuArticlesItem.KeyboardAcceleratorTextOverride = user is null ? "" : FormatCompactCount(user.ArticlesCount);
        MenuFollowingItem.KeyboardAcceleratorTextOverride = user is null ? "" : FormatCompactCount(user.FollowingCount);
    }

    private async Task UpdateAccountAsync(ZhihuUser? user)
    {
        if (_closed) return;
        _avatarCancellation?.Cancel();
        _avatarCancellation?.Dispose();
        _avatarCancellation = new CancellationTokenSource();
        var token = _avatarCancellation.Token;
        if (user is null)
        {
            _avatarSource = null;
            ApplyAccountDisplay(null);
            return;
        }
        ApplyAccountDisplay(user);
        try
        {
            var avatar = await ZhihuImageLoader.LoadAsync(user.AvatarUrl, 96, token);
            token.ThrowIfCancellationRequested();
            _avatarSource = avatar;
            ApplyAccountDisplay(user);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested) ShowNotice("头像加载失败", ex.Message);
        }
    }

    private void AccountCard_Loaded(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement root) return;
        _flyoutAvatar = root.FindName("FlyoutAvatar") as PersonPicture;
        _flyoutUserName = root.FindName("FlyoutUserName") as TextBlock;
        _flyoutUserHeadline = root.FindName("FlyoutUserHeadline") as TextBlock;
        _flyoutAnswerCount = root.FindName("FlyoutAnswerCount") as TextBlock;
        _flyoutFollowingCount = root.FindName("FlyoutFollowingCount") as TextBlock;
        _flyoutFollowerCount = root.FindName("FlyoutFollowerCount") as TextBlock;
        ApplyAccountDisplay(_auth.CurrentUser);
    }

    private void AccountMenuFlyout_Opening(object? sender, object args)
    {
        ApplyAccountDisplay(_auth.CurrentUser);
        _ = RefreshAccountForMenuAsync();
    }

    private async Task RefreshAccountForMenuAsync()
    {
        if (_closed || !_auth.IsAuthenticated) return;
        _menuRefreshCancellation?.Cancel();
        _menuRefreshCancellation?.Dispose();
        _menuRefreshCancellation = new CancellationTokenSource();
        var token = _menuRefreshCancellation.Token;
        try
        {
            var user = await _auth.GetCurrentUserAsync(token);
            token.ThrowIfCancellationRequested();
            if (!_closed) await UpdateAccountAsync(user);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch
        {
            // Best-effort refresh when opening the account flyout.
        }
    }

    private async void AccountCardSignOut_Click(object sender, RoutedEventArgs args)
    {
        if (_signingOut || _closed) return;
        _signingOut = true;
        AccountMenuFlyout.Hide();
        try
        {
            await _auth.SignOutAsync();
            App.Current.SwitchToStartup(clearWebCookies: true);
        }
        catch (Exception ex)
        {
            ShowNotice("退出登录失败", ex.Message);
        }
        finally
        {
            _signingOut = false;
        }
    }

    private void MenuProfile_Click(object sender, RoutedEventArgs args) => OpenProfile("answers");
    private void MenuAnswers_Click(object sender, RoutedEventArgs args) => OpenProfile("answers");
    private void MenuArticles_Click(object sender, RoutedEventArgs args) => OpenProfile("articles");
    private void MenuFollowing_Click(object sender, RoutedEventArgs args) => SelectNavTag("following");
    private void MenuCollections_Click(object sender, RoutedEventArgs args) => SelectNavTag("collections");
    private void MenuHistory_Click(object sender, RoutedEventArgs args) => SelectNavTag("history");
    private void MenuSettings_Click(object sender, RoutedEventArgs args) => OpenSettings();

    private void OnNotificationsUpdated(object? sender, EventArgs args) =>
        DispatcherQueue.TryEnqueue(UpdateUnreadDot);

    private void UpdateUnreadDot()
    {
        if (_closed) return;
        StoreNavigationViewItemAttach.SetShowNotificationDot(NavNotifications, _notifications.UnreadCount > 0);
        AutomationProperties.SetName(
            NavNotifications,
            _notifications.UnreadCount > 0 ? $"消息，{_notifications.UnreadCount} 条未读" : "消息");
    }

    private void OnSettingsChanged(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(ApplyTheme);

    private void ApplyTheme() => AppRoot.RequestedTheme = _settings.Current.ThemeMode switch
    {
        ThemeMode.Light => ElementTheme.Light,
        ThemeMode.Dark => ElementTheme.Dark,
        _ => ElementTheme.Default
    };

    public void NavigateToReader(ReaderNavigationRequest request)
    {
        ContentFrame.Navigate(typeof(ReaderPage), request);
        UpdateBackButton();
    }

    public void NavigateToQuestion(QuestionNavigationRequest request)
    {
        ContentFrame.Navigate(typeof(QuestionPage), request);
        UpdateBackButton();
    }

    public void OpenTarget(ZhihuContentKind kind, string id)
    {
        if (kind == ZhihuContentKind.Question)
            NavigateToQuestion(new QuestionNavigationRequest(id));
        else
            NavigateToReader(new ReaderNavigationRequest(kind, id));
    }

    public void OpenProfile(string initialTab = "answers")
    {
        SetSelectedNavItemSilently(null);
        ContentFrame.Navigate(typeof(ProfilePage), new ProfileNavigationRequest(initialTab));
        UpdateBackButton();
    }

    public void OpenSettings() => SelectNavTag("settings");

    public void SelectNavTag(string tag)
    {
        var item = FindNavItem(tag);
        if (item is null) return;
        if (ReferenceEquals(NavView.SelectedItem, item))
        {
            NavigateToRootTag(tag);
            return;
        }
        NavView.SelectedItem = item;
    }

    private NavigationViewItem? FindNavItem(string tag) =>
        NavView.MenuItems.OfType<NavigationViewItem>()
            .Concat(NavView.FooterMenuItems.OfType<NavigationViewItem>())
            .FirstOrDefault(item => string.Equals(item.Tag as string, tag, StringComparison.Ordinal));

    private void SetSelectedNavItemSilently(NavigationViewItem? item)
    {
        if (ReferenceEquals(NavView.SelectedItem, item))
        {
            UpdateNavIconVariants();
            return;
        }
        _suppressNavSelection = true;
        try { NavView.SelectedItem = item; }
        finally { _suppressNavSelection = false; }
        UpdateNavIconVariants();
    }

    private void UpdateNavIconVariants()
    {
        foreach (var navItem in NavView.MenuItems.OfType<NavigationViewItem>()
            .Concat(NavView.FooterMenuItems.OfType<NavigationViewItem>()))
        {
            if (navItem.Icon is FluentSymbolIcon icon)
                icon.IconVariant = ReferenceEquals(navItem, NavView.SelectedItem)
                    ? FluentIconVariant.Filled
                    : FluentIconVariant.Regular;
        }
    }

    private void NavigateToRootTag(string tag)
    {
        if (tag == "settings") ContentFrame.Navigate(typeof(SettingsPage));
        else if (tag == "notifications") ContentFrame.Navigate(typeof(NotificationsPage));
        else ContentFrame.Navigate(typeof(FeedPage), new FeedNavigationRequest(tag));
        ContentFrame.BackStack.Clear();
        UpdateBackButton();
    }

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        UpdateNavIconVariants();
        if (!_ready || _suppressNavSelection || args.SelectedItemContainer?.Tag is not string tag) return;
        NavigateToRootTag(tag);
    }

    private void NavView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (!_ready || args.InvokedItemContainer?.Tag is not string tag) return;
        if (ReferenceEquals(args.InvokedItemContainer, NavView.SelectedItem))
        {
            if (ContentFrame.CanGoBack) NavigateToRootTag(tag);
            else _ = RefreshCurrentPageAsync();
        }
    }

    private void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
            UpdateSearchSuggestions(sender.Text);
    }

    private void UpdateSearchSuggestions(string text)
    {
        var query = text.Trim();
        SearchBox.ItemsSource = _recentSearches.Concat(SearchSuggestions)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(item => query.Length == 0 || item.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Take(8).ToArray();
    }

    public void OpenSearch(string query)
    {
        var trimmed = (query ?? "").Trim();
        if (trimmed.Length == 0) return;
        _recentSearches.RemoveAll(item => string.Equals(item, trimmed, StringComparison.OrdinalIgnoreCase));
        _recentSearches.Insert(0, trimmed);
        if (_recentSearches.Count > 12) _recentSearches.RemoveAt(_recentSearches.Count - 1);
        SearchBox.Text = trimmed;
        UpdateSearchSuggestions(trimmed);
        SetSelectedNavItemSilently(null);
        ContentFrame.Navigate(typeof(FeedPage), new FeedNavigationRequest("search", trimmed));
        UpdateBackButton();
    }

    private void SearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var query = (args.ChosenSuggestion as string ?? args.QueryText).Trim();
        if (query.Length == 0) return;
        OpenSearch(query);
    }

    public void SetReaderBack(bool active) => UpdateBackButton();

    private void UpdateBackButton()
    {
        var visibility = ContentFrame.CanGoBack ? Visibility.Visible : Visibility.Collapsed;
        if (TitleBackButton.Visibility == visibility) return;
        TitleBackButton.Visibility = visibility;
        UpdateTitleBarRegions();
        DispatcherQueue.TryEnqueue(UpdateTitleBarRegions);
    }

    private void ContentFrame_Navigated(object sender, NavigationEventArgs args)
    {
        UpdateBackButton();
        AttachPageRefreshButton(args.Content);
        switch (args.Content)
        {
            case SettingsPage:
                SetSelectedNavItemSilently(FindNavItem("settings"));
                break;
            case NotificationsPage:
                SetSelectedNavItemSilently(FindNavItem("notifications"));
                break;
            case ProfilePage:
                SetSelectedNavItemSilently(null);
                break;
            case FeedPage when args.Parameter is FeedNavigationRequest request:
                SetSelectedNavItemSilently(string.Equals(request.Kind, "search", StringComparison.Ordinal)
                    ? null
                    : FindNavItem(request.Kind));
                break;
        }
    }

    private void TitleBackButton_Click(object sender, RoutedEventArgs args) => GoBack();

    private void GoBack() => TryGoBack();

    private bool TryGoBack()
    {
        if (ContentFrame.Content is FeedPage feed && feed.TryHandleBack()) return true;
        if (ContentFrame.Content is ReaderPage reader && reader.TryHandleBack()) return true;
        if (ContentFrame.Content is QuestionPage question && question.TryHandleBack()) return true;
        if (!ContentFrame.CanGoBack) return false;
        ContentFrame.GoBack();
        return true;
    }

    private void AttachPageRefreshButton(object? content)
    {
        if (_activePageRefreshButton is not null)
        {
            _activePageRefreshButton.Click -= PageRefreshButton_Click;
            _activePageRefreshButton = null;
        }
        if (content is FrameworkElement page && page.FindName("PageRefreshButton") is Button button)
        {
            _activePageRefreshButton = button;
            button.Click += PageRefreshButton_Click;
            button.IsEnabled = !_refreshing;
        }
    }

    private async void PageRefreshButton_Click(object sender, RoutedEventArgs args) => await RefreshCurrentPageAsync();

    private async Task RefreshCurrentPageAsync()
    {
        if (_closed || _refreshing) return;
        Task? refreshTask = ContentFrame.Content switch
        {
            FeedPage feed => feed.RefreshAsync(),
            QuestionPage question => question.RefreshAsync(),
            ReaderPage reader => reader.RefreshAsync(),
            ProfilePage profile => profile.RefreshAsync(),
            NotificationsPage notifications => notifications.RefreshAsync(),
            _ => null
        };
        if (refreshTask is null) return;
        var refreshButton = _activePageRefreshButton;
        _refreshing = true;
        if (refreshButton is not null) refreshButton.IsEnabled = false;
        try
        {
            await refreshTask;
        }
        catch (Exception ex)
        {
            if (!_closed) ShowNotice("刷新失败", ex.Message);
        }
        finally
        {
            _refreshing = false;
            if (!_closed)
            {
                if (refreshButton is not null) refreshButton.IsEnabled = true;
                if (_activePageRefreshButton is not null) _activePageRefreshButton.IsEnabled = true;
            }
        }
    }

    private void AppRoot_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Escape)
        {
            if (TryGoBack()) args.Handled = true;
            return;
        }
        if (args.Key == VirtualKey.F5)
        {
            _ = RefreshCurrentPageAsync();
            args.Handled = true;
            return;
        }
        var ctrlDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        var altDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(CoreVirtualKeyStates.Down);
        if (args.Key == VirtualKey.R && ctrlDown)
        {
            _ = RefreshCurrentPageAsync();
            args.Handled = true;
            return;
        }
        if (args.Key == VirtualKey.L && ctrlDown)
        {
            SearchBox.Focus(FocusState.Programmatic);
            args.Handled = true;
            return;
        }
        if (args.Key == VirtualKey.Left && altDown)
        {
            if (TryGoBack()) args.Handled = true;
        }
    }

    private void AppRoot_PointerPressed(object sender, PointerRoutedEventArgs args)
    {
        if (args.GetCurrentPoint(AppRoot).Properties.IsXButton1Pressed && TryGoBack())
            args.Handled = true;
    }

    private void AppTitleBar_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (_ready) UpdateTitleBarRegions();
    }

    private void OnTitleBarLayoutUpdated(object? sender, object args)
    {
        if (_ready) UpdateTitleBarRegions();
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (_closed) return;
        DispatcherQueue?.TryEnqueue(() =>
        {
            if (!_closed) UpdateTitleBarRegions();
        });
    }

    private void OnTitleBarRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) =>
        UpdateTitleBarRegions();

    private void UpdateTitleBarRegions()
    {
        if (_closed || AppRoot.XamlRoot is null || !AppRoot.IsLoaded) return;
        try
        {
            var scale = AppRoot.XamlRoot.RasterizationScale;
            if (!double.IsFinite(scale) || scale <= 0) return;
            var leftInset = Math.Max(0, AppWindow.TitleBar.LeftInset / scale);
            var rightInset = Math.Max(0, AppWindow.TitleBar.RightInset / scale);
            if (double.IsFinite(leftInset) && Math.Abs(TitleBarLeftInset.Width.Value - leftInset) > 0.5)
                TitleBarLeftInset.Width = new GridLength(leftInset);
            if (double.IsFinite(rightInset) && Math.Abs(TitleBarRightInset.Width.Value - rightInset) > 0.5)
                TitleBarRightInset.Width = new GridLength(rightInset);
            var regions = new List<RectInt32>();
            foreach (FrameworkElement element in new FrameworkElement[] { TitleBackButton, SearchBox, PinnerButton, AccountButton })
            {
                if (!element.IsLoaded || element.Visibility != Visibility.Visible || element.ActualWidth <= 0 || element.ActualHeight <= 0) continue;
                var point = element.TransformToVisual(AppRoot).TransformPoint(new Windows.Foundation.Point());
                if (!double.IsFinite(point.X) || !double.IsFinite(point.Y)) continue;
                var rx = Math.Max(0, (int)Math.Floor(point.X * scale));
                var ry = Math.Max(0, (int)Math.Floor(point.Y * scale));
                var rw = (int)Math.Ceiling(element.ActualWidth * scale);
                var rh = (int)Math.Ceiling(element.ActualHeight * scale);
                if (rw > 0 && rh > 0)
                    regions.Add(new RectInt32(rx, ry, rw, rh));
            }
            var nextRegions = regions.ToArray();
            if (_titleBarRegions.SequenceEqual(nextRegions)) return;
            _titleBarRegions = nextRegions;
            InputNonClientPointerSource.GetForWindowId(AppWindow.Id)
                .SetRegionRects(NonClientRegionKind.Passthrough, nextRegions);
        }
        catch
        {
            // Ignore transient window-resize/DPI races.
        }
    }

    private static string FormatCompactCount(int value) => value switch
    {
        >= 100_000 => $"{value / 10_000.0:0.#}万",
        >= 10_000 => $"{value / 10_000.0:0.##}万",
        _ => value.ToString("N0")
    };
}
