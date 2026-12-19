using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using ZhihuFluent.App.Controls;
using ZhihuFluent.App.Rendering;
using ZhihuFluent.App.Services;
using ZhihuKernel.Abstractions;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;
using FluentSymbol = FluentIcons.Common.Symbol;
using FluentSymbolIcon = FluentIcons.WinUI.SymbolIcon;

namespace ZhihuFluent.App.Pages;

public sealed record FeedNavigationRequest(string Kind, string? Query = null,
    ZhihuContentKind? TargetKind = null, string? TargetId = null);

public sealed record ReadingArticle(string Id, ZhihuContentKind Kind, string QuestionId, string Title,
    ZhihuUser Author, ZhihuDocument Document, int VoteupCount, int CommentCount,
    DateTimeOffset UpdatedTime, ZhihuVoteType UserVote = ZhihuVoteType.Neutral);

public sealed partial class FeedPage : Page
{
    private readonly IZhihuClient _client;
    private readonly AppSettingsService _settings;
    private readonly LocalBookmarkService _bookmarks;
    private readonly NativeZhihuDocumentRenderer _renderer;
    private readonly Dictionary<string, StackPanel> _inlineHosts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _feedIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ZhihuVoteType> _votes = new(StringComparer.Ordinal);
    private FeedNavigationRequest _request = new("recommend");
    private CancellationTokenSource? _lifetime;
    private CancellationTokenSource? _feedCancellation;
    private CancellationTokenSource? _readerCancellation;
    private ZhihuFeedItem? _activeItem;
    private CommentsPaneControl? _inlineComments;
    private string? _nextUrl;
    private string? _collectionId;
    private string? _verificationUrl;
    private int _offset;
    private bool _feedLoading;
    private bool _collectionsLoading;
    private bool _focusMode;
    private bool _loaded;

    public ReadingArticle? ActiveArticle { get; private set; }
    public bool HasActiveArticle => _activeItem is not null;
    public bool IsSearchMode => _request.Kind == "search";

    public FeedPage()
    {
        InitializeComponent();
        _client = App.Services.GetRequiredService<IZhihuClient>();
        _settings = App.Services.GetRequiredService<AppSettingsService>();
        _bookmarks = App.Services.GetRequiredService<LocalBookmarkService>();
        _renderer = App.Services.GetRequiredService<NativeZhihuDocumentRenderer>();
        CommentsPane.CloseRequested += (_, _) => { ReaderSplit.IsPaneOpen = false; CommentsPane.Cancel(); };
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    protected override void OnNavigatedTo(NavigationEventArgs args)
    {
        if (args.Parameter is FeedNavigationRequest request) _request = request;
        base.OnNavigatedTo(args);
    }

    public async Task LoadRequestAsync(FeedNavigationRequest request)
    {
        _request = request;
        _collectionId = null;
        App.Current.MainWindow?.SetReaderBack(HasActiveArticle);
        if (_loaded) await LoadFeedAsync(reset: true);
    }

    private async void OnLoaded(object sender, RoutedEventArgs args)
    {
        _loaded = true;
        _lifetime = new CancellationTokenSource();
        _settings.Changed += OnSettingsChanged;
        ApplyLayout();
        await LoadFeedAsync(reset: true);
        if (_loaded && _request.TargetKind is { } kind && _request.TargetId is { Length: > 0 } id)
        {
            var item = PublicItem(id, kind, "正在打开…", "", kind == ZhihuContentKind.Question ? id : "");
            AddCard(item);
            await SelectItemAsync(item);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        _loaded = false;
        _settings.Changed -= OnSettingsChanged;
        _lifetime?.Cancel();
        _feedCancellation?.Cancel();
        _readerCancellation?.Cancel();
        _feedCancellation?.Dispose();
        _readerCancellation?.Dispose();
        _lifetime?.Dispose();
        _feedCancellation = null;
        _readerCancellation = null;
        _lifetime = null;
        CommentsPane.Cancel();
        _inlineComments?.Cancel();
        App.Current.MainWindow?.SetReaderBack(false);
    }

    public void OnAuthChanged()
    {
        if (!_loaded) return;
        CloseReader();
        _ = LoadFeedAsync(reset: true);
    }

    private void OnSettingsChanged(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(() =>
    {
        if (!_loaded) return;
        ApplyLayout();
        RenderActiveArticle();
    });

    private string EffectiveKind => !_client.Auth.IsAuthenticated &&
        _request.Kind is "recommend" or "following" or "collections" ? "hot" : _request.Kind;

    private async Task LoadFeedAsync(bool reset)
    {
        if (!_loaded || _lifetime is null || (!reset && _feedLoading)) return;
        if (reset)
        {
            _feedCancellation?.Cancel();
            _feedCancellation?.Dispose();
            _feedCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            CloseReader();
            _feedIds.Clear();
            _inlineHosts.Clear();
            _votes.Clear();
            FeedCards.Children.Clear();
            _nextUrl = null;
            _offset = 0;
            FeedNotice.IsOpen = false;
            FeedVerifyButton.Visibility = Visibility.Collapsed;
            FeedRecoveryActions.Visibility = Visibility.Collapsed;
            EmptyFeed.Visibility = Visibility.Collapsed;
            CollectionPicker.Visibility = Visibility.Collapsed;
        }
        if (_feedCancellation is null) return;
        var token = _feedCancellation.Token;
        _feedLoading = true;
        FeedBusy.IsActive = true;
        MoreFeedButton.IsEnabled = false;
        LoginPrompt.IsOpen = !_client.Auth.IsAuthenticated && _request.Kind is "recommend" or "following" or "collections";
        FeedTitle.Text = EffectiveKind switch
        {
            "hot" => LoginPrompt.IsOpen ? "先逛逛热榜" : "热榜",
            "following" => "关注",
            "collections" => "收藏夹",
            "search" => $"搜索 · {_request.Query}",
            _ => "推荐"
        };
        try
        {
            IReadOnlyList<ZhihuFeedItem> items;
            bool isEnd;
            switch (EffectiveKind)
            {
                case "hot":
                    var hot = await _client.Hot.GetHotListAsync(cancellationToken: token);
                    items = hot.Select(x => PublicItem(x.Id, ZhihuContentKind.Question, x.Title, x.Excerpt,
                        x.QuestionId, $"{x.Rank} · {x.DetailText}")).ToArray();
                    isEnd = true;
                    break;
                case "following":
                    var following = await _client.Feed.GetFollowingFeedAsync(_nextUrl, cancellationToken: token);
                    items = following.Items;
                    _nextUrl = following.NextUrl;
                    isEnd = following.IsEnd || _nextUrl is null;
                    break;
                case "search":
                    var search = await _client.Search.SearchAsync(_request.Query ?? "", _offset, cancellationToken: token);
                    items = search.Items;
                    isEnd = search.IsEnd;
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
                    else { items = []; isEnd = true; }
                    break;
                default:
                    var recommend = await _client.Feed.GetRecommendFeedAsync(_nextUrl, cancellationToken: token);
                    items = recommend.Items;
                    _nextUrl = recommend.NextUrl;
                    isEnd = recommend.IsEnd || _nextUrl is null;
                    break;
            }
            token.ThrowIfCancellationRequested();
            foreach (var item in items) AddCard(item);
            _offset += items.Count;
            MoreFeedButton.Visibility = isEnd ? Visibility.Collapsed : Visibility.Visible;
            EmptyFeed.Visibility = _feedIds.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ZhihuApiException ex) when (ex.Kind == ZhihuErrorKind.RiskControlChallenge || ex.ZhihuErrorCode == 40352)
        {
            if (!token.IsCancellationRequested)
            {
                ShowRiskChallenge(ex.RedirectUrl);
                MoreFeedButton.Visibility = Visibility.Collapsed;
            }
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                ShowError("内容加载失败", ex.Message);
                MoreFeedButton.Visibility = Visibility.Collapsed;
            }
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                _feedLoading = false;
                FeedBusy.IsActive = false;
                MoreFeedButton.IsEnabled = true;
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
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ShowError("云端收藏夹暂不可用", ex.Message);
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

    private void AddCard(ZhihuFeedItem item)
    {
        var key = Key(item);
        if (!_feedIds.Add(key)) return;
        var body = new StackPanel { Spacing = 12 };
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(new Border
        {
            Style = (Style)Application.Current.Resources["FeedTagStyle"],
            Child = new TextBlock
            {
                Text = item.Kind == ZhihuContentKind.Article ? "文章" : "问题",
                Style = (Style)Application.Current.Resources["FeedMetadataTextStyle"]
            }
        });
        content.Children.Add(new TextBlock
        {
            Text = item.Title, Style = (Style)Application.Current.Resources["FeedTitleTextStyle"]
        });
        content.Children.Add(new TextBlock
        {
            Text = item.Excerpt, Style = (Style)Application.Current.Resources["FeedExcerptTextStyle"]
        });
        content.Children.Add(new TextBlock
        {
            Text = item.Author.Name, Style = (Style)Application.Current.Resources["FeedMetadataTextStyle"]
        });
        if (!string.IsNullOrWhiteSpace(item.ActionText))
            content.Children.Add(new TextBlock
            {
                Text = item.ActionText, Style = (Style)Application.Current.Resources["FeedMetadataTextStyle"]
            });
        var open = new Button
        {
            Content = content, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0)
        };
        open.Click += async (_, _) => await SelectItemAsync(item);
        body.Children.Add(open);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var up = CreateActionButton(FluentSymbol.ThumbLike, $"赞同 {item.VoteupCount}", "赞同回答");
        var down = CreateActionButton(FluentSymbol.ThumbDislike, "", "反对回答");
        up.Click += async (_, _) => await VoteFeedAsync(item, ZhihuVoteType.Up, up);
        down.Click += async (_, _) => await VoteFeedAsync(item, ZhihuVoteType.Down, up);
        var comments = CreateActionButton(FluentSymbol.Comment, item.CommentCount.ToString(), "查看评论");
        comments.Click += async (_, _) =>
        {
            if (_activeItem is null || Key(_activeItem) != key) await SelectItemAsync(item);
            await ShowCommentsAsync();
        };
        var bookmark = CreateActionButton(FluentSymbol.Bookmark, _bookmarks.Contains(item) ? "已收藏" : "收藏", "本地阅读收藏");
        bookmark.Click += (_, _) =>
        {
            try { SetActionLabel(bookmark, _bookmarks.Toggle(item) ? "已收藏" : "收藏"); }
            catch (Exception ex) { ShowError("本地收藏未保存", ex.Message); }
        };
        actions.Children.Add(up);
        actions.Children.Add(down);
        actions.Children.Add(comments);
        actions.Children.Add(bookmark);
        body.Children.Add(actions);
        var inline = new StackPanel { Spacing = 18, Visibility = Visibility.Collapsed };
        inline.ChildrenTransitions = new TransitionCollection { new EntranceThemeTransition(), new RepositionThemeTransition() };
        _inlineHosts[key] = inline;
        body.Children.Add(inline);
        FeedCards.Children.Add(new Border { Style = (Style)Application.Current.Resources["FluentCardStyle"], Child = body });
    }

    private static Button CreateActionButton(FluentSymbol symbol, string label, string accessibleName)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        content.Children.Add(new FluentSymbolIcon { Symbol = symbol, FontSize = 16 });
        content.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        var button = new Button { Content = content, Style = (Style)Application.Current.Resources["FeedActionButtonStyle"] };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, accessibleName);
        ToolTipService.SetToolTip(button, accessibleName);
        return button;
    }

    private static void SetActionLabel(Button button, string label)
    {
        if (button.Content is StackPanel panel && panel.Children.LastOrDefault() is TextBlock text) text.Text = label;
    }

    private async Task SelectItemAsync(ZhihuFeedItem item, bool refresh = false)
    {
        if (!_loaded || _lifetime is null) return;
        if (!refresh && _activeItem is not null && Key(_activeItem) == Key(item))
        {
            CloseReader();
            return;
        }
        _readerCancellation?.Cancel();
        _readerCancellation?.Dispose();
        _readerCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var token = _readerCancellation.Token;
        ClearInlineHosts();
        CommentsPane.Cancel();
        ReaderSplit.IsPaneOpen = false;
        _activeItem = item;
        ActiveArticle = null;
        ReaderDocumentHost.Children.Clear();
        ReaderPlaceholder.Visibility = Visibility.Collapsed;
        ReaderBusy.IsActive = true;
        ReaderCommands.IsEnabled = false;
        App.Current.MainWindow?.SetReaderBack(true);
        ApplyLayout();
        if (_settings.Current.ReadLayoutMode == ReadLayoutMode.InlineExpand && _inlineHosts.TryGetValue(Key(item), out var inline))
        {
            inline.Visibility = Visibility.Visible;
            inline.Children.Add(new ProgressRing { IsActive = true, Width = 28, Height = 28 });
        }
        try
        {
            var id = string.IsNullOrWhiteSpace(item.TargetId) ? item.Id : item.TargetId;
            switch (item.Kind)
            {
                case ZhihuContentKind.Article:
                    var article = await _client.Content.GetArticleAsync(id, token);
                    token.ThrowIfCancellationRequested();
                    ActiveArticle = new ReadingArticle(article.Id, ZhihuContentKind.Article, "", article.Title,
                        article.Author, article.Document, article.VoteupCount, article.CommentCount, article.UpdatedTime);
                    break;
                case ZhihuContentKind.Question:
                    var answers = await _client.Content.GetQuestionAnswersAsync(
                        string.IsNullOrWhiteSpace(item.QuestionId) ? id : item.QuestionId, cancellationToken: token);
                    token.ThrowIfCancellationRequested();
                    if (answers.Items.FirstOrDefault() is not { } first)
                        throw new InvalidOperationException("这个问题暂时没有可阅读的回答。");
                    ActiveArticle = FromAnswer(first);
                    break;
                case ZhihuContentKind.Answer:
                    var answer = await _client.Content.GetAnswerAsync(id, token);
                    token.ThrowIfCancellationRequested();
                    ActiveArticle = FromAnswer(answer);
                    break;
                default:
                    throw new InvalidOperationException("当前内容请通过知乎外部链接阅读。");
            }
            _votes[ActiveArticle.Id] = ActiveArticle.UserVote;
            RenderActiveArticle();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                ShowError("全文加载失败", ex.Message);
                ReaderPlaceholder.Text = "全文暂不可用，可以点击刷新重试或收起返回信息流";
                ReaderPlaceholder.Visibility = Visibility.Visible;
                if (_inlineHosts.TryGetValue(Key(item), out var host))
                {
                    host.Children.Clear();
                    host.Children.Add(new TextBlock { Text = "全文暂不可用，请稍后重试。", TextWrapping = TextWrapping.Wrap });
                    var retry = new Button { Content = "重试" };
                    retry.Click += async (_, _) => await SelectItemAsync(item, refresh: true);
                    host.Children.Add(retry);
                }
            }
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                ReaderBusy.IsActive = false;
                ReaderCommands.IsEnabled = true;
                UpdateVoteButtons();
            }
        }
    }

    private static ReadingArticle FromAnswer(ZhihuAnswerDetail answer) => new(answer.Id, ZhihuContentKind.Answer,
        answer.QuestionId, answer.QuestionTitle, answer.Author, answer.Document, answer.VoteupCount,
        answer.CommentCount, answer.UpdatedTime, answer.UserVote);

    private void RenderActiveArticle()
    {
        if (ActiveArticle is not { } article || _activeItem is null) return;
        ClearInlineHosts();
        ReaderDocumentHost.Children.Clear();
        var content = new StackPanel { Spacing = 18 };
        content.Children.Add(new TextBlock { Text = article.Title, Style = (Style)Application.Current.Resources["TitleTextBlockStyle"], TextWrapping = TextWrapping.Wrap });
        content.Children.Add(new TextBlock
        {
            Text = $"{article.Author.Name} · {article.Author.Headline}", TextWrapping = TextWrapping.Wrap,
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"]
        });
        content.Children.Add(new TextBlock
        {
            Text = $"更新于 {article.UpdatedTime.ToLocalTime():yyyy-MM-dd} · {article.VoteupCount} 赞同",
            Style = (Style)Application.Current.Resources["FeedMetadataTextStyle"]
        });
        content.Children.Add(_renderer.Render(article.Document));
        if (_settings.Current.ReadLayoutMode == ReadLayoutMode.InlineExpand && !_focusMode &&
            _inlineHosts.TryGetValue(Key(_activeItem), out var inline))
        {
            inline.Children.Add(new Border { Style = (Style)Application.Current.Resources["InlineReadingSurfaceStyle"], Child = content });
            inline.Children.Add(BuildInlineCommands());
            inline.Visibility = Visibility.Visible;
        }
        else ReaderDocumentHost.Children.Add(content);
        ReaderPlaceholder.Visibility = Visibility.Collapsed;
        ReaderDocumentHost.MaxWidth = _settings.Current.ReadingWidth;
        ReaderScroll.ChangeView(null, 0, null, disableAnimation: true);
        UpdateVoteButtons();
    }

    private CommandBar BuildInlineCommands()
    {
        var bar = new CommandBar { DefaultLabelPosition = CommandBarDefaultLabelPosition.Right };
        var up = new AppBarButton { Icon = new FluentSymbolIcon { Symbol = FluentSymbol.ThumbLike }, Label = $"赞同 {ActiveArticle?.VoteupCount}" };
        up.IsEnabled = ActiveArticle?.Kind == ZhihuContentKind.Answer;
        up.Click += async (_, _) => await VoteActiveAsync(ZhihuVoteType.Up);
        var comments = new AppBarButton { Icon = new FluentSymbolIcon { Symbol = FluentSymbol.Comment }, Label = "评论" };
        comments.Click += async (_, _) => await ShowCommentsAsync();
        var save = new AppBarButton { Icon = new FluentSymbolIcon { Symbol = FluentSymbol.Bookmark }, Label = "收藏" };
        save.Click += (_, _) => BookmarkActive();
        var down = new AppBarButton { Icon = new FluentSymbolIcon { Symbol = FluentSymbol.ThumbDislike }, Label = "反对", IsEnabled = ActiveArticle?.Kind == ZhihuContentKind.Answer };
        down.Click += async (_, _) => await VoteActiveAsync(ZhihuVoteType.Down);
        var refresh = new AppBarButton { Icon = new SymbolIcon(Symbol.Refresh), Label = "刷新" };
        refresh.Click += async (_, _) => { if (_activeItem is { } item) await SelectItemAsync(item, refresh: true); };
        var focus = new AppBarButton { Icon = new SymbolIcon(Symbol.FullScreen), Label = "专注模式" };
        focus.Click += (_, _) => ToggleFocus();
        var close = new AppBarButton { Icon = new SymbolIcon(Symbol.Back), Label = "收起" };
        close.Click += (_, _) => CloseReader();
        bar.PrimaryCommands.Add(up);
        bar.PrimaryCommands.Add(comments);
        bar.PrimaryCommands.Add(save);
        bar.SecondaryCommands.Add(down);
        bar.SecondaryCommands.Add(refresh);
        bar.SecondaryCommands.Add(focus);
        bar.SecondaryCommands.Add(close);
        return bar;
    }

    public void CloseReader()
    {
        _readerCancellation?.Cancel();
        _activeItem = null;
        ActiveArticle = null;
        _focusMode = false;
        ReaderBusy.IsActive = false;
        ReaderCommands.IsEnabled = false;
        ReaderDocumentHost.Children.Clear();
        ClearInlineHosts();
        CommentsPane.Cancel();
        ReaderSplit.IsPaneOpen = false;
        ReaderPlaceholder.Text = "从左侧选择一篇回答，开始安静阅读";
        ReaderPlaceholder.Visibility = Visibility.Visible;
        App.Current.MainWindow?.SetReaderBack(false);
        ApplyLayout();
    }

    private void ClearInlineHosts()
    {
        _inlineComments?.Cancel();
        _inlineComments = null;
        foreach (var host in _inlineHosts.Values)
        {
            host.Children.Clear();
            host.Visibility = Visibility.Collapsed;
        }
    }

    private void FeedLayout_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (_loaded) ApplyLayout();
    }

    private void ApplyLayout()
    {
        var mode = _settings.Current.ReadLayoutMode;
        var split = mode == ReadLayoutMode.AlwaysSplit || (mode == ReadLayoutMode.ProgressiveSplit && HasActiveArticle) || _focusMode;
        var narrow = FeedLayout.ActualWidth > 0 && FeedLayout.ActualWidth < 780;
        var readerOnly = split && HasActiveArticle && (_focusMode || narrow);
        FeedColumnDefinition.Width = split
            ? new GridLength(readerOnly ? 0 : 390)
            : new GridLength(1, GridUnitType.Star);
        GutterDefinition.Width = new GridLength(split && !readerOnly ? 16 : 0);
        ReaderColumnDefinition.Width = split ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        FeedColumn.MaxWidth = split ? double.PositiveInfinity : 740;
        FeedColumn.Width = split ? double.NaN : Math.Min(740, Math.Max(0, FeedLayout.ActualWidth));
        FeedColumn.HorizontalAlignment = split ? HorizontalAlignment.Stretch : HorizontalAlignment.Center;
        FeedColumn.Visibility = readerOnly ? Visibility.Collapsed : Visibility.Visible;
        ReadingSurface.Visibility = split ? Visibility.Visible : Visibility.Collapsed;
        ReaderCommands.Visibility = HasActiveArticle ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task ShowCommentsAsync()
    {
        if (ActiveArticle is not { } article || _activeItem is null) return;
        if (_settings.Current.ReadLayoutMode == ReadLayoutMode.InlineExpand && !_focusMode &&
            _inlineHosts.TryGetValue(Key(_activeItem), out var inline))
        {
            if (_inlineComments is not null)
            {
                _inlineComments.Cancel();
                inline.Children.Remove(_inlineComments);
                _inlineComments = null;
                return;
            }
            var comments = new CommentsPaneControl { Height = 480 };
            _inlineComments = comments;
            comments.CloseRequested += (_, _) =>
            {
                comments.Cancel();
                inline.Children.Remove(comments);
                if (_inlineComments == comments) _inlineComments = null;
            };
            inline.Children.Add(comments);
            await comments.LoadAsync(article.Kind, article.Id);
        }
        else
        {
            ReaderSplit.IsPaneOpen = !ReaderSplit.IsPaneOpen;
            if (ReaderSplit.IsPaneOpen) await CommentsPane.LoadAsync(article.Kind, article.Id);
            else CommentsPane.Cancel();
        }
    }

    private async Task<bool> EnsureSignedInAsync()
    {
        if (_client.Auth.IsAuthenticated) return true;
        try { return App.Current.MainWindow is { } window && await window.ShowLoginAsync(); }
        catch (Exception ex) { ShowError("登录失败", ex.Message); return false; }
    }

    private async Task VoteFeedAsync(ZhihuFeedItem item, ZhihuVoteType requested, Button upButton)
    {
        if (item.Kind != ZhihuContentKind.Answer)
        {
            ShowError("赞同回答", "请打开问题中的回答后赞同；文章投票暂未由接口提供。");
            return;
        }
        if (!await EnsureSignedInAsync() || !_loaded) return;
        var id = string.IsNullOrWhiteSpace(item.TargetId) ? item.Id : item.TargetId;
        var previous = _votes.GetValueOrDefault(id, item.UserVote);
        var vote = previous == requested ? ZhihuVoteType.Neutral : requested;
        upButton.IsEnabled = false;
        try
        {
            if (!await _client.Content.VoteAnswerAsync(id, vote, _lifetime?.Token ?? default))
                throw new InvalidOperationException("知乎未接受本次投票，请稍后重试。");
            _votes[id] = vote;
            SetActionLabel(upButton, $"赞同 {Math.Max(0, item.VoteupCount + (vote == ZhihuVoteType.Up ? 1 : 0) - (item.UserVote == ZhihuVoteType.Up ? 1 : 0))}");
            if (ActiveArticle is { } article && article.Id == id)
            {
                ActiveArticle = article with
                {
                    UserVote = vote,
                    VoteupCount = Math.Max(0, article.VoteupCount + (vote == ZhihuVoteType.Up ? 1 : 0) - (article.UserVote == ZhihuVoteType.Up ? 1 : 0))
                };
                UpdateVoteButtons();
            }
        }
        catch (OperationCanceledException) when (!_loaded) { }
        catch (Exception ex) { if (_loaded) ShowError("投票失败", ex.Message); }
        finally { upButton.IsEnabled = true; }
    }

    private async Task VoteActiveAsync(ZhihuVoteType requested)
    {
        if (ActiveArticle is not { Kind: ZhihuContentKind.Answer } article) return;
        if (!await EnsureSignedInAsync() || ActiveArticle?.Id != article.Id) return;
        var token = _readerCancellation?.Token ?? default;
        var vote = article.UserVote == requested ? ZhihuVoteType.Neutral : requested;
        UpvoteButton.IsEnabled = false;
        DownvoteButton.IsEnabled = false;
        try
        {
            if (!await _client.Content.VoteAnswerAsync(article.Id, vote, token))
                throw new InvalidOperationException("知乎未接受本次投票，请稍后重试。");
            if (ActiveArticle?.Id != article.Id) return;
            ActiveArticle = article with
            {
                UserVote = vote,
                VoteupCount = Math.Max(0, article.VoteupCount + (vote == ZhihuVoteType.Up ? 1 : 0) - (article.UserVote == ZhihuVoteType.Up ? 1 : 0))
            };
            _votes[article.Id] = vote;
            UpdateVoteButtons();
            if (_settings.Current.ReadLayoutMode == ReadLayoutMode.InlineExpand && !_focusMode)
                RenderActiveArticle();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (_loaded) ShowError("投票失败", ex.Message); }
        finally { UpdateVoteButtons(); }
    }

    private void UpdateVoteButtons()
    {
        var answer = ActiveArticle?.Kind == ZhihuContentKind.Answer;
        UpvoteButton.IsEnabled = answer;
        DownvoteButton.IsEnabled = answer;
        UpvoteButton.Label = ActiveArticle is { } article
            ? $"{(article.UserVote == ZhihuVoteType.Up ? "已赞同" : "赞同")} {article.VoteupCount}" : "赞同";
        DownvoteButton.Label = ActiveArticle?.UserVote == ZhihuVoteType.Down ? "已反对" : "反对";
    }

    private void BookmarkActive()
    {
        if (ActiveArticle is not { } article) return;
        var item = new ZhihuFeedItem(article.Id, article.Kind, article.Title,
            article.Author.Headline, "", article.QuestionId, article.Id, article.Author,
            article.VoteupCount, article.CommentCount, 0, article.UpdatedTime, article.UpdatedTime);
        try
        {
            var added = _bookmarks.Toggle(item);
            FeedVerifyButton.Visibility = Visibility.Collapsed;
            FeedRecoveryActions.Visibility = Visibility.Collapsed;
            FeedNotice.Severity = InfoBarSeverity.Informational;
            FeedNotice.Title = added ? "已加入本地阅读收藏" : "已移除本地阅读收藏";
            FeedNotice.Message = "本地阅读收藏可在收藏夹中查看；不会修改知乎云端收藏夹。";
            FeedNotice.IsOpen = true;
        }
        catch (Exception ex) { ShowError("收藏未保存", ex.Message); }
    }

    private void ToggleFocus()
    {
        if (ActiveArticle is null) return;
        _focusMode = !_focusMode;
        ApplyLayout();
        RenderActiveArticle();
    }

    private async void RefreshFeed_Click(object sender, RoutedEventArgs args) => await LoadFeedAsync(reset: true);
    private async void MoreFeed_Click(object sender, RoutedEventArgs args) => await LoadFeedAsync(reset: false);
    private async void CollectionPicker_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_collectionsLoading || CollectionPicker.SelectedItem is not ComboBoxItem { Tag: string id } || id == _collectionId) return;
        _collectionId = id;
        await LoadFeedAsync(reset: true);
    }
    private async void Login_Click(object sender, RoutedEventArgs args) => await EnsureSignedInAsync();
    private async void Upvote_Click(object sender, RoutedEventArgs args) => await VoteActiveAsync(ZhihuVoteType.Up);
    private async void Downvote_Click(object sender, RoutedEventArgs args) => await VoteActiveAsync(ZhihuVoteType.Down);
    private async void Comments_Click(object sender, RoutedEventArgs args) => await ShowCommentsAsync();
    private void Bookmark_Click(object sender, RoutedEventArgs args) => BookmarkActive();
    private async void RefreshArticle_Click(object sender, RoutedEventArgs args)
    {
        if (_activeItem is { } item) await SelectItemAsync(item, refresh: true);
    }
    private void Focus_Click(object sender, RoutedEventArgs args) => ToggleFocus();
    private void Collapse_Click(object sender, RoutedEventArgs args) => CloseReader();
    private async void FeedVerify_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            if (await Windows.System.Launcher.LaunchUriAsync(new Uri(_verificationUrl ?? "https://www.zhihu.com/signin"))) return;
        }
        catch (Exception) { }
        FeedNotice.Message = "无法打开系统浏览器。请在浏览器访问知乎登录页完成安全验证，再返回重试。";
        FeedNotice.IsOpen = true;
    }

    private void ShowRiskChallenge(string? redirectUrl)
    {
        _verificationUrl = redirectUrl;
        FeedNotice.Severity = InfoBarSeverity.Warning;
        FeedNotice.Title = "需要完成知乎安全验证 (40352)";
        FeedNotice.Message = "当前网络触发了知乎的人机验证。请在系统浏览器完成安全验证，然后重试加载。";
        FeedVerifyButton.Visibility = Visibility.Visible;
        FeedRecoveryActions.Visibility = Visibility.Visible;
        FeedNotice.IsOpen = true;
    }

    private void ShowError(string title, string message)
    {
        FeedVerifyButton.Visibility = Visibility.Collapsed;
        FeedRecoveryActions.Visibility = Visibility.Collapsed;
        FeedNotice.Severity = InfoBarSeverity.Warning;
        FeedNotice.Title = title;
        FeedNotice.Message = message;
        FeedNotice.IsOpen = true;
    }
    private static string Key(ZhihuFeedItem item) => $"{item.Kind}:{(string.IsNullOrWhiteSpace(item.TargetId) ? item.Id : item.TargetId)}";
    private static ZhihuFeedItem PublicItem(string id, ZhihuContentKind kind, string title, string excerpt, string questionId,
        string? action = null) => new(id, kind, title, excerpt, "", questionId, id,
            new ZhihuUser("", "", "知乎热榜", "", ""), 0, 0, 0,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, ActionText: action);
}
