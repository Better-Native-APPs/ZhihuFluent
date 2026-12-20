using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using ZhihuFluent.App.Rendering;
using ZhihuFluent.App.Services;
using ZhihuKernel.Abstractions;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;
using FluentIconVariant = FluentIcons.Common.IconVariant;
using FluentSymbol = FluentIcons.Common.Symbol;
using FluentSymbolIcon = FluentIcons.WinUI.SymbolIcon;
using FontWeights = Microsoft.UI.Text.FontWeights;

namespace ZhihuFluent.App.Pages;

public sealed record FeedNavigationRequest(string Kind, string? Query = null);

public sealed partial class FeedPage : Page
{
    private readonly IZhihuClient _client;
    private readonly AppSettingsService _settings;
    private readonly LocalBookmarkService _bookmarks;
    private readonly LocalHistoryService _history;
    private readonly PinnedItemsService _pinnedItems;
    private readonly HashSet<string> _feedIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ZhihuVoteType> _votes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (ZhihuFeedItem Item, Button Up, Button Down, Button Bookmark)> _cardActions = new(StringComparer.Ordinal);
    private readonly List<(TextBlock Title, TextBlock? Excerpt)> _cardTextBlocks = [];
    private FeedNavigationRequest _request = new("recommend");
    private CancellationTokenSource? _feedCancellation;
    private CancellationTokenSource? _sidebarHotCancellation;
    private IReadOnlyList<ZhihuHotItem>? _cachedHotItems;
    private bool _sidebarHotLoading;
    private string? _nextUrl;
    private string? _collectionId;
    private int _offset;
    private bool _feedLoading;
    private bool _feedIsEnd;
    private bool _feedFailed;
    private bool _collectionsLoading;
    private bool _hasLoadedOnce;
    private bool _pendingReload;
    private bool _settingsSubscribed;
    private bool _historySubscribed;
    private Storyboard? _commentsStoryboard;
    private Control? _commentsPreviousFocus;
    private (long Timestamp, double Target)? _sidebarWheelScroll;

    public bool IsSearchMode => _request.Kind == "search";

    public FeedPage()
    {
        InitializeComponent();
        NavigationCacheMode = NavigationCacheMode.Required;
        _client = App.Services.GetRequiredService<IZhihuClient>();
        _settings = App.Services.GetRequiredService<AppSettingsService>();
        _bookmarks = App.Services.GetRequiredService<LocalBookmarkService>();
        _history = App.Services.GetRequiredService<LocalHistoryService>();
        _pinnedItems = App.Services.GetRequiredService<PinnedItemsService>();
        CommentsPane.CloseRequested += (_, _) => CloseComments();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    protected override void OnNavigatedTo(NavigationEventArgs args)
    {
        base.OnNavigatedTo(args);
        if (args.NavigationMode == NavigationMode.Back)
        {
            if (_request.Kind == "history" && IsLoaded)
            {
                _ = LoadFeedAsync(reset: true);
                return;
            }
            UpdateBookmarkButtons();
            UpdateSidebarBookmarks();
            UpdateSidebarVisibility();
            return;
        }
        var incoming = args.Parameter as FeedNavigationRequest ?? new FeedNavigationRequest("recommend");
        if (!_hasLoadedOnce || incoming != _request || _feedIds.Count == 0 || incoming.Kind == "history")
        {
            _request = incoming;
            _collectionId = null;
            if (IsLoaded)
            {
                UpdateSidebarVisibility();
                _ = LoadFeedAsync(reset: true);
            }
            else _pendingReload = true;
        }
        else
        {
            UpdateBookmarkButtons();
            UpdateSidebarBookmarks();
            UpdateSidebarVisibility();
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs args)
    {
        base.OnNavigatedFrom(args);
        CloseComments();
    }

    public async Task LoadRequestAsync(FeedNavigationRequest request)
    {
        _request = request;
        _collectionId = null;
        if (IsLoaded) await LoadFeedAsync(reset: true);
        else _pendingReload = true;
    }

    public Task RefreshAsync() => LoadFeedAsync(reset: true);

    public bool TryHandleBack()
    {
        if (CommentsOverlay.Visibility == Visibility.Visible)
        {
            CloseComments();
            return true;
        }
        return false;
    }

    private async void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (!_settingsSubscribed)
        {
            _settings.Changed += OnSettingsChanged;
            _settingsSubscribed = true;
        }
        if (!_historySubscribed)
        {
            _history.Changed += OnHistoryChanged;
            _historySubscribed = true;
        }
        if (!BackToTopShadow.Receivers.Contains(FeedWorkspaceGrid))
            BackToTopShadow.Receivers.Add(FeedWorkspaceGrid);
        if (!RefreshFabShadow.Receivers.Contains(FeedWorkspaceGrid))
            RefreshFabShadow.Receivers.Add(FeedWorkspaceGrid);
        ApplyAllFeedCardTypography();
        UpdateSidebarBookmarks();
        UpdateSidebarVisibility();
        if (_pendingReload || !_hasLoadedOnce)
        {
            _pendingReload = false;
            await LoadFeedAsync(reset: true);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        if (_settingsSubscribed)
        {
            _settings.Changed -= OnSettingsChanged;
            _settingsSubscribed = false;
        }
        if (_historySubscribed)
        {
            _history.Changed -= OnHistoryChanged;
            _historySubscribed = false;
        }
        _sidebarHotCancellation?.Cancel();
        _sidebarHotCancellation?.Dispose();
        _sidebarHotCancellation = null;
    }

    private void OnSettingsChanged(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(ApplyAllFeedCardTypography);

    private void OnHistoryChanged(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(() =>
    {
        if (IsLoaded && _request.Kind == "history" && !_feedLoading)
            _ = LoadFeedAsync(reset: true);
    });

    private void ApplyFeedCardTypography(TextBlock title, TextBlock? excerpt)
    {
        var current = _settings.Current;
        var readingFont = AppSettingsService.ResolveReadingFontFamily(current);
        var baseSize = current.FontSize;
        var titleSize = Math.Clamp(baseSize + 2, 18, 24);
        title.FontFamily = readingFont;
        title.FontSize = titleSize;
        title.LineHeight = Math.Round(titleSize * 1.44);
        title.FontWeight = FontWeights.Bold;
        if (excerpt is not null)
        {
            var excerptSize = Math.Clamp(Math.Max(15, baseSize - 1), 15, 22);
            excerpt.FontFamily = readingFont;
            excerpt.FontSize = excerptSize;
            excerpt.LineHeight = Math.Round(excerptSize * 1.62);
            excerpt.MaxLines = 4;
        }
    }

    private void ApplyAllFeedCardTypography()
    {
        foreach (var (title, excerpt) in _cardTextBlocks)
            ApplyFeedCardTypography(title, excerpt);
    }

    private async Task LoadFeedAsync(bool reset)
    {
        if (!reset && (_feedLoading || _feedIsEnd)) return;
        if (reset)
        {
            _feedCancellation?.Cancel();
            _feedCancellation?.Dispose();
            _feedCancellation = new CancellationTokenSource();
            CloseComments();
            _feedIds.Clear();
            _votes.Clear();
            _cardActions.Clear();
            _cardTextBlocks.Clear();
            FeedCards.Children.Clear();
            _nextUrl = null;
            _offset = 0;
            _feedIsEnd = false;
            _feedFailed = false;
            FeedScroll.ChangeView(null, 0, null, disableAnimation: true);
            BackToTopButton.Visibility = Visibility.Collapsed;
            HideNotice();
            EmptyFeed.Visibility = Visibility.Collapsed;
            CollectionPicker.Visibility = Visibility.Collapsed;
            ClearHistoryButton.Visibility = Visibility.Collapsed;
            UpdateSidebarVisibility();
        }
        _feedCancellation ??= new CancellationTokenSource();
        var token = _feedCancellation.Token;
        _hasLoadedOnce = true;
        _feedLoading = true;
        _feedFailed = false;
        FeedRetryButton.Visibility = Visibility.Collapsed;
        FeedBusy.IsActive = reset;
        FeedBusy.Visibility = reset ? Visibility.Visible : Visibility.Collapsed;
        MoreFeedBusy.IsActive = !reset;
        MoreFeedBusy.Visibility = reset ? Visibility.Collapsed : Visibility.Visible;
        FeedTitle.Text = _request.Kind switch
        {
            "hot" => "热榜",
            "following" => "关注",
            "collections" => "收藏夹",
            "history" => "历史记录",
            "search" => $"搜索 · {_request.Query}",
            _ => "推荐"
        };
        AutomationProperties.SetName(FeedBusy, _request.Kind switch
        {
            "hot" => "正在加载热榜内容",
            "following" => "正在加载关注动态",
            "collections" => "正在加载收藏夹内容",
            "history" => "正在加载浏览历史",
            "search" => "正在搜索知乎内容",
            _ => "正在加载推荐内容"
        });
        EmptyFeed.Text = _request.Kind == "history"
            ? "还没有浏览历史，打开任意回答或文章后会自动记录"
            : "暂时没有内容，试试点击右下角刷新或切换热榜";
        try
        {
            IReadOnlyList<ZhihuFeedItem> items;
            bool isEnd;
            switch (_request.Kind)
            {
                case "hot":
                    var hot = await _client.Hot.GetHotListAsync(cancellationToken: token);
                    _cachedHotItems = hot;
                    RenderSidebarHotItems(hot);
                    items = hot.Select(x => CreateHotItem(x)).ToArray();
                    isEnd = true;
                    break;
                case "following":
                    var following = await _client.Feed.GetFollowingFeedAsync(_nextUrl, cancellationToken: token);
                    token.ThrowIfCancellationRequested();
                    items = following.Items;
                    _nextUrl = following.NextUrl;
                    isEnd = following.IsEnd || _nextUrl is null;
                    break;
                case "search":
                    var search = await _client.Search.SearchAsync(_request.Query ?? "", _offset, cancellationToken: token);
                    items = search.Items;
                    isEnd = search.IsEnd;
                    break;
                case "history":
                    items = _history.Items;
                    isEnd = true;
                    ClearHistoryButton.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                    break;
                case "collections":
                    if (reset) await LoadCollectionsAsync(token);
                    token.ThrowIfCancellationRequested();
                    if (_collectionId == "local")
                    {
                        items = _bookmarks.Items;
                        isEnd = true;
                        if (_bookmarks.LoadError is { } error) ShowError("本地收藏", error);
                    }
                    else if (_collectionId is { Length: > 0 })
                    {
                        var collection = await _client.Collections.GetCollectionItemsAsync(_collectionId, _offset, cancellationToken: token);
                        items = collection.Items;
                        isEnd = collection.IsEnd;
                    }
                    else
                    {
                        items = [];
                        isEnd = true;
                    }
                    break;
                default:
                    var recommend = await _client.Feed.GetRecommendFeedAsync(_nextUrl, cancellationToken: token);
                    token.ThrowIfCancellationRequested();
                    items = recommend.Items;
                    _nextUrl = recommend.NextUrl;
                    isEnd = recommend.IsEnd || _nextUrl is null;
                    break;
            }
            token.ThrowIfCancellationRequested();
            foreach (var item in items) AddCard(item, token);
            _offset += items.Count;
            _feedIsEnd = isEnd || items.Count == 0;
            EmptyFeed.Visibility = _feedIds.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (reset)
            {
                AccessibilityAnnouncer.Announce(
                    FeedTitle,
                    _feedIds.Count == 0 ? $"{FeedTitle.Text}暂无内容" : $"{FeedTitle.Text}已加载 {_feedIds.Count} 条内容",
                    "ZhihuFluent.FeedLoaded");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                ShowError("内容加载失败", ex);
                _feedFailed = true;
                FeedRetryButton.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                _feedLoading = false;
                FeedBusy.IsActive = false;
                FeedBusy.Visibility = Visibility.Collapsed;
                MoreFeedBusy.IsActive = false;
                MoreFeedBusy.Visibility = Visibility.Collapsed;
            }
        }
    }

    private async Task LoadCollectionsAsync(CancellationToken token)
    {
        _collectionsLoading = true;
        CollectionPicker.Items.Clear();
        CollectionPicker.Items.Add(new ComboBoxItem { Content = "本地阅读收藏", Tag = "local" });
        try
        {
            var offset = 0;
            ZhihuPagedResult<ZhihuCollection> page;
            do
            {
                page = await _client.Collections.GetMyCollectionsAsync(offset, cancellationToken: token);
                token.ThrowIfCancellationRequested();
                foreach (var collection in page.Items)
                    CollectionPicker.Items.Add(new ComboBoxItem { Content = $"{collection.Title} · {collection.ItemCount}", Tag = collection.Id });
                offset += page.Items.Count;
            } while (!page.IsEnd && page.Items.Count > 0);
        }
        catch (ZhihuApiException ex) when (RequiresSignIn(ex)) { throw; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ShowError("云端收藏夹暂不可用", ex);
        }
        finally { _collectionsLoading = false; }
        var selected = CollectionPicker.Items.OfType<ComboBoxItem>().FirstOrDefault(x => (string?)x.Tag == _collectionId)
            ?? CollectionPicker.Items.OfType<ComboBoxItem>().Skip(1).FirstOrDefault()
            ?? (ComboBoxItem)CollectionPicker.Items[0];
        _collectionsLoading = true;
        CollectionPicker.SelectedItem = selected;
        _collectionId = (string)selected.Tag;
        CollectionPicker.Visibility = Visibility.Visible;
        _collectionsLoading = false;
    }

    private void AddCard(ZhihuFeedItem item, CancellationToken token)
    {
        var key = Key(item);
        if (!_feedIds.Add(key)) return;

        var body = new StackPanel { Spacing = 12 };
        var content = new StackPanel { Spacing = 10 };

        int? hotRankValue = null;
        if (_request.Kind == "hot")
        {
            var rank = _feedIds.Count;
            var metrics = item.ActionText ?? "";
            var separator = metrics.IndexOf(" · ", StringComparison.Ordinal);
            if (separator >= 0 && int.TryParse(metrics[..separator], out var hotRank))
            {
                rank = hotRank;
                metrics = metrics[(separator + 3)..];
            }
            hotRankValue = rank;
            var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            var rankColor = rank switch
            {
                1 => Windows.UI.Color.FromArgb(255, 255, 90, 31),
                2 => Windows.UI.Color.FromArgb(255, 255, 138, 0),
                3 => Windows.UI.Color.FromArgb(255, 245, 180, 0),
                _ => (Windows.UI.Color?)null
            };
            var rankBadge = new Border
            {
                MinWidth = 26,
                Height = 26,
                Padding = new Thickness(6, 0, 6, 0),
                CornerRadius = new CornerRadius(4),
                Background = rankColor is { } c
                    ? new SolidColorBrush(Windows.UI.Color.FromArgb(30, c.R, c.G, c.B))
                    : ResourceBrush("SubtleFillColorSecondaryBrush"),
                Child = new TextBlock
                {
                    Text = rank.ToString(),
                    FontSize = 14,
                    FontWeight = FontWeights.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = rankColor is { } fc
                        ? new SolidColorBrush(fc)
                        : ResourceBrush("TextFillColorTertiaryBrush")
                }
            };
            AutomationProperties.SetAccessibilityView(rankBadge, AccessibilityView.Raw);
            header.Children.Add(rankBadge);
            if (!string.IsNullOrWhiteSpace(metrics))
            {
                header.Children.Add(new TextBlock
                {
                    Text = metrics,
                    Style = ResourceStyle("FeedMetadataTextStyle"),
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            content.Children.Add(header);
        }
        else if (item.Kind == ZhihuContentKind.Article)
        {
            var articleBadge = new Border
            {
                Background = ResourceBrush("ControlFillColorDefaultBrush"),
                BorderBrush = ResourceBrush("ControlStrokeColorDefaultBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(7, 2, 7, 2),
                HorizontalAlignment = HorizontalAlignment.Left,
                Child = new TextBlock { Text = "专栏文章", Style = ResourceStyle("FeedMetadataTextStyle") }
            };
            AutomationProperties.SetAccessibilityView(articleBadge, AccessibilityView.Raw);
            content.Children.Add(articleBadge);
        }

        var titleBlock = new TextBlock
        {
            Text = item.Title,
            Style = ResourceStyle("FeedTitleTextStyle")
        };
        AutomationProperties.SetHeadingLevel(titleBlock, AutomationHeadingLevel.Level3);
        var titleButton = new Button
        {
            Style = ResourceStyle("FluentSubtleButtonStyle"),
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Content = titleBlock
        };
        var titleAccessibleName = hotRankValue is { } r
            ? $"热榜第 {r} 名：{item.Title}"
            : item.Kind == ZhihuContentKind.Article
                ? $"打开专栏文章：{item.Title}"
                : $"打开 {item.Title}";
        AutomationProperties.SetName(titleButton, titleAccessibleName);
        titleButton.Click += (_, _) => NavigateToItem(item);
        content.Children.Add(titleButton);

        if ((item.Kind is ZhihuContentKind.Answer or ZhihuContentKind.Article) && !string.IsNullOrWhiteSpace(item.Author.Name))
        {
            var authorRow = new Grid { ColumnSpacing = 8 };
            authorRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            authorRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            authorRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var avatar = new PersonPicture { Width = 22, Height = 22, DisplayName = item.Author.Name };
            AutomationProperties.SetAccessibilityView(avatar, AccessibilityView.Raw);
            _ = LoadAvatarAsync(avatar, item.Author.AvatarUrl, 64, token);
            authorRow.Children.Add(avatar);
            var name = new TextBlock
            {
                Text = item.Author.Name,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 180
            };
            Grid.SetColumn(name, 1);
            authorRow.Children.Add(name);
            if (!string.IsNullOrWhiteSpace(item.Author.Headline))
            {
                var headline = new TextBlock
                {
                    Text = item.Author.Headline,
                    FontSize = 12,
                    MaxLines = 1,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Foreground = ResourceBrush("TextFillColorSecondaryBrush"),
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(headline, 2);
                authorRow.Children.Add(headline);
            }
            content.Children.Add(authorRow);
        }

        TextBlock? excerptBlock = null;
        if (!string.IsNullOrWhiteSpace(item.Excerpt) || !string.IsNullOrWhiteSpace(item.ThumbnailUrl))
        {
            excerptBlock = new TextBlock
            {
                Text = item.Excerpt,
                Style = ResourceStyle("FeedExcerptTextStyle"),
                MaxLines = 4
            };
        }
        ApplyFeedCardTypography(titleBlock, excerptBlock);
        _cardTextBlocks.Add((titleBlock, excerptBlock));
        if (!string.IsNullOrWhiteSpace(item.ThumbnailUrl) && excerptBlock is not null)
        {
            var preview = new Grid { ColumnSpacing = 16 };
            preview.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            preview.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            preview.Children.Add(excerptBlock);
            var thumbnail = new Border
            {
                Width = 168,
                Height = 105,
                CornerRadius = new CornerRadius(4),
                Background = ResourceBrush("SubtleFillColorSecondaryBrush")
            };
            AutomationProperties.SetAccessibilityView(thumbnail, AccessibilityView.Raw);
            Grid.SetColumn(thumbnail, 1);
            preview.Children.Add(thumbnail);
            content.Children.Add(preview);
            _ = LoadThumbnailAsync(thumbnail, item.ThumbnailUrl, token);
        }
        else if (excerptBlock is not null && !string.IsNullOrWhiteSpace(item.Excerpt))
        {
            content.Children.Add(excerptBlock);
        }

        if (_request.Kind != "hot" && !string.IsNullOrWhiteSpace(item.ActionText))
        {
            content.Children.Add(new TextBlock
            {
                Text = item.ActionText,
                Style = ResourceStyle("FeedMetadataTextStyle")
            });
        }

        var card = new Border { Style = ResourceStyle("FluentCardStyle"), Child = body };
        card.ContextFlyout = BuildCardContextFlyout(item);
        card.PointerEntered += (_, _) => card.Background = ResourceBrush("ZhihuCardHoverBrush");
        card.PointerExited += (_, _) => card.Background = ResourceBrush("CardBackgroundFillColorDefaultBrush");

        var open = new Border
        {
            Child = content,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            IsTapEnabled = true,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        open.Tapped += (_, args) =>
        {
            args.Handled = true;
            NavigateToItem(item);
        };
        body.Children.Add(open);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var vote = _votes.GetValueOrDefault(ContentId(item), item.UserVote);
        var upCountText = FormatCount(item.VoteupCount);
        var up = CreateVoteButton(
            FluentSymbol.CaretUp,
            $"赞同 {upCountText}",
            vote == ZhihuVoteType.Up,
            vote == ZhihuVoteType.Up ? $"已赞同，{upCountText} 赞同" : $"赞同，{upCountText} 赞同");
        var down = CreateVoteButton(
            FluentSymbol.CaretDown,
            null,
            vote == ZhihuVoteType.Down,
            vote == ZhihuVoteType.Down ? "已反对" : "反对");
        down.Padding = new Thickness(8, 5, 8, 5);
        var canVote = item.Kind == ZhihuContentKind.Answer;
        up.Visibility = down.Visibility = canVote ? Visibility.Visible : Visibility.Collapsed;
        up.Click += async (_, _) => await VoteFeedAsync(item, ZhihuVoteType.Up, up, down);
        down.Click += async (_, _) => await VoteFeedAsync(item, ZhihuVoteType.Down, up, down);

        var commentsCountText = FormatCount(item.CommentCount);
        var comments = CreateActionButton(FluentSymbol.Comment, $"{commentsCountText} 条评论", $"评论，{commentsCountText} 条评论");
        comments.Visibility = item.Kind is ZhihuContentKind.Answer or ZhihuContentKind.Article
            ? Visibility.Visible
            : Visibility.Collapsed;
        comments.Click += async (_, _) => await ShowCommentsAsync(item.Kind, ContentId(item), item.CommentCount, comments);

        var isSaved = _bookmarks.Contains(item);
        var bookmark = CreateActionButton(FluentSymbol.Bookmark, isSaved ? "已收藏" : "收藏", isSaved ? "已收藏" : "收藏", filled: isSaved);
        bookmark.Click += (_, _) => ToggleBookmark(item);

        _cardActions[key] = (item, up, down, bookmark);
        if (canVote)
        {
            actions.Children.Add(up);
            actions.Children.Add(down);
        }
        if (comments.Visibility == Visibility.Visible) actions.Children.Add(comments);
        actions.Children.Add(bookmark);
        body.Children.Add(actions);

        FeedCards.Children.Add(card);
    }

    private MenuFlyout BuildCardContextFlyout(ZhihuFeedItem item)
    {
        var flyout = new MenuFlyout();
        var url = GetCanonicalUrl(item.Kind, ContentId(item), item.QuestionId);

        var openBrowser = new MenuFlyoutItem
        {
            Text = "在浏览器中打开",
            Icon = new FluentSymbolIcon { Symbol = FluentSymbol.Open }
        };
        openBrowser.Click += async (_, _) => await OpenInBrowserAsync(url);
        flyout.Items.Add(openBrowser);

        var copyLink = new MenuFlyoutItem
        {
            Text = "复制链接",
            Icon = new FluentSymbolIcon { Symbol = FluentSymbol.Copy }
        };
        copyLink.Click += (_, _) => CopyLink(url);
        flyout.Items.Add(copyLink);

        if (!string.IsNullOrWhiteSpace(item.QuestionId))
        {
            var allAnswers = new MenuFlyoutItem
            {
                Text = "查看全部回答",
                Icon = new FluentSymbolIcon { Symbol = FluentSymbol.TextBulletList }
            };
            allAnswers.Click += (_, _) => App.Current.MainWindow?.NavigateToQuestion(
                new QuestionNavigationRequest(item.QuestionId, item.Title));
            flyout.Items.Add(allAnswers);
        }

        flyout.Items.Add(new MenuFlyoutSeparator());

        var bookmarkItem = new MenuFlyoutItem
        {
            Text = _bookmarks.Contains(item) ? "取消收藏" : "收藏",
            Icon = new FluentSymbolIcon { Symbol = FluentSymbol.Bookmark }
        };
        bookmarkItem.Click += (_, _) => ToggleBookmark(item);
        flyout.Items.Add(bookmarkItem);

        var pinnedItem = PinnedItemsService.FromFeedItem(item);
        var pinItem = new MenuFlyoutItem
        {
            Text = _pinnedItems.IsPinned(pinnedItem.Id) ? "取消顶栏固定" : "固定到顶栏",
            Icon = new FluentSymbolIcon { Symbol = FluentSymbol.Pin }
        };
        AutomationProperties.SetAutomationId(pinItem, "FeedCard_TogglePin");
        AutomationProperties.SetName(pinItem, pinItem.Text);
        AutomationProperties.SetAccessibilityView(pinItem.Icon, AccessibilityView.Raw);
        pinItem.Click += (_, _) => TogglePinnedItem(pinnedItem);
        flyout.Items.Add(pinItem);

        if (!string.IsNullOrWhiteSpace(item.Author.UrlToken))
        {
            var pinAuthor = new MenuFlyoutItem
            {
                Text = "固定作者到顶栏",
                Icon = new FluentSymbolIcon { Symbol = FluentSymbol.Person }
            };
            AutomationProperties.SetAutomationId(pinAuthor, "FeedCard_PinAuthor");
            AutomationProperties.SetName(pinAuthor, $"固定作者 {item.Author.Name} 到顶栏");
            AutomationProperties.SetAccessibilityView(pinAuthor.Icon, AccessibilityView.Raw);
            pinAuthor.Click += (_, _) => App.Current.MainWindow?.PinItemWithFeedback(PinnedItemsService.FromUser(item.Author));
            flyout.Items.Add(pinAuthor);
        }

        flyout.Opening += (_, _) =>
        {
            bookmarkItem.Text = _bookmarks.Contains(item) ? "取消收藏" : "收藏";
            pinItem.Text = _pinnedItems.IsPinned(pinnedItem.Id) ? "取消顶栏固定" : "固定到顶栏";
            AutomationProperties.SetName(pinItem, pinItem.Text);
        };

        return flyout;
    }

    private void TogglePinnedItem(PinnedItem item)
    {
        try
        {
            if (_pinnedItems.IsPinned(item.Id))
            {
                _pinnedItems.Unpin(item.Id);
                AccessibilityAnnouncer.Announce(FeedRoot, $"已取消顶栏固定：{item.Title}", "ZhihuFluent.Unpin");
            }
            else App.Current.MainWindow?.PinItemWithFeedback(item);
        }
        catch (Exception ex) { ShowError("固定栏未保存", ex); }
    }

    private void NavigateToItem(ZhihuFeedItem item)
    {
        if (item.Kind == ZhihuContentKind.Question)
        {
            var qId = string.IsNullOrWhiteSpace(item.QuestionId) ? ContentId(item) : item.QuestionId;
            App.Current.MainWindow?.NavigateToQuestion(new QuestionNavigationRequest(qId, item.Title));
        }
        else
        {
            App.Current.MainWindow?.NavigateToReader(new ReaderNavigationRequest(
                item.Kind,
                ContentId(item),
                string.IsNullOrWhiteSpace(item.QuestionId) ? null : item.QuestionId,
                item.Title));
        }
    }

    private void ToggleBookmark(ZhihuFeedItem item)
    {
        try
        {
            var added = _bookmarks.Toggle(item);
            UpdateBookmarkButtons();
            UpdateSidebarBookmarks();
            App.Current.MainWindow?.ShowNotice(
                added ? "已加入本地收藏" : "已取消本地收藏",
                added ? "可在左侧“收藏夹 · 本地阅读收藏”中随时回顾。" : "已从本地阅读收藏移除。");
        }
        catch (Exception ex) { ShowError("本地收藏未保存", ex); }
    }

    private async Task VoteFeedAsync(ZhihuFeedItem item, ZhihuVoteType requested, Button upButton, Button downButton)
    {
        if (item.Kind != ZhihuContentKind.Answer) return;
        var id = ContentId(item);
        var previous = _votes.GetValueOrDefault(id, item.UserVote);
        var vote = previous == requested ? ZhihuVoteType.Neutral : requested;
        upButton.IsEnabled = downButton.IsEnabled = false;
        try
        {
            if (!await _client.Content.VoteAnswerAsync(id, vote))
                throw new InvalidOperationException("知乎未接受本次投票，请稍后重试。");
            _votes[id] = vote;
            UpdateVoteButtons();
            var voteStatus = vote switch
            {
                ZhihuVoteType.Up => "已赞同",
                ZhihuVoteType.Down => "已反对",
                _ => previous == ZhihuVoteType.Up ? "已取消赞同" : "已取消反对"
            };
            AccessibilityAnnouncer.Announce(upButton, voteStatus, "ZhihuFluent.Vote");
        }
        catch (Exception ex) { ShowError("投票失败", ex); }
        finally { upButton.IsEnabled = downButton.IsEnabled = true; }
    }

    private void UpdateVoteButtons()
    {
        foreach (var (item, up, down, _) in _cardActions.Values)
        {
            var vote = _votes.GetValueOrDefault(ContentId(item), item.UserVote);
            var count = Math.Max(0, item.VoteupCount + (vote == ZhihuVoteType.Up ? 1 : 0) - (item.UserVote == ZhihuVoteType.Up ? 1 : 0));
            var countText = FormatCount(count);
            UpdateVoteButton(
                up,
                FluentSymbol.CaretUp,
                $"赞同 {countText}",
                vote == ZhihuVoteType.Up,
                vote == ZhihuVoteType.Up ? $"已赞同，{countText} 赞同" : $"赞同，{countText} 赞同");
            UpdateVoteButton(
                down,
                FluentSymbol.CaretDown,
                null,
                vote == ZhihuVoteType.Down,
                vote == ZhihuVoteType.Down ? "已反对" : "反对");
        }
    }

    private void UpdateBookmarkButtons()
    {
        foreach (var (item, _, _, bookmark) in _cardActions.Values)
        {
            var saved = _bookmarks.Contains(item);
            SetActionButtonState(bookmark, saved ? "已收藏" : "收藏", saved);
        }
    }

    private async Task ShowCommentsAsync(ZhihuContentKind kind, string targetId, int commentCount, Control? trigger = null)
    {
        if (string.IsNullOrWhiteSpace(targetId)) return;
        _commentsPreviousFocus = trigger ?? FocusManager.GetFocusedElement(XamlRoot) as Control;
        UpdateCommentsSheetLayout();
        CommentsOverlay.Visibility = Visibility.Visible;
        FeedScroll.IsHitTestVisible = false;
        AnimateCommentsOpen();
        AccessibilityAnnouncer.Announce(CommentsSheetHost, "已打开评论窗口", "ZhihuFluent.CommentsOpen");
        DispatcherQueue.TryEnqueue(() =>
        {
            if (CommentsOverlay.Visibility == Visibility.Visible) CommentsPane.FocusCloseButton();
        });
        await CommentsPane.LoadAsync(kind, targetId, commentCount);
    }

    private void UpdateCommentsSheetLayout()
    {
        if (ActualWidth >= 900)
        {
            CommentsSheetHost.HorizontalAlignment = HorizontalAlignment.Center;
            CommentsSheetHost.VerticalAlignment = VerticalAlignment.Center;
            CommentsSheetHost.Width = Math.Min(700, Math.Max(420, ActualWidth - 96));
            CommentsSheetHost.Height = Math.Min(740, Math.Max(460, ActualHeight * 0.82));
            CommentsSheetHost.CornerRadius = new CornerRadius(8);
            CommentsPane.SetSheetMode(isBottomSheet: false);
        }
        else
        {
            CommentsSheetHost.HorizontalAlignment = HorizontalAlignment.Stretch;
            CommentsSheetHost.VerticalAlignment = VerticalAlignment.Bottom;
            CommentsSheetHost.Width = double.NaN;
            CommentsSheetHost.Height = Math.Max(420, ActualHeight * 0.78);
            CommentsSheetHost.CornerRadius = new CornerRadius(8, 8, 0, 0);
            CommentsPane.SetSheetMode(isBottomSheet: true);
        }
    }

    private void AnimateCommentsOpen()
    {
        _commentsStoryboard?.Stop();
        var slide = new DoubleAnimation
        {
            From = ActualWidth < 900 ? 48 : 20,
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(220)),
            EnableDependentAnimation = true,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(slide, CommentsSheetTranslation);
        Storyboard.SetTargetProperty(slide, "Y");
        var fade = new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = new Duration(TimeSpan.FromMilliseconds(180))
        };
        Storyboard.SetTarget(fade, CommentsSheetHost);
        Storyboard.SetTargetProperty(fade, "Opacity");
        _commentsStoryboard = new Storyboard();
        _commentsStoryboard.Children.Add(slide);
        _commentsStoryboard.Children.Add(fade);
        _commentsStoryboard.Begin();
    }

    private void CloseComments()
    {
        var wasOpen = CommentsOverlay.Visibility == Visibility.Visible;
        _commentsStoryboard?.Stop();
        _commentsStoryboard = null;
        CommentsPane.Cancel();
        CommentsOverlay.Visibility = Visibility.Collapsed;
        CommentsSheetTranslation.Y = 0;
        CommentsSheetHost.Opacity = 1;
        FeedScroll.IsHitTestVisible = true;
        if (wasOpen && IsLoaded)
        {
            _commentsPreviousFocus?.Focus(FocusState.Programmatic);
            AccessibilityAnnouncer.Announce(FeedRoot, "已关闭评论窗口", "ZhihuFluent.CommentsClose");
        }
        _commentsPreviousFocus = null;
    }

    private static Button CreateVoteButton(FluentSymbol symbol, string? label, bool active, string accessibleName)
    {
        var button = new Button();
        UpdateVoteButton(button, symbol, label, active, accessibleName);
        return button;
    }

    private static void UpdateVoteButton(Button button, FluentSymbol symbol, string? label, bool active, string accessibleName)
    {
        button.Style = ResourceStyle(active ? "ZhihuVoteActiveButtonStyle" : "ZhihuVoteButtonStyle");
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var icon = new FluentSymbolIcon
        {
            Symbol = symbol,
            IconVariant = FluentIconVariant.Filled,
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        panel.Children.Add(icon);
        if (!string.IsNullOrWhiteSpace(label))
        {
            panel.Children.Add(new TextBlock
            {
                Text = label,
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        button.Content = panel;
        AutomationProperties.SetName(button, accessibleName);
    }

    private static Button CreateActionButton(FluentSymbol symbol, string label, string accessibleName, bool filled = false)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var icon = new FluentSymbolIcon
        {
            Symbol = symbol,
            IconVariant = filled ? FluentIconVariant.Filled : FluentIconVariant.Regular,
            FontSize = 15,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        content.Children.Add(icon);
        content.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        var button = new Button { Content = content, Style = ResourceStyle("FeedActionButtonStyle") };
        AutomationProperties.SetName(button, accessibleName);
        return button;
    }

    private static void SetActionButtonState(Button button, string label, bool filled)
    {
        if (button.Content is StackPanel panel)
        {
            if (panel.Children.FirstOrDefault() is FluentSymbolIcon icon)
                icon.IconVariant = filled ? FluentIconVariant.Filled : FluentIconVariant.Regular;
            if (panel.Children.LastOrDefault() is TextBlock text)
                text.Text = label;
        }
        AutomationProperties.SetName(button, label);
    }

    private static string GetCanonicalUrl(ZhihuContentKind kind, string targetId, string? questionId) => kind switch
    {
        ZhihuContentKind.Article => $"https://zhuanlan.zhihu.com/p/{targetId}",
        ZhihuContentKind.Question => $"https://www.zhihu.com/question/{(string.IsNullOrWhiteSpace(questionId) ? targetId : questionId)}",
        ZhihuContentKind.Answer when !string.IsNullOrWhiteSpace(questionId) => $"https://www.zhihu.com/question/{questionId}/answer/{targetId}",
        ZhihuContentKind.Answer => $"https://www.zhihu.com/answer/{targetId}",
        _ => "https://www.zhihu.com/"
    };

    private static async Task OpenInBrowserAsync(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;
        try { await Launcher.LaunchUriAsync(uri); }
        catch (Exception ex) { App.Current.MainWindow?.ShowNotice("无法打开浏览器", ex.Message); }
    }

    private static void CopyLink(string url)
    {
        try
        {
            var data = new DataPackage();
            data.SetText(url);
            Clipboard.SetContent(data);
            App.Current.MainWindow?.ShowNotice("已复制链接", url);
        }
        catch (Exception ex) { App.Current.MainWindow?.ShowNotice("复制失败", ex.Message); }
    }

    private static async Task LoadAvatarAsync(PersonPicture avatar, string? url, int decodeWidth, CancellationToken token)
    {
        try
        {
            var image = await ZhihuImageLoader.LoadAsync(url, decodeWidth, token);
            if (!token.IsCancellationRequested) avatar.ProfilePicture = image;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { }
    }

    private static async Task LoadThumbnailAsync(Border thumbnail, string? url, CancellationToken token)
    {
        try
        {
            var image = await ZhihuImageLoader.LoadAsync(url, 360, token);
            if (!token.IsCancellationRequested && image is not null)
                thumbnail.Background = new ImageBrush { ImageSource = image, Stretch = Stretch.UniformToFill };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { }
    }

    private void UpdateSidebarVisibility()
    {
        var width = FeedRoot.ActualWidth > 0 ? FeedRoot.ActualWidth : ActualWidth;
        var compact = width > 0 && width < 700;
        // Center Feed ALWAYS stays symmetric and dead-centered at MaxWidth 960
        FeedMainHost.Padding = compact ? new Thickness(16, 12, 16, 80) : new Thickness(24, 16, 24, 80);
        FeedMainColumn.MaxWidth = 960;

        // Only lock the 280px far-right Hot List sidebar when genuine free right margin exists:
        // (1580 - 960) / 2 = 310px >= 280px + 30px clearance (never overlaps or shifts center)
        var showSidebar = width >= 1580 &&
                          !string.Equals(_request.Kind, "hot", StringComparison.Ordinal) &&
                          !string.Equals(_request.Kind, "history", StringComparison.Ordinal);
        if (showSidebar)
        {
            RightSidebarHost.Visibility = Visibility.Visible;
            UpdateSidebarBookmarks();
            _ = EnsureSidebarHotLoadedAsync();
        }
        else
        {
            RightSidebarHost.Visibility = Visibility.Collapsed;
        }
    }

    private async Task EnsureSidebarHotLoadedAsync()
    {
        if (_cachedHotItems is { Count: > 0 })
        {
            if (SidebarHotList.Children.Count == 0) RenderSidebarHotItems(_cachedHotItems);
            return;
        }
        if (_sidebarHotLoading) return;
        _sidebarHotLoading = true;
        _sidebarHotCancellation?.Cancel();
        _sidebarHotCancellation?.Dispose();
        _sidebarHotCancellation = new CancellationTokenSource();
        var token = _sidebarHotCancellation.Token;
        SidebarHotEmpty.Visibility = Visibility.Collapsed;
        SidebarHotBusy.IsActive = true;
        SidebarHotBusy.Visibility = Visibility.Visible;
        try
        {
            var hot = await _client.Hot.GetHotListAsync(cancellationToken: token);
            token.ThrowIfCancellationRequested();
            _cachedHotItems = hot;
            RenderSidebarHotItems(hot);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!token.IsCancellationRequested)
                SidebarHotEmpty.Visibility = Visibility.Visible;
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                _sidebarHotLoading = false;
                SidebarHotBusy.IsActive = false;
                SidebarHotBusy.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void RenderSidebarHotItems(IReadOnlyList<ZhihuHotItem> items)
    {
        SidebarHotList.Children.Clear();
        var top = items.Take(10).ToArray();
        SidebarHotEmpty.Visibility = top.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        for (var i = 0; i < top.Length; i++)
        {
            var hot = top[i];
            var rank = hot.Rank > 0 ? hot.Rank : i + 1;
            var rankColor = rank switch
            {
                1 => Windows.UI.Color.FromArgb(255, 255, 90, 31),
                2 => Windows.UI.Color.FromArgb(255, 255, 138, 0),
                3 => Windows.UI.Color.FromArgb(255, 245, 180, 0),
                _ => (Windows.UI.Color?)null
            };

            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var badge = new Border
            {
                Width = 20,
                Height = 20,
                CornerRadius = new CornerRadius(4),
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 2, 0, 0),
                Background = rankColor is { } bg
                    ? new SolidColorBrush(Windows.UI.Color.FromArgb(30, bg.R, bg.G, bg.B))
                    : ResourceBrush("SubtleFillColorSecondaryBrush"),
                Child = new TextBlock
                {
                    Text = rank.ToString(),
                    FontSize = 11,
                    FontWeight = FontWeights.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = rankColor is { } fg
                        ? new SolidColorBrush(fg)
                        : ResourceBrush("TextFillColorTertiaryBrush")
                }
            };
            AutomationProperties.SetAccessibilityView(badge, AccessibilityView.Raw);
            row.Children.Add(badge);

            var textCol = new StackPanel { Spacing = 2 };
            textCol.Children.Add(new TextBlock
            {
                Text = hot.Title,
                FontSize = 13,
                LineHeight = 19,
                MaxLines = 2,
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            if (!string.IsNullOrWhiteSpace(hot.DetailText))
            {
                textCol.Children.Add(new TextBlock
                {
                    Text = hot.DetailText,
                    FontSize = 11,
                    Foreground = ResourceBrush("TextFillColorTertiaryBrush"),
                    MaxLines = 1,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
            }
            Grid.SetColumn(textCol, 1);
            row.Children.Add(textCol);

            var itemBtn = new Button
            {
                Style = ResourceStyle("FluentSubtleButtonStyle"),
                Padding = new Thickness(6, 6, 6, 6),
                CornerRadius = new CornerRadius(4),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = row
            };
            AutomationProperties.SetName(itemBtn, $"热榜第 {rank} 名：{hot.Title}");
            var captured = hot;
            itemBtn.Click += (_, _) =>
            {
                var qId = string.IsNullOrWhiteSpace(captured.QuestionId) ? captured.Id : captured.QuestionId;
                App.Current.MainWindow?.NavigateToQuestion(new QuestionNavigationRequest(qId, captured.Title));
            };
            SidebarHotList.Children.Add(itemBtn);
        }
    }

    private void UpdateSidebarBookmarks()
    {
        var saved = _bookmarks.Items;
        SidebarBookmarksList.Children.Clear();
        if (saved.Count == 0)
        {
            SidebarBookmarksCard.Visibility = Visibility.Collapsed;
            return;
        }
        SidebarBookmarksTitle.Text = $"本地收藏 ({saved.Count})";
        foreach (var item in saved.Take(4))
        {
            var captured = item;
            var btn = new Button
            {
                Style = ResourceStyle("FluentSubtleButtonStyle"),
                Padding = new Thickness(6, 6, 6, 6),
                CornerRadius = new CornerRadius(4),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Content = new TextBlock
                {
                    Text = captured.Title,
                    FontSize = 13,
                    LineHeight = 19,
                    MaxLines = 2,
                    TextWrapping = TextWrapping.Wrap,
                    TextTrimming = TextTrimming.CharacterEllipsis
                }
            };
            AutomationProperties.SetName(btn, $"打开收藏：{captured.Title}");
            btn.Click += (_, _) => NavigateToItem(captured);
            SidebarBookmarksList.Children.Add(btn);
        }
        SidebarBookmarksCard.Visibility = Visibility.Visible;
    }

    private void ClearHistory_Click(object sender, RoutedEventArgs args)
    {
        _history.Clear();
        _feedIds.Clear();
        _votes.Clear();
        _cardActions.Clear();
        _cardTextBlocks.Clear();
        FeedCards.Children.Clear();
        ClearHistoryButton.Visibility = Visibility.Collapsed;
        EmptyFeed.Text = "还没有浏览历史，打开任意回答或文章后会自动记录";
        EmptyFeed.Visibility = Visibility.Visible;
        AccessibilityAnnouncer.Announce(EmptyFeed, "已清空浏览历史", "ZhihuFluent.HistoryCleared");
    }

    private void SidebarViewAllHot_Click(object sender, RoutedEventArgs args) =>
        App.Current.MainWindow?.SelectNavTag("hot");

    private void SidebarViewCollections_Click(object sender, RoutedEventArgs args) =>
        App.Current.MainWindow?.SelectNavTag("collections");

    private void BackToTop_Click(object sender, RoutedEventArgs args) =>
        FeedScroll.ChangeView(null, 0, null, disableAnimation: false);

    private void FeedRoot_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        UpdateSidebarVisibility();
        if (CommentsOverlay.Visibility == Visibility.Visible) UpdateCommentsSheetLayout();
    }

    private void FeedRoot_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Escape && CommentsOverlay.Visibility == Visibility.Visible)
        {
            CloseComments();
            args.Handled = true;
        }
    }

    private void CommentsScrim_Tapped(object sender, TappedRoutedEventArgs args)
    {
        CloseComments();
        args.Handled = true;
    }

    private void RightSidebarStack_PointerWheelChanged(object sender, PointerRoutedEventArgs args)
    {
        if (sender is not StackPanel panel || RightSidebarHost is not { } sidebar || FeedScroll is not { } mainScroll)
            return;

        var wheel = args.GetCurrentPoint(panel).Properties;
        var delta = wheel.MouseWheelDelta;
        if (delta == 0 || wheel.IsHorizontalMouseWheel || args.KeyModifiers.HasFlag(VirtualKeyModifiers.Shift))
            return;

        var sidebarHeight = sidebar.ScrollableHeight;
        var sidebarOffset = sidebar.VerticalOffset;
        var mainHeight = mainScroll.ScrollableHeight;
        if (!double.IsFinite(sidebarHeight) || !double.IsFinite(sidebarOffset) ||
            !double.IsFinite(mainHeight) || mainHeight <= 0)
            return;

        var sidebarCanScroll = sidebarHeight > 0 &&
            (delta < 0 ? sidebarOffset < sidebarHeight - 0.5 : sidebarOffset > 0.5);
        if (sidebarCanScroll) return;

        // Accumulate from the animation target while wheel notches arrive in quick succession.
        var now = Environment.TickCount64;
        var baseOffset = _sidebarWheelScroll is { } previous && now - previous.Timestamp < 250
            ? previous.Target
            : mainScroll.VerticalOffset;
        if (!double.IsFinite(baseOffset)) return;

        args.Handled = true;
        var target = Math.Clamp(baseOffset - delta, 0, mainHeight);
        _sidebarWheelScroll = (now, target);
        mainScroll.ChangeView(null, target, null);
    }

    private async void FeedScroll_ViewChanged(object sender, ScrollViewerViewChangedEventArgs args)
    {
        var showTop = FeedScroll.VerticalOffset > 320 ? Visibility.Visible : Visibility.Collapsed;
        if (BackToTopButton.Visibility != showTop)
            BackToTopButton.Visibility = showTop;
        if (FeedScroll.ScrollableHeight > 0 &&
            FeedScroll.VerticalOffset >= FeedScroll.ScrollableHeight - 400 &&
            !_feedLoading && !_feedIsEnd && !_feedFailed)
        {
            await LoadFeedAsync(reset: false);
        }
    }

    private async void CollectionPicker_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_collectionsLoading || CollectionPicker.SelectedItem is not ComboBoxItem { Tag: string id } || id == _collectionId) return;
        _collectionId = id;
        await LoadFeedAsync(reset: true);
    }

    private async void RefreshFeed_Click(object sender, RoutedEventArgs args) => await LoadFeedAsync(reset: true);
    private async void RetryFeed_Click(object sender, RoutedEventArgs args) => await LoadFeedAsync(reset: _feedIds.Count == 0);
    private void FeedSignIn_Click(object sender, RoutedEventArgs args) =>
        App.Current.SwitchToStartup(clearWebCookies: true, notice: "会话需要重新验证，请重新登录。");
    private void FeedNotice_Closed(InfoBar sender, InfoBarClosedEventArgs args) =>
        FeedNoticeHost.Visibility = Visibility.Collapsed;

    private static bool RequiresSignIn(ZhihuApiException error) =>
        error.Kind is ZhihuErrorKind.Unauthorized or ZhihuErrorKind.RiskControlChallenge ||
        error.ZhihuErrorCode == 40352;

    private void ShowError(string title, Exception error)
    {
        ShowError(title, error.Message);
        if (error is ZhihuApiException apiError && RequiresSignIn(apiError))
        {
            FeedNotice.Title = "会话需要重新验证";
            FeedSignInButton.Visibility = Visibility.Visible;
        }
    }

    private void ShowError(string title, string message)
    {
        FeedSignInButton.Visibility = Visibility.Collapsed;
        FeedRecoveryActions.Visibility = Visibility.Visible;
        FeedNotice.Severity = InfoBarSeverity.Warning;
        FeedNotice.Title = title;
        FeedNotice.Message = message;
        FeedNotice.IsOpen = true;
        FeedNoticeHost.Visibility = Visibility.Visible;
        AccessibilityAnnouncer.Announce(FeedNotice, $"{title}：{message}", "ZhihuFluent.FeedError");
    }

    private void HideNotice()
    {
        FeedNotice.IsOpen = false;
        FeedSignInButton.Visibility = Visibility.Collapsed;
        FeedRecoveryActions.Visibility = Visibility.Collapsed;
        FeedNoticeHost.Visibility = Visibility.Collapsed;
    }

    private static Style ResourceStyle(string key) => (Style)Application.Current.Resources[key];
    private static Brush ResourceBrush(string key) => (Brush)Application.Current.Resources[key];
    private static string FormatCount(int count) => count >= 10000 ? $"{count / 10000d:0.#} 万" : Math.Max(0, count).ToString("N0");
    private static string ContentId(ZhihuFeedItem item) => string.IsNullOrWhiteSpace(item.TargetId) ? item.Id : item.TargetId;
    private static string Key(ZhihuFeedItem item) => $"{item.Kind}:{ContentId(item)}";

    private static ZhihuFeedItem CreateHotItem(ZhihuHotItem hot) => new(
        hot.Id,
        ZhihuContentKind.Question,
        hot.Title,
        hot.Excerpt,
        "",
        hot.QuestionId,
        hot.Id,
        new ZhihuUser("", "", "知乎热榜", "", ""),
        0,
        0,
        0,
        DateTimeOffset.UnixEpoch,
        DateTimeOffset.UnixEpoch,
        ThumbnailUrl: hot.ThumbnailUrl,
        ActionText: $"{hot.Rank} · {hot.DetailText}");
}
