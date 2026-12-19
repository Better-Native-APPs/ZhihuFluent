using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using ZhihuFluent.App.Rendering;
using ZhihuFluent.App.Services;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;
using FluentSymbol = FluentIcons.Common.Symbol;
using FluentSymbolIcon = FluentIcons.WinUI.SymbolIcon;

namespace ZhihuFluent.App.Pages;

public sealed record ProfileNavigationRequest(string InitialTab = "answers");

public sealed partial class ProfilePage : Page
{
    private readonly IZhihuClient _client;
    private readonly IZhihuAuthService _auth;
    private readonly LocalBookmarkService _bookmarks;
    private readonly HashSet<string> _itemKeys = new(StringComparer.Ordinal);
    private CancellationTokenSource? _lifetime;
    private CancellationTokenSource? _contentCancellation;
    private ZhihuUser? _user;
    private string _pendingTab = "answers";
    private int _offset;
    private bool _isEnd;
    private bool _loaded;
    private bool _profileLoading;
    private bool _contentLoading;
    private bool _signingOut;
    private bool _suppressTabSelection;

    private string ActiveTab => ProfileTabs.SelectedItem?.Tag as string ?? "answers";

    public ProfilePage()
    {
        InitializeComponent();
        _client = App.Services.GetRequiredService<IZhihuClient>();
        _auth = _client.Auth;
        _bookmarks = App.Services.GetRequiredService<LocalBookmarkService>();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is ProfileNavigationRequest request && !string.IsNullOrWhiteSpace(request.InitialTab))
            _pendingTab = request.InitialTab;
        SelectTab(_pendingTab);
    }

    private void SelectTab(string tab)
    {
        var target = tab switch
        {
            "articles" => ArticlesTab,
            "bookmarks" => BookmarksTab,
            _ => AnswersTab
        };
        if (ReferenceEquals(ProfileTabs.SelectedItem, target)) return;
        _suppressTabSelection = true;
        try { ProfileTabs.SelectedItem = target; }
        finally { _suppressTabSelection = false; }
    }

    public Task RefreshAsync() => RefreshProfileAsync();

    private async void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (_loaded) return;
        _loaded = true;
        _lifetime = new CancellationTokenSource();
        SelectTab(_pendingTab);
        await RefreshProfileAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        _loaded = false;
        _contentCancellation?.Cancel();
        _lifetime?.Cancel();
        _contentCancellation?.Dispose();
        _lifetime?.Dispose();
        _contentCancellation = null;
        _lifetime = null;
        _profileLoading = false;
        _contentLoading = false;
        _signingOut = false;
    }

    private async Task RefreshProfileAsync()
    {
        if (!_loaded || _lifetime is null || _profileLoading || _signingOut) return;
        var token = _lifetime.Token;
        _profileLoading = true;
        SignOutButton.IsEnabled = false;
        CloseNotice();
        _user = _auth.CurrentUser;
        ApplyProfile(_user);
        try
        {
            try
            {
                _user = await _client.Auth.GetCurrentUserAsync(token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !token.IsCancellationRequested)
            {
                _user = _client.Auth.CurrentUser;
                ShowNotice("资料刷新失败", _user is null ? ex.Message : $"已显示缓存资料。{ex.Message}",
                    InfoBarSeverity.Warning);
            }
            token.ThrowIfCancellationRequested();
            ApplyProfile(_user);
            await LoadAvatarAsync(_user, token);
            token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested) ShowNotice("资料加载失败", ex.Message);
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                _profileLoading = false;
                SignOutButton.IsEnabled = !_signingOut;
            }
        }
        if (!token.IsCancellationRequested) await LoadItemsAsync(reset: true);
    }

    private void ApplyProfile(ZhihuUser? user)
    {
        ProfileName.Text = user?.Name ?? "知乎用户";
        ProfileAvatar.DisplayName = user?.Name ?? "知乎用户";
        var headline = user?.Headline;
        ProfileHeadline.Text = string.IsNullOrWhiteSpace(headline) ? "尚未填写个人简介" : headline;
        AnswerCountText.Text = user?.AnswerCount.ToString("N0") ?? "—";
        ArticleCountText.Text = user?.ArticlesCount.ToString("N0") ?? "—";
        VoteupCountText.Text = user?.VoteupCount.ToString("N0") ?? "—";
        FollowingCountText.Text = user?.FollowingCount.ToString("N0") ?? "—";
        FollowerCountText.Text = user?.FollowerCount.ToString("N0") ?? "—";
    }

    private async Task LoadAvatarAsync(ZhihuUser? user, CancellationToken token)
    {
        ProfileAvatar.ProfilePicture = null;
        if (user is null) return;
        try
        {
            var avatar = await ZhihuImageLoader.LoadAsync(user.AvatarUrl, 160, token);
            token.ThrowIfCancellationRequested();
            ProfileAvatar.ProfilePicture = avatar;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested) ShowNotice("头像加载失败", ex.Message, InfoBarSeverity.Warning);
        }
    }

    private async Task LoadItemsAsync(bool reset)
    {
        if (!_loaded || _lifetime is null || _signingOut || (!reset && (_contentLoading || _isEnd))) return;
        if (reset)
        {
            _contentCancellation?.Cancel();
            _contentCancellation?.Dispose();
            _contentCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _offset = 0;
            _isEnd = false;
            _itemKeys.Clear();
            ProfileCards.Children.Clear();
            LoadMoreButton.Visibility = Visibility.Collapsed;
            EmptyContentText.Visibility = Visibility.Collapsed;
        }
        if (_contentCancellation is null) return;
        var token = _contentCancellation.Token;
        var tab = ActiveTab;
        _contentLoading = true;
        ContentBusy.IsActive = true;
        ContentBusy.Visibility = Visibility.Visible;
        LoadMoreButton.IsEnabled = false;
        LoadMoreButton.Content = "加载更多";
        AutomationProperties.SetName(ContentBusy, tab switch
        {
            "articles" => "正在加载我的文章",
            "bookmarks" => "正在加载本地收藏",
            _ => "正在加载我的回答"
        });
        EmptyContentText.Text = tab switch
        {
            "articles" => "暂无文章",
            "bookmarks" => "暂无本地收藏",
            _ => "暂无回答"
        };
        try
        {
            IReadOnlyList<ZhihuFeedItem> items;
            if (tab == "bookmarks")
            {
                items = _bookmarks.Items;
                _isEnd = true;
                if (_bookmarks.LoadError is { } error) ShowNotice("本地收藏", error);
            }
            else
            {
                var urlToken = _user?.UrlToken;
                if (string.IsNullOrWhiteSpace(urlToken))
                    throw new InvalidOperationException("账号资料暂不可用，请按 F5 或点击标题栏刷新重试。");
                var page = tab == "articles"
                    ? await _client.Content.GetMemberArticlesAsync(urlToken, _offset, cancellationToken: token)
                    : await _client.Content.GetMemberAnswersAsync(urlToken, _offset, cancellationToken: token);
                token.ThrowIfCancellationRequested();
                items = page.Items;
                _isEnd = page.IsEnd || items.Count == 0;
            }
            token.ThrowIfCancellationRequested();
            foreach (var item in items) AddCard(item);
            _offset += items.Count;
            LoadMoreButton.Visibility = _isEnd ? Visibility.Collapsed : Visibility.Visible;
            EmptyContentText.Visibility = _itemKeys.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (reset)
            {
                var tabName = tab switch { "articles" => "我的文章", "bookmarks" => "本地收藏", _ => "我的回答" };
                AccessibilityAnnouncer.Announce(
                    ProfileTabs,
                    _itemKeys.Count == 0 ? $"{tabName}暂无内容" : $"{tabName}已加载 {_itemKeys.Count} 条内容",
                    "ZhihuFluent.ProfileLoaded");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                ShowNotice("内容加载失败", ex.Message);
                LoadMoreButton.Content = "重试";
                LoadMoreButton.Visibility = tab == "bookmarks" ? Visibility.Collapsed : Visibility.Visible;
                if (_itemKeys.Count == 0)
                {
                    EmptyContentText.Text = "内容暂时无法加载，请重试。";
                    EmptyContentText.Visibility = Visibility.Visible;
                }
            }
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                _contentLoading = false;
                ContentBusy.IsActive = false;
                ContentBusy.Visibility = Visibility.Collapsed;
                LoadMoreButton.IsEnabled = true;
            }
        }
    }

    private void AddCard(ZhihuFeedItem item)
    {
        var id = string.IsNullOrWhiteSpace(item.TargetId) ? item.Id : item.TargetId;
        if (!_itemKeys.Add($"{item.Kind}:{id}")) return;

        var webUrl = BuildWebUrl(item, id);
        var body = new StackPanel { Spacing = 8 };
        var titleBlock = new TextBlock
        {
            Text = item.Title,
            Style = (Style)Application.Current.Resources["FeedTitleTextStyle"],
            FontSize = 16,
            LineHeight = 24
        };
        AutomationProperties.SetHeadingLevel(titleBlock, AutomationHeadingLevel.Level3);
        body.Children.Add(titleBlock);
        if (!string.IsNullOrWhiteSpace(item.Excerpt))
        {
            body.Children.Add(new TextBlock
            {
                Text = item.Excerpt,
                Style = (Style)Application.Current.Resources["FeedExcerptTextStyle"],
                MaxLines = 2
            });
        }
        var date = item.UpdatedTime > DateTimeOffset.UnixEpoch ? item.UpdatedTime : item.CreatedTime;
        var metadata = $"{item.VoteupCount:N0} 赞同 · {item.CommentCount:N0} 评论";
        if (date > DateTimeOffset.UnixEpoch) metadata += $" · {date.ToLocalTime():yyyy-MM-dd}";
        body.Children.Add(new TextBlock
        {
            Text = metadata,
            Style = (Style)Application.Current.Resources["FeedMetadataTextStyle"]
        });

        var flyout = new MenuFlyout();
        var openInBrowser = new MenuFlyoutItem
        {
            Text = "在浏览器中打开",
            Icon = new FluentSymbolIcon { Symbol = FluentSymbol.Open }
        };
        openInBrowser.Click += async (_, _) => await NativeZhihuDocumentRenderer.OpenExternalAsync(webUrl);
        var copyLink = new MenuFlyoutItem
        {
            Text = "复制链接",
            Icon = new FluentSymbolIcon { Symbol = FluentSymbol.Copy }
        };
        copyLink.Click += (_, _) => NativeZhihuDocumentRenderer.CopyToClipboard(webUrl);
        flyout.Items.Add(openInBrowser);
        flyout.Items.Add(copyLink);

        var open = new Button
        {
            Content = body,
            Style = (Style)Application.Current.Resources["FluentSubtleButtonStyle"],
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(20, 16, 20, 16),
            CornerRadius = new CornerRadius(10),
            ContextFlyout = flyout
        };
        AutomationProperties.SetName(open, $"打开 {item.Title}，{metadata}");
        open.Click += (_, _) =>
        {
            if (item.Kind == ZhihuContentKind.Answer && !string.IsNullOrWhiteSpace(item.QuestionId))
                App.Current.MainWindow?.NavigateToReader(new ReaderNavigationRequest(item.Kind, id, item.QuestionId, item.Title));
            else
                App.Current.MainWindow?.OpenTarget(item.Kind, id);
        };

        ProfileCards.Children.Add(new Border
        {
            Style = (Style)Application.Current.Resources["FluentCardStyle"],
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(10),
            Child = open
        });
    }

    private static string BuildWebUrl(ZhihuFeedItem item, string id) => item.Kind switch
    {
        ZhihuContentKind.Article => $"https://zhuanlan.zhihu.com/p/{id}",
        ZhihuContentKind.Question => $"https://www.zhihu.com/question/{(string.IsNullOrWhiteSpace(item.QuestionId) ? id : item.QuestionId)}",
        ZhihuContentKind.Pin => $"https://www.zhihu.com/pin/{id}",
        _ => !string.IsNullOrWhiteSpace(item.QuestionId)
            ? $"https://www.zhihu.com/question/{item.QuestionId}/answer/{id}"
            : $"https://www.zhihu.com/answer/{id}"
    };

    private async void ProfileScroll_ViewChanged(object sender, ScrollViewerViewChangedEventArgs args)
    {
        if (_contentLoading || _isEnd || _profileLoading || _signingOut) return;
        if (ProfileScroll.ScrollableHeight > 0 && ProfileScroll.VerticalOffset >= ProfileScroll.ScrollableHeight - 240)
            await LoadItemsAsync(reset: false);
    }

    private async void ProfileTabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_suppressTabSelection || !_loaded || _profileLoading || _signingOut) return;
        CloseNotice();
        await LoadItemsAsync(reset: true);
    }

    private async void LoadMore_Click(object sender, RoutedEventArgs args)
    {
        CloseNotice();
        await LoadItemsAsync(reset: false);
    }

    private void AccountSettings_Click(object sender, RoutedEventArgs args) => App.Current.MainWindow?.OpenSettings();

    private async void SignOut_Click(object sender, RoutedEventArgs args)
    {
        if (!_loaded || _lifetime is null || _signingOut || _profileLoading) return;
        var token = _lifetime.Token;
        _signingOut = true;
        AccountSettingsButton.IsEnabled = false;
        SignOutButton.IsEnabled = false;
        ProfileTabs.IsEnabled = false;
        LoadMoreButton.IsEnabled = false;
        try
        {
            await _auth.SignOutAsync(token);
            token.ThrowIfCancellationRequested();
            App.Current.SwitchToStartup(clearWebCookies: true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested) ShowNotice("退出登录失败", ex.Message);
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                _signingOut = false;
                AccountSettingsButton.IsEnabled = true;
                SignOutButton.IsEnabled = true;
                ProfileTabs.IsEnabled = true;
                LoadMoreButton.IsEnabled = !_contentLoading;
            }
        }
    }

    private void ProfileNotice_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        ProfileNotice.Visibility = Visibility.Collapsed;
    }

    private void CloseNotice()
    {
        ProfileNotice.IsOpen = false;
        ProfileNotice.Visibility = Visibility.Collapsed;
    }

    private void ShowNotice(string title, string message, InfoBarSeverity severity = InfoBarSeverity.Error)
    {
        ProfileNotice.Severity = severity;
        ProfileNotice.Title = title;
        ProfileNotice.Message = message;
        ProfileNotice.Visibility = Visibility.Visible;
        ProfileNotice.IsOpen = true;
        AccessibilityAnnouncer.Announce(ProfileNotice, $"{title}：{message}", "ZhihuFluent.ProfileNotice");
    }
}
