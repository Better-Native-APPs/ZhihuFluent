using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using ZhihuFluent.App.Rendering;
using ZhihuFluent.App.Services;
using ZhihuKernel.Abstractions;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;
using Windows.System;
using FontWeights = Microsoft.UI.Text.FontWeights;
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
    private readonly Dictionary<string, Border> _cardBorders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (ZhihuFeedItem Item, Button Up, Button Down, Button Bookmark)> _cardActions = new(StringComparer.Ordinal);
    private readonly List<ZhihuAnswerDetail> _questionAnswers = [];
    private readonly HashSet<string> _followedAuthors = new(StringComparer.Ordinal);
    private FeedNavigationRequest _request = new("recommend");
    private CancellationTokenSource? _lifetime;
    private CancellationTokenSource? _feedCancellation;
    private CancellationTokenSource? _readerCancellation;
    private ZhihuFeedItem? _activeItem;
    private string? _nextUrl;
    private string? _collectionId;
    private int _offset;
    private bool _feedLoading;
    private bool _feedIsEnd;
    private bool _feedFailed;
    private bool _collectionsLoading;
    private bool _focusMode;
    private bool _loaded;
    private int _currentAnswerIndex;
    private string _activeQuestionId = "";
    private ZhihuQuestionDetail? _activeQuestionDetail;
    private int _answersOffset;
    private bool _answersIsEnd;
    private int _answersTotalCount;
    private bool _answersLoading;
    private bool _answerSwitching;
    private Task? _questionLoadTask;
    private TextBlock? _questionTitleText;
    private StackPanel? _questionDescriptionHost;
    private TextBlock? _answerPositionText;
    private Button? _previousAnswerButton;
    private Button? _nextAnswerButton;
    private Button? _answerPickerButton;
    private Button? _inlineUpButton;
    private Button? _inlineDownButton;
    private Button? _inlineBookmarkButton;
    private Button? _inlinePreviousButton;
    private Button? _inlineNextButton;
    private TextBlock? _readerMetadataText;
    private bool _questionDescriptionExpanded;
    private ZhihuDocument? _renderedQuestionDescription;
    private bool _renderedDescriptionExpanded;
    private Storyboard? _commentsStoryboard;
    private Control? _commentsPreviousFocus;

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
        CommentsPane.CloseRequested += (_, _) => CloseComments();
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
        CloseComments();
        App.Current.MainWindow?.SetReaderBack(false);
    }

    private void OnSettingsChanged(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(() =>
    {
        if (!_loaded) return;
        ApplyLayout();
        RenderActiveArticle();
    });

    private async Task LoadFeedAsync(bool reset)
    {
        if (!_loaded || _lifetime is null || (!reset && (_feedLoading || _feedIsEnd))) return;
        if (reset)
        {
            _feedCancellation?.Cancel();
            _feedCancellation?.Dispose();
            _feedCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            CloseComments();
            CloseReader();
            _feedIds.Clear();
            _inlineHosts.Clear();
            _votes.Clear();
            _cardBorders.Clear();
            _cardActions.Clear();
            FeedCards.Children.Clear();
            _nextUrl = null;
            _offset = 0;
            _feedIsEnd = false;
            _feedFailed = false;
            FeedScroll.ChangeView(null, 0, null, disableAnimation: true);
            FeedNotice.IsOpen = false;
            FeedSignInButton.Visibility = Visibility.Collapsed;
            FeedRecoveryActions.Visibility = Visibility.Collapsed;
            EmptyFeed.Visibility = Visibility.Collapsed;
            CollectionPicker.Visibility = Visibility.Collapsed;
        }
        if (_feedCancellation is null) return;
        var token = _feedCancellation.Token;
        _feedLoading = true;
        _feedFailed = false;
        FeedRetryButton.Visibility = Visibility.Collapsed;
        FeedEndCaption.Visibility = Visibility.Collapsed;
        FeedBusy.IsActive = reset;
        FeedBusy.Visibility = reset ? Visibility.Visible : Visibility.Collapsed;
        MoreFeedBusy.IsActive = !reset;
        MoreFeedBusy.Visibility = reset ? Visibility.Collapsed : Visibility.Visible;
        FeedTitle.Text = _request.Kind switch
        {
            "hot" => "热榜",
            "following" => "关注",
            "collections" => "收藏夹",
            "search" => $"搜索 · {_request.Query}",
            _ => "推荐"
        };
        try
        {
            IReadOnlyList<ZhihuFeedItem> items;
            bool isEnd;
            switch (_request.Kind)
            {
                case "hot":
                    var hot = await _client.Hot.GetHotListAsync(cancellationToken: token);
                    items = hot.Select(x => PublicItem(x.Id, ZhihuContentKind.Question, x.Title, x.Excerpt,
                        x.QuestionId, $"{x.Rank} · {x.DetailText}") with { ThumbnailUrl = x.ThumbnailUrl }).ToArray();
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
                    token.ThrowIfCancellationRequested();
                    items = recommend.Items;
                    _nextUrl = recommend.NextUrl;
                    isEnd = recommend.IsEnd || _nextUrl is null;
                    break;
            }
            token.ThrowIfCancellationRequested();
            foreach (var item in items) AddCard(item);
            _offset += items.Count;
            _feedIsEnd = isEnd || items.Count == 0;
            FeedEndCaption.Visibility = _feedIsEnd && _feedIds.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyFeed.Visibility = _feedIds.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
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

    private void AddCard(ZhihuFeedItem item)
    {
        var key = Key(item);
        if (!_feedIds.Add(key)) return;
        var body = new StackPanel { Spacing = 12 };
        var content = new StackPanel { Spacing = 10 };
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
            var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            header.Children.Add(new Border
            {
                MinWidth = 28, Height = 28, CornerRadius = new CornerRadius(6),
                Background = ResourceBrush("SubtleFillColorSecondaryBrush"),
                Child = new TextBlock
                {
                    Text = rank.ToString(), FontSize = 16, FontWeight = FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    Foreground = rank switch
                    {
                        1 => new SolidColorBrush(Windows.UI.Color.FromArgb(255, 255, 107, 0)),
                        2 => new SolidColorBrush(Windows.UI.Color.FromArgb(255, 255, 149, 0)),
                        3 => new SolidColorBrush(Windows.UI.Color.FromArgb(255, 255, 184, 0)),
                        _ => ResourceBrush("TextFillColorTertiaryBrush")
                    }
                }
            });
            header.Children.Add(new TextBlock
            {
                Text = metrics, Style = ResourceStyle("FeedMetadataTextStyle"),
                VerticalAlignment = VerticalAlignment.Center
            });
            content.Children.Add(header);
        }
        else if (item.Kind == ZhihuContentKind.Article)
        {
            content.Children.Add(new Border
            {
                Background = ResourceBrush("SubtleFillColorSecondaryBrush"), CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 2, 6, 2), HorizontalAlignment = HorizontalAlignment.Left,
                Child = new TextBlock { Text = "专栏文章", Style = ResourceStyle("FeedMetadataTextStyle") }
            });
        }
        content.Children.Add(new TextBlock
        {
            Text = item.Title, Style = ResourceStyle("FeedTitleTextStyle"), FontSize = 18, FontWeight = FontWeights.SemiBold
        });
        if ((item.Kind is ZhihuContentKind.Answer or ZhihuContentKind.Article) && !string.IsNullOrWhiteSpace(item.Author.Name))
        {
            var authorRow = new Grid { ColumnSpacing = 8 };
            authorRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            authorRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            authorRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var avatar = new PersonPicture { Width = 22, Height = 22, DisplayName = item.Author.Name };
            _ = LoadAvatarAsync(avatar, item.Author.AvatarUrl, 64, _feedCancellation?.Token ?? default);
            authorRow.Children.Add(avatar);
            var name = new TextBlock
            {
                Text = item.Author.Name, FontSize = 13, FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 160
            };
            Grid.SetColumn(name, 1);
            authorRow.Children.Add(name);
            var headline = new TextBlock
            {
                Text = item.Author.Headline, FontSize = 12, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = ResourceBrush("TextFillColorSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(headline, 2);
            authorRow.Children.Add(headline);
            content.Children.Add(authorRow);
        }
        var excerpt = new TextBlock
        {
            Text = item.Excerpt, Style = ResourceStyle("FeedExcerptTextStyle"), MaxLines = 3
        };
        if (!string.IsNullOrWhiteSpace(item.ThumbnailUrl))
        {
            var preview = new Grid { ColumnSpacing = 16 };
            preview.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            preview.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            preview.Children.Add(excerpt);
            var thumbnail = new Border
            {
                Width = 168, Height = 105, CornerRadius = new CornerRadius(6),
                Background = ResourceBrush("SubtleFillColorSecondaryBrush")
            };
            Grid.SetColumn(thumbnail, 1);
            preview.Children.Add(thumbnail);
            content.Children.Add(preview);
            _ = LoadThumbnailAsync(thumbnail, item.ThumbnailUrl, _feedCancellation?.Token ?? default);
        }
        else content.Children.Add(excerpt);
        if (_request.Kind != "hot" && !string.IsNullOrWhiteSpace(item.ActionText))
            content.Children.Add(new TextBlock
            {
                Text = item.ActionText, Style = ResourceStyle("FeedMetadataTextStyle")
            });
        var card = new Border { Style = ResourceStyle("FluentCardStyle"), Child = body };
        _cardBorders[key] = card;
        var open = new Border
        {
            Child = content, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            IsTapEnabled = true, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(open, $"阅读 {item.Title}");
        open.PointerEntered += (_, _) => card.Background = ResourceBrush("ZhihuCardHoverBrush");
        open.PointerExited += (_, _) => card.Background = ResourceBrush("CardBackgroundFillColorDefaultBrush");
        open.Tapped += async (_, args) =>
        {
            args.Handled = true;
            await SelectItemAsync(item);
        };
        body.Children.Add(open);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var up = CreateVoteButton($"▲ 赞同 {FormatCount(item.VoteupCount)}", item.UserVote == ZhihuVoteType.Up);
        var down = CreateVoteButton("▼", item.UserVote == ZhihuVoteType.Down);
        down.Padding = new Thickness(8, 5, 8, 5);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(down, "反对回答");
        up.IsEnabled = down.IsEnabled = item.Kind == ZhihuContentKind.Answer;
        up.Click += async (_, _) => await VoteFeedAsync(item, ZhihuVoteType.Up, up);
        down.Click += async (_, _) => await VoteFeedAsync(item, ZhihuVoteType.Down, up);
        var comments = CreateActionButton(FluentSymbol.Comment, $"{FormatCount(item.CommentCount)} 条评论", "查看评论");
        comments.Click += async (_, _) =>
        {
            if (_activeItem is null || Key(_activeItem) != key) await SelectItemAsync(item);
            await ShowCommentsAsync();
        };
        var bookmark = CreateActionButton(FluentSymbol.Bookmark, _bookmarks.Contains(item) ? "已收藏" : "收藏", "本地阅读收藏");
        bookmark.Click += (_, _) =>
        {
            try
            {
                _bookmarks.Toggle(item);
                UpdateBookmarkButtons();
            }
            catch (Exception ex) { ShowError("本地收藏未保存", ex); }
        };
        _cardActions[key] = (item, up, down, bookmark);
        actions.Children.Add(up);
        actions.Children.Add(down);
        actions.Children.Add(comments);
        actions.Children.Add(bookmark);
        body.Children.Add(actions);
        var inline = new StackPanel { Spacing = 18, Visibility = Visibility.Collapsed };
        inline.ChildrenTransitions = new TransitionCollection { new EntranceThemeTransition(), new RepositionThemeTransition() };
        _inlineHosts[key] = inline;
        body.Children.Add(inline);
        FeedCards.Children.Add(card);
    }

    private static Button CreateVoteButton(string label, bool active = false) => new()
    {
        Content = label, Style = ResourceStyle(active ? "ZhihuVoteActiveButtonStyle" : "ZhihuVoteButtonStyle")
    };

    private static Button CreateActionButton(FluentSymbol symbol, string label, string accessibleName)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        content.Children.Add(new FluentSymbolIcon { Symbol = symbol, FontSize = 16 });
        content.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        var button = new Button { Content = content, Style = ResourceStyle("FeedActionButtonStyle") };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, accessibleName);
        return button;
    }

    private static void SetActionLabel(Button button, string label)
    {
        if (button.Content is StackPanel panel && panel.Children.LastOrDefault() is TextBlock text) text.Text = label;
        else button.Content = label;
    }

    private static Style ResourceStyle(string key) => (Style)Application.Current.Resources[key];
    private static Brush ResourceBrush(string key) => (Brush)Application.Current.Resources[key];
    private static string FormatCount(int count) => count >= 10000 ? $"{count / 10000d:0.#} 万" : Math.Max(0, count).ToString("N0");
    private static string ContentId(ZhihuFeedItem item) => string.IsNullOrWhiteSpace(item.TargetId) ? item.Id : item.TargetId;

    private static async Task LoadAvatarAsync(PersonPicture avatar, string? url, int decodeWidth, CancellationToken token)
    {
        try
        {
            var image = await ZhihuImageLoader.LoadAsync(url, decodeWidth, token);
            if (!token.IsCancellationRequested) avatar.ProfilePicture = image;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { /* Initials remain available when an avatar cannot be downloaded. */ }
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
        catch (Exception) { /* A missing preview must not prevent opening the feed item. */ }
    }

    private void UpdateCardSelection()
    {
        foreach (var (key, card) in _cardBorders)
        {
            var selected = _activeItem is not null && key == Key(_activeItem);
            card.BorderBrush = ResourceBrush(selected ? "AccentFillColorDefaultBrush" : "CardStrokeColorDefaultBrush");
            card.BorderThickness = new Thickness(selected ? 2 : 1);
        }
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
        CloseComments();
        ResetQuestionState();
        _activeItem = item;
        ActiveArticle = null;
        UpdateCardSelection();
        ReaderDocumentHost.Children.Clear();
        ReaderPlaceholder.Visibility = Visibility.Collapsed;
        ReaderBusy.IsActive = true;
        ReaderBusy.Visibility = Visibility.Visible;
        ReaderCommands.IsHitTestVisible = false;
        ReaderCommands.Opacity = 0.55;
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
                    _activeQuestionId = string.IsNullOrWhiteSpace(item.QuestionId) ? id : item.QuestionId;
                    await LoadQuestionContextAsync(token, initial: true);
                    token.ThrowIfCancellationRequested();
                    if (_questionAnswers.Count > 0) SetCurrentAnswer(0, render: false);
                    break;
                case ZhihuContentKind.Answer:
                    var answer = await _client.Content.GetAnswerAsync(id, token);
                    token.ThrowIfCancellationRequested();
                    _questionAnswers.Add(answer);
                    _currentAnswerIndex = 0;
                    _activeQuestionId = answer.QuestionId;
                    _answersTotalCount = Math.Max(1, answer.QuestionAnswerCount);
                    _answersIsEnd = string.IsNullOrWhiteSpace(answer.QuestionId);
                    ActiveArticle = FromAnswer(answer);
                    break;
                default:
                    throw new InvalidOperationException("当前内容请通过知乎外部链接阅读。");
            }
            if (ActiveArticle is { } active)
            {
                _votes[active.Id] = active.UserVote;
                RenderActiveArticle();
            }
            else RenderQuestionWithoutAnswers();
            if (item.Kind == ZhihuContentKind.Answer && !string.IsNullOrWhiteSpace(_activeQuestionId))
                _questionLoadTask = LoadQuestionContextAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                ShowError("全文加载失败", ex);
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
                ReaderBusy.Visibility = Visibility.Collapsed;
                ReaderCommands.IsHitTestVisible = true;
                ReaderCommands.Opacity = 1.0;
                UpdateVoteButtons();
            }
        }
    }

    private void ResetQuestionState()
    {
        _questionAnswers.Clear();
        _currentAnswerIndex = 0;
        _activeQuestionId = "";
        _activeQuestionDetail = null;
        _answersOffset = 0;
        _answersIsEnd = false;
        _answersTotalCount = 0;
        _answersLoading = false;
        _answerSwitching = false;
        _questionLoadTask = null;
        _questionDescriptionExpanded = false;
        _renderedQuestionDescription = null;
        _questionTitleText = null;
        _questionDescriptionHost = null;
        _answerPositionText = null;
        _previousAnswerButton = null;
        _nextAnswerButton = null;
        _answerPickerButton = null;
        _readerMetadataText = null;
    }

    private async Task<ZhihuQuestionDetail?> TryGetQuestionDetailAsync(string questionId, CancellationToken token)
    {
        try { return await _client.Content.GetQuestionAsync(questionId, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { return null; }
    }

    private async Task LoadQuestionContextAsync(CancellationToken token, bool initial = false)
    {
        var questionId = _activeQuestionId;
        _answersLoading = true;
        UpdateQuestionHeader();
        try
        {
            var detailTask = TryGetQuestionDetailAsync(questionId, token);
            var answersTask = _client.Content.GetQuestionAnswersAsync(questionId, offset: 0, limit: 10, cancellationToken: token);
            await Task.WhenAll(detailTask, answersTask);
            token.ThrowIfCancellationRequested();
            if (_activeQuestionId != questionId) return;
            _activeQuestionDetail = await detailTask;
            var page = await answersTask;
            MergeAnswers(page);
            _answersOffset = page.Items.Count;
            _answersTotalCount = Math.Max(_answersTotalCount, _activeQuestionDetail?.AnswerCount ?? 0);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (!initial)
        {
            if (!token.IsCancellationRequested) ShowError("回答列表加载失败", ex);
        }
        finally
        {
            if (!token.IsCancellationRequested && _activeQuestionId == questionId)
            {
                _answersLoading = false;
                UpdateQuestionHeader();
            }
        }
    }

    private void MergeAnswers(ZhihuPagedResult<ZhihuAnswerDetail> page)
    {
        var ids = _questionAnswers.Select(answer => answer.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var answer in page.Items)
        {
            if (ids.Add(answer.Id)) _questionAnswers.Add(answer);
            _answersTotalCount = Math.Max(_answersTotalCount, answer.QuestionAnswerCount);
        }
        _answersIsEnd = page.IsEnd || page.Items.Count == 0;
        _answersTotalCount = Math.Max(_answersTotalCount, page.TotalCount ?? 0);
        _answersTotalCount = Math.Max(_answersTotalCount, _questionAnswers.Count);
    }

    private async Task<bool> LoadMoreAnswersAsync(CancellationToken token)
    {
        if (_answersLoading || _answersIsEnd || string.IsNullOrWhiteSpace(_activeQuestionId)) return false;
        var questionId = _activeQuestionId;
        _answersLoading = true;
        UpdateQuestionHeader();
        try
        {
            var page = await _client.Content.GetQuestionAnswersAsync(questionId, _answersOffset, 10, token);
            token.ThrowIfCancellationRequested();
            if (_activeQuestionId != questionId) return false;
            MergeAnswers(page);
            _answersOffset += page.Items.Count;
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested) ShowError("更多回答加载失败", ex);
            return false;
        }
        finally
        {
            if (!token.IsCancellationRequested && _activeQuestionId == questionId)
            {
                _answersLoading = false;
                UpdateQuestionHeader();
            }
        }
    }

    private void SetCurrentAnswer(int index, bool render = true)
    {
        if (index < 0 || index >= _questionAnswers.Count) return;
        CloseComments();
        _currentAnswerIndex = index;
        var answer = _questionAnswers[index];
        ActiveArticle = FromAnswer(answer);
        _votes.TryAdd(answer.Id, answer.UserVote);
        if (render) RenderActiveArticle();
    }

    private async Task MoveAnswerAsync(int direction)
    {
        if (_answerSwitching || _readerCancellation is null || string.IsNullOrWhiteSpace(_activeQuestionId)) return;
        var token = _readerCancellation.Token;
        var nextIndex = _questionAnswers.Count == 0 ? 0 : _currentAnswerIndex + direction;
        if (nextIndex < 0) return;
        _answerSwitching = true;
        UpdateQuestionHeader();
        try
        {
            if (nextIndex >= _questionAnswers.Count && _questionLoadTask is { } pending) await pending;
            token.ThrowIfCancellationRequested();
            while (nextIndex >= _questionAnswers.Count && !_answersIsEnd)
            {
                if (!await LoadMoreAnswersAsync(token)) return;
                token.ThrowIfCancellationRequested();
            }
            if (nextIndex < _questionAnswers.Count) SetCurrentAnswer(nextIndex);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                _answerSwitching = false;
                UpdateQuestionHeader();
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
        content.Children.Add(BuildQuestionHeader(article.Title));
        content.Children.Add(BuildReaderAuthor(article));
        content.Children.Add(_renderer.Render(article.Document));
        HostReaderContent(content);
        ReaderPlaceholder.Visibility = Visibility.Collapsed;
        UpdateReaderWidth();
        ReaderScroll.ChangeView(null, 0, null, disableAnimation: true);
        UpdateVoteButtons();
        UpdateQuestionHeader();
    }

    private StackPanel BuildQuestionHeader(string fallbackTitle)
    {
        var header = new StackPanel { Spacing = 12 };
        _questionTitleText = new TextBlock
        {
            Text = _activeQuestionDetail?.Title ?? fallbackTitle, Style = ResourceStyle("TitleTextBlockStyle"),
            TextWrapping = TextWrapping.Wrap
        };
        if (string.IsNullOrWhiteSpace(_activeQuestionId))
        {
            header.Children.Add(_questionTitleText);
            return header;
        }
        var title = new Button
        {
            Content = _questionTitleText, Style = ResourceStyle("FluentSubtleButtonStyle"), Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(title, "查看问题的全部回答");
        title.Click += async (_, _) => await ShowAnswerPickerAsync(title);
        header.Children.Add(title);
        _questionDescriptionHost = new StackPanel { Spacing = 8 };
        _renderedQuestionDescription = null;
        header.Children.Add(_questionDescriptionHost);
        var switcher = new StackPanel { Spacing = 8 };
        _answerPositionText = new TextBlock { Style = ResourceStyle("FeedMetadataTextStyle") };
        switcher.Children.Add(_answerPositionText);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        _previousAnswerButton = new Button { Content = "上一个回答", Style = ResourceStyle("FeedActionButtonStyle") };
        _nextAnswerButton = new Button { Content = "下一个回答", Style = ResourceStyle("FeedActionButtonStyle") };
        _answerPickerButton = new Button { Content = "切换回答 ▾", Style = ResourceStyle("FeedActionButtonStyle") };
        var allAnswers = new Button { Content = "查看全部回答", Style = ResourceStyle("FeedActionButtonStyle") };
        _previousAnswerButton.Click += async (_, _) => await MoveAnswerAsync(-1);
        _nextAnswerButton.Click += async (_, _) => await MoveAnswerAsync(1);
        _answerPickerButton.Click += async (sender, _) => await ShowAnswerPickerAsync((Button)sender);
        allAnswers.Click += async (_, _) => await ShowAnswerPickerAsync(allAnswers);
        actions.Children.Add(_previousAnswerButton);
        actions.Children.Add(_nextAnswerButton);
        switcher.Children.Add(actions);
        var pickerActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        pickerActions.Children.Add(_answerPickerButton);
        pickerActions.Children.Add(allAnswers);
        switcher.Children.Add(pickerActions);
        header.Children.Add(new Border
        {
            Background = ResourceBrush("SubtleFillColorSecondaryBrush"), CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 10, 12, 10), Child = switcher
        });
        UpdateQuestionHeader();
        return header;
    }

    private UIElement BuildReaderAuthor(ReadingArticle article)
    {
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var avatar = new PersonPicture { Width = 36, Height = 36, DisplayName = article.Author.Name, VerticalAlignment = VerticalAlignment.Top };
        _ = LoadAvatarAsync(avatar, article.Author.AvatarUrl, 96, _readerCancellation?.Token ?? default);
        row.Children.Add(avatar);
        var info = new StackPanel { Spacing = 4 };
        info.Children.Add(new TextBlock { Text = article.Author.Name, FontSize = 14, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        info.Children.Add(new TextBlock { Text = article.Author.Headline, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = ResourceBrush("TextFillColorSecondaryBrush") });
        _readerMetadataText = new TextBlock
        {
            Text = $"更新于 {article.UpdatedTime.ToLocalTime():yyyy-MM-dd} · {FormatCount(article.VoteupCount)} 赞同",
            Style = ResourceStyle("FeedMetadataTextStyle")
        };
        info.Children.Add(_readerMetadataText);
        Grid.SetColumn(info, 1);
        row.Children.Add(info);
        var follow = new Button
        {
            Content = _followedAuthors.Contains(article.Author.UrlToken) ? "已关注" : "+ 关注",
            Style = ResourceStyle("FluentSubtleButtonStyle"), Foreground = ResourceBrush("AccentFillColorDefaultBrush"),
            VerticalAlignment = VerticalAlignment.Top, IsEnabled = !string.IsNullOrWhiteSpace(article.Author.UrlToken)
        };
        follow.Click += async (_, _) => await FollowAuthorAsync(article.Author, follow);
        Grid.SetColumn(follow, 2);
        row.Children.Add(follow);
        return row;
    }

    private async Task FollowAuthorAsync(ZhihuUser author, Button button)
    {
        if (_readerCancellation is null || string.IsNullOrWhiteSpace(author.UrlToken)) return;
        var token = _readerCancellation.Token;
        var follow = !_followedAuthors.Contains(author.UrlToken);
        button.IsEnabled = false;
        try
        {
            if (!await _client.Content.SetFollowMemberAsync(author.UrlToken, follow, token))
                throw new InvalidOperationException("知乎未接受关注操作，请稍后重试。");
            token.ThrowIfCancellationRequested();
            if (follow) _followedAuthors.Add(author.UrlToken);
            else _followedAuthors.Remove(author.UrlToken);
            button.Content = follow ? "已关注" : "+ 关注";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) ShowError("关注操作失败", ex); }
        finally { if (!token.IsCancellationRequested) button.IsEnabled = true; }
    }

    private void UpdateQuestionHeader()
    {
        if (_questionTitleText is not null && _activeQuestionDetail is { } question) _questionTitleText.Text = question.Title;
        UpdateQuestionDescription();
        var hasQuestion = !string.IsNullOrWhiteSpace(_activeQuestionId);
        var previous = hasQuestion && _currentAnswerIndex > 0 && !_answerSwitching;
        var next = hasQuestion && (_currentAnswerIndex + 1 < _questionAnswers.Count || !_answersIsEnd) && !_answerSwitching;
        if (_answerPositionText is not null)
            _answerPositionText.Text = _questionAnswers.Count == 0
                ? $"共 {_answersTotalCount:N0} 个回答"
                : $"共 {_answersTotalCount:N0} 个回答 · 当前第 {_currentAnswerIndex + 1} 个";
        if (_previousAnswerButton is not null) _previousAnswerButton.IsEnabled = previous;
        if (_nextAnswerButton is not null)
        {
            _nextAnswerButton.IsEnabled = next;
            _nextAnswerButton.Content = _answerSwitching ? "正在加载…" : "下一个回答";
        }
        if (_answerPickerButton is not null) _answerPickerButton.IsEnabled = !_answerSwitching && (_questionAnswers.Count > 0 || !_answersIsEnd);
        ReaderPreviousButton.Visibility = ReaderNextButton.Visibility = hasQuestion ? Visibility.Visible : Visibility.Collapsed;
        ReaderPreviousButton.IsEnabled = previous;
        ReaderNextButton.IsEnabled = next;
        if (_inlinePreviousButton is not null) _inlinePreviousButton.IsEnabled = previous;
        if (_inlineNextButton is not null) _inlineNextButton.IsEnabled = next;
    }

    private void UpdateQuestionDescription()
    {
        if (_questionDescriptionHost is null) return;
        if (_activeQuestionDetail?.DetailDocument.Blocks.Count is not > 0)
        {
            _questionDescriptionHost.Children.Clear();
            return;
        }
        var document = _activeQuestionDetail.DetailDocument;
        if (ReferenceEquals(_renderedQuestionDescription, document) && _renderedDescriptionExpanded == _questionDescriptionExpanded) return;
        _renderedQuestionDescription = document;
        _renderedDescriptionExpanded = _questionDescriptionExpanded;
        _questionDescriptionHost.Children.Clear();
        var body = new StackPanel { Spacing = 12 };
        var toggle = new Button
        {
            Content = _questionDescriptionExpanded ? "收起问题描述" : "查看问题描述",
            Style = ResourceStyle("FluentSubtleButtonStyle"), HorizontalAlignment = HorizontalAlignment.Left
        };
        toggle.Click += (_, _) =>
        {
            _questionDescriptionExpanded = !_questionDescriptionExpanded;
            UpdateQuestionDescription();
        };
        body.Children.Add(toggle);
        if (_questionDescriptionExpanded) body.Children.Add(_renderer.Render(document));
        _questionDescriptionHost.Children.Add(new Border
        {
            Style = ResourceStyle("FluentCardStyle"), Padding = new Thickness(12), Child = body
        });
    }

    private async Task ShowAnswerPickerAsync(Button anchor)
    {
        if (_readerCancellation is null || string.IsNullOrWhiteSpace(_activeQuestionId)) return;
        var token = _readerCancellation.Token;
        try
        {
            if (_questionLoadTask is { } pending) await pending;
            token.ThrowIfCancellationRequested();
            if (_questionAnswers.Count == 0 && !_answersIsEnd) await LoadMoreAnswersAsync(token);
            token.ThrowIfCancellationRequested();
            var menu = new MenuFlyout();
            for (var index = 0; index < _questionAnswers.Count; index++)
            {
                var selectedIndex = index;
                var answer = _questionAnswers[index];
                var entry = new MenuFlyoutItem
                {
                    Text = $"{(index == _currentAnswerIndex ? "✓ " : "")}{index + 1}. {answer.Author.Name} · {FormatCount(answer.VoteupCount)} 赞同"
                };
                entry.Click += (_, _) =>
                {
                    if (!token.IsCancellationRequested && !_answerSwitching) SetCurrentAnswer(selectedIndex);
                };
                menu.Items.Add(entry);
            }
            if (!_answersIsEnd)
            {
                if (menu.Items.Count > 0) menu.Items.Add(new MenuFlyoutSeparator());
                var more = new MenuFlyoutItem { Text = "加载更多回答…" };
                more.Click += async (_, _) =>
                {
                    if (await LoadMoreAnswersAsync(token) && !token.IsCancellationRequested)
                        await ShowAnswerPickerAsync(anchor);
                };
                menu.Items.Add(more);
            }
            if (menu.Items.Count > 0) menu.ShowAt(anchor);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void RenderQuestionWithoutAnswers()
    {
        ClearInlineHosts();
        ReaderDocumentHost.Children.Clear();
        var content = new StackPanel { Spacing = 18 };
        content.Children.Add(BuildQuestionHeader(_activeItem?.Title ?? "问题"));
        content.Children.Add(new TextBlock
        {
            Text = "这个问题暂时没有可阅读的回答。", TextWrapping = TextWrapping.Wrap,
            Foreground = ResourceBrush("TextFillColorSecondaryBrush")
        });
        HostReaderContent(content);
        ReaderPlaceholder.Visibility = Visibility.Collapsed;
        UpdateQuestionHeader();
    }

    private void HostReaderContent(StackPanel content)
    {
        if (_activeItem is null) return;
        if (_settings.Current.ReadLayoutMode == ReadLayoutMode.InlineExpand && !_focusMode &&
            _inlineHosts.TryGetValue(Key(_activeItem), out var inline))
        {
            inline.Children.Add(new Border { Style = ResourceStyle("InlineReadingSurfaceStyle"), Child = content });
            inline.Children.Add(BuildInlineCommands());
            inline.Visibility = Visibility.Visible;
        }
        else ReaderDocumentHost.Children.Add(content);
    }

    private Border BuildInlineCommands()
    {
        var body = new StackPanel { Spacing = 8 };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        _inlineUpButton = CreateVoteButton($"▲ 赞同 {FormatCount(ActiveArticle?.VoteupCount ?? 0)}", ActiveArticle?.UserVote == ZhihuVoteType.Up);
        _inlineDownButton = CreateVoteButton("▼", ActiveArticle?.UserVote == ZhihuVoteType.Down);
        _inlineDownButton.Padding = new Thickness(8, 5, 8, 5);
        _inlineUpButton.Click += async (_, _) => await VoteActiveAsync(ZhihuVoteType.Up);
        _inlineDownButton.Click += async (_, _) => await VoteActiveAsync(ZhihuVoteType.Down);
        var comments = CreateActionButton(FluentSymbol.Comment, $"评论 {FormatCount(ActiveArticle?.CommentCount ?? 0)}", "查看评论");
        comments.Click += async (_, _) => await ShowCommentsAsync();
        _inlineBookmarkButton = CreateActionButton(FluentSymbol.Bookmark, "收藏", "本地阅读收藏");
        _inlineBookmarkButton.Click += (_, _) => BookmarkActive();
        actions.Children.Add(_inlineUpButton);
        actions.Children.Add(_inlineDownButton);
        actions.Children.Add(comments);
        actions.Children.Add(_inlineBookmarkButton);
        body.Children.Add(actions);
        var secondary = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        if (!string.IsNullOrWhiteSpace(_activeQuestionId))
        {
            _inlinePreviousButton = new Button { Content = "‹ 上一个", Style = ResourceStyle("FeedActionButtonStyle") };
            _inlineNextButton = new Button { Content = "下一个 ›", Style = ResourceStyle("FeedActionButtonStyle") };
            _inlinePreviousButton.Click += async (_, _) => await MoveAnswerAsync(-1);
            _inlineNextButton.Click += async (_, _) => await MoveAnswerAsync(1);
            secondary.Children.Add(_inlinePreviousButton);
            secondary.Children.Add(_inlineNextButton);
        }
        var refresh = new Button { Content = "刷新", Style = ResourceStyle("FeedActionButtonStyle") };
        refresh.Click += async (_, _) => { if (_activeItem is { } item) await SelectItemAsync(item, refresh: true); };
        var focus = new Button { Content = "专注模式", Style = ResourceStyle("FeedActionButtonStyle") };
        focus.Click += (_, _) => ToggleFocus();
        var close = new Button { Content = "收起", Style = ResourceStyle("FeedActionButtonStyle") };
        close.Click += (_, _) => CloseReader();
        secondary.Children.Add(refresh);
        secondary.Children.Add(focus);
        secondary.Children.Add(close);
        body.Children.Add(secondary);
        return new Border
        {
            Background = ResourceBrush("QuietReadingSurfaceBrush"), BorderBrush = ResourceBrush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 10, 0, 0), Child = body
        };
    }

    public void CloseReader()
    {
        if (CommentsOverlay.Visibility == Visibility.Visible)
        {
            CloseComments();
            return;
        }
        _readerCancellation?.Cancel();
        _activeItem = null;
        ActiveArticle = null;
        ResetQuestionState();
        UpdateCardSelection();
        _focusMode = false;
        ReaderBusy.IsActive = false;
        ReaderBusy.Visibility = Visibility.Collapsed;
        ReaderCommands.IsHitTestVisible = false;
        ReaderCommands.Opacity = 0.55;
        ReaderDocumentHost.Children.Clear();
        ClearInlineHosts();
        ReaderPlaceholder.Text = "从左侧选择一篇回答，开始安静阅读";
        ReaderPlaceholder.Visibility = Visibility.Visible;
        App.Current.MainWindow?.SetReaderBack(false);
        ApplyLayout();
    }

    private void ClearInlineHosts()
    {
        _inlineUpButton = null;
        _inlineDownButton = null;
        _inlineBookmarkButton = null;
        _inlinePreviousButton = null;
        _inlineNextButton = null;
        foreach (var host in _inlineHosts.Values)
        {
            host.Children.Clear();
            host.Visibility = Visibility.Collapsed;
        }
    }

    private void FeedLayout_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (_loaded)
        {
            ApplyLayout();
            UpdateCommentsSheetLayout();
        }
    }

    private void ApplyLayout()
    {
        var mode = _settings.Current.ReadLayoutMode;
        var split = HasActiveArticle && (mode != ReadLayoutMode.InlineExpand || _focusMode);
        var width = ActualWidth;
        var narrow = width > 0 && width < 780;
        var readerOnly = split && HasActiveArticle && (_focusMode || narrow);
        FeedColumnDefinition.Width = split
            ? new GridLength(readerOnly ? 0 : width >= 1400 ? Math.Clamp(width * 0.34, 420, 560) : 380)
            : new GridLength(1, GridUnitType.Star);
        GutterDefinition.Width = new GridLength(split && !readerOnly ? 16 : 0);
        ReaderColumnDefinition.Width = split ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        FeedColumn.MaxWidth = split ? double.PositiveInfinity : 880;
        FeedColumn.Width = split ? double.NaN : Math.Min(880, Math.Max(0, FeedLayout.ActualWidth - 48));
        FeedColumn.HorizontalAlignment = split ? HorizontalAlignment.Stretch : HorizontalAlignment.Center;
        FeedColumn.Visibility = readerOnly ? Visibility.Collapsed : Visibility.Visible;
        ReadingSurface.Visibility = split ? Visibility.Visible : Visibility.Collapsed;
        ReaderCommands.Visibility = HasActiveArticle ? Visibility.Visible : Visibility.Collapsed;
        UpdateReaderWidth();
    }

    private void UpdateReaderWidth()
    {
        var width = Math.Max(_settings.Current.ReadingWidth, 780);
        if (ReaderScroll.ActualWidth > 0)
            width = Math.Min(width, Math.Max(0, ReaderScroll.ActualWidth - ReaderScroll.Padding.Left - ReaderScroll.Padding.Right));
        ReaderDocumentHost.MaxWidth = width;
        ReaderDocumentHost.Width = width;
        ReaderDocumentHost.HorizontalAlignment = HorizontalAlignment.Center;
    }

    private async Task ShowCommentsAsync()
    {
        if (ActiveArticle is not { } article) return;
        if (CommentsOverlay.Visibility == Visibility.Visible)
        {
            CloseComments();
            return;
        }
        _commentsPreviousFocus = FocusManager.GetFocusedElement(XamlRoot) as Control;
        UpdateCommentsSheetLayout();
        CommentsOverlay.Visibility = Visibility.Visible;
        FeedLayout.IsHitTestVisible = false;
        AnimateCommentsOpen();
        DispatcherQueue.TryEnqueue(() =>
        {
            if (CommentsOverlay.Visibility == Visibility.Visible) CommentsPane.FocusCloseButton();
        });
        await CommentsPane.LoadAsync(article.Kind, article.Id, article.CommentCount);
    }

    private void UpdateCommentsSheetLayout()
    {
        if (ActualWidth >= 900)
        {
            CommentsSheetHost.HorizontalAlignment = HorizontalAlignment.Center;
            CommentsSheetHost.VerticalAlignment = VerticalAlignment.Center;
            CommentsSheetHost.Width = Math.Min(700, ActualWidth - 96);
            CommentsSheetHost.Height = Math.Min(720, Math.Max(460, ActualHeight * 0.82));
            CommentsSheetHost.CornerRadius = new CornerRadius(12);
            CommentsPane.SetSheetMode(isBottomSheet: false);
        }
        else
        {
            CommentsSheetHost.HorizontalAlignment = HorizontalAlignment.Stretch;
            CommentsSheetHost.VerticalAlignment = VerticalAlignment.Bottom;
            CommentsSheetHost.Width = double.NaN;
            CommentsSheetHost.Height = Math.Max(420, ActualHeight * 0.78);
            CommentsSheetHost.CornerRadius = new CornerRadius(16, 16, 0, 0);
            CommentsPane.SetSheetMode(isBottomSheet: true);
        }
    }

    private void AnimateCommentsOpen()
    {
        _commentsStoryboard?.Stop();
        var slide = new DoubleAnimation
        {
            From = ActualWidth < 900 ? 48 : 20, To = 0, Duration = new Duration(TimeSpan.FromMilliseconds(240)),
            EnableDependentAnimation = true, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(slide, CommentsSheetTranslation);
        Storyboard.SetTargetProperty(slide, "Y");
        var fade = new DoubleAnimation
        {
            From = 0, To = 1, Duration = new Duration(TimeSpan.FromMilliseconds(200))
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
        FeedLayout.IsHitTestVisible = true;
        if (wasOpen && _loaded) _commentsPreviousFocus?.Focus(FocusState.Programmatic);
        _commentsPreviousFocus = null;
    }

    private async Task VoteFeedAsync(ZhihuFeedItem item, ZhihuVoteType requested, Button upButton)
    {
        if (item.Kind != ZhihuContentKind.Answer)
        {
            ShowError("赞同回答", "请打开问题中的回答后赞同；文章投票暂未由接口提供。");
            return;
        }
        if (!_loaded) return;
        var id = string.IsNullOrWhiteSpace(item.TargetId) ? item.Id : item.TargetId;
        var previous = _votes.GetValueOrDefault(id, item.UserVote);
        var vote = previous == requested ? ZhihuVoteType.Neutral : requested;
        upButton.IsEnabled = false;
        try
        {
            if (!await _client.Content.VoteAnswerAsync(id, vote, _lifetime?.Token ?? default))
                throw new InvalidOperationException("知乎未接受本次投票，请稍后重试。");
            _votes[id] = vote;
            if (ActiveArticle is { } article && article.Id == id)
            {
                ActiveArticle = article with
                {
                    UserVote = vote,
                    VoteupCount = Math.Max(0, article.VoteupCount + (vote == ZhihuVoteType.Up ? 1 : 0) - (article.UserVote == ZhihuVoteType.Up ? 1 : 0))
                };
                SyncCurrentAnswer();
            }
            UpdateVoteButtons();
        }
        catch (OperationCanceledException) when (!_loaded) { }
        catch (Exception ex) { if (_loaded) ShowError("投票失败", ex); }
        finally { upButton.IsEnabled = true; }
    }

    private async Task VoteActiveAsync(ZhihuVoteType requested)
    {
        if (ActiveArticle is not { Kind: ZhihuContentKind.Answer } article) return;
        if (!_loaded || ActiveArticle?.Id != article.Id) return;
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
            SyncCurrentAnswer();
            UpdateVoteButtons();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (_loaded) ShowError("投票失败", ex); }
        finally { UpdateVoteButtons(); }
    }

    private void UpdateVoteButtons()
    {
        var answer = ActiveArticle?.Kind == ZhihuContentKind.Answer;
        UpvoteButton.IsEnabled = answer;
        DownvoteButton.IsEnabled = answer;
        UpvoteButton.Content = ActiveArticle is { } article ? $"▲ 赞同 {FormatCount(article.VoteupCount)}" : "▲ 赞同";
        DownvoteButton.Content = "▼";
        UpvoteButton.Style = ResourceStyle(ActiveArticle?.UserVote == ZhihuVoteType.Up ? "ZhihuVoteActiveButtonStyle" : "ZhihuVoteButtonStyle");
        DownvoteButton.Style = ResourceStyle(ActiveArticle?.UserVote == ZhihuVoteType.Down ? "ZhihuVoteActiveButtonStyle" : "ZhihuVoteButtonStyle");
        ReaderCommentsButton.Content = $"💬 评论 {FormatCount(ActiveArticle?.CommentCount ?? 0)}";
        ReaderCommentsButton.IsEnabled = ReaderBookmarkButton.IsEnabled = ActiveArticle is not null;
        if (_inlineUpButton is not null)
        {
            _inlineUpButton.Content = UpvoteButton.Content;
            _inlineUpButton.Style = UpvoteButton.Style;
            _inlineUpButton.IsEnabled = answer;
        }
        if (_inlineDownButton is not null)
        {
            _inlineDownButton.Style = DownvoteButton.Style;
            _inlineDownButton.IsEnabled = answer;
        }
        if (_readerMetadataText is not null && ActiveArticle is { } active)
            _readerMetadataText.Text = $"更新于 {active.UpdatedTime.ToLocalTime():yyyy-MM-dd} · {FormatCount(active.VoteupCount)} 赞同";
        foreach (var (item, up, down, _) in _cardActions.Values)
        {
            var vote = _votes.GetValueOrDefault(ContentId(item), item.UserVote);
            var count = Math.Max(0, item.VoteupCount + (vote == ZhihuVoteType.Up ? 1 : 0) - (item.UserVote == ZhihuVoteType.Up ? 1 : 0));
            up.Content = $"▲ 赞同 {FormatCount(count)}";
            up.Style = ResourceStyle(vote == ZhihuVoteType.Up ? "ZhihuVoteActiveButtonStyle" : "ZhihuVoteButtonStyle");
            down.Style = ResourceStyle(vote == ZhihuVoteType.Down ? "ZhihuVoteActiveButtonStyle" : "ZhihuVoteButtonStyle");
        }
        UpdateBookmarkButtons();
    }

    private void SyncCurrentAnswer()
    {
        if (ActiveArticle is not { Kind: ZhihuContentKind.Answer } article) return;
        var index = _questionAnswers.FindIndex(answer => answer.Id == article.Id);
        if (index >= 0) _questionAnswers[index] = _questionAnswers[index] with { UserVote = article.UserVote, VoteupCount = article.VoteupCount };
    }

    private static ZhihuFeedItem BookmarkItem(ReadingArticle article) => new(article.Id, article.Kind, article.Title,
        article.Author.Headline, "", article.QuestionId, article.Id, article.Author,
        article.VoteupCount, article.CommentCount, 0, article.UpdatedTime, article.UpdatedTime);

    private void UpdateBookmarkButtons()
    {
        var saved = ActiveArticle is { } article && _bookmarks.Contains(BookmarkItem(article));
        ReaderBookmarkButton.Content = saved ? "★ 已收藏" : "★ 收藏";
        if (_inlineBookmarkButton is not null) SetActionLabel(_inlineBookmarkButton, saved ? "已收藏" : "收藏");
        foreach (var (item, _, _, bookmark) in _cardActions.Values)
            SetActionLabel(bookmark, _bookmarks.Contains(item) ? "已收藏" : "收藏");
    }

    private void BookmarkActive()
    {
        if (ActiveArticle is not { } article) return;
        var item = BookmarkItem(article);
        try
        {
            var added = _bookmarks.Toggle(item);
            UpdateBookmarkButtons();
            FeedSignInButton.Visibility = Visibility.Collapsed;
            FeedRecoveryActions.Visibility = Visibility.Collapsed;
            FeedNotice.Severity = InfoBarSeverity.Informational;
            FeedNotice.Title = added ? "已加入本地阅读收藏" : "已移除本地阅读收藏";
            FeedNotice.Message = "本地阅读收藏可在收藏夹中查看；不会修改知乎云端收藏夹。";
            FeedNotice.IsOpen = true;
        }
        catch (Exception ex) { ShowError("收藏未保存", ex); }
    }

    private void ToggleFocus()
    {
        if (ActiveArticle is null) return;
        _focusMode = !_focusMode;
        ApplyLayout();
        RenderActiveArticle();
    }

    private async void RefreshFeed_Click(object sender, RoutedEventArgs args) => await LoadFeedAsync(reset: true);
    private async void RetryFeed_Click(object sender, RoutedEventArgs args) => await LoadFeedAsync(reset: _feedIds.Count == 0);
    private async void FeedScroll_ViewChanged(object sender, ScrollViewerViewChangedEventArgs args)
    {
        if (FeedScroll.ScrollableHeight > 0 && FeedScroll.VerticalOffset >= FeedScroll.ScrollableHeight - 400 &&
            !_feedLoading && !_feedIsEnd && !_feedFailed)
            await LoadFeedAsync(reset: false);
    }
    private void ReaderScroll_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (_loaded) UpdateReaderWidth();
    }
    private void ReaderFooterLayout_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        var stacked = args.NewSize.Width < 760;
        Grid.SetColumnSpan(ReaderPrimaryActions, stacked ? 2 : 1);
        Grid.SetRow(ReaderSecondaryActions, stacked ? 1 : 0);
        Grid.SetColumn(ReaderSecondaryActions, stacked ? 0 : 1);
        Grid.SetColumnSpan(ReaderSecondaryActions, stacked ? 2 : 1);
        var compact = args.NewSize.Width < 450;
        Grid.SetRow(ReaderSocialActions, compact ? 1 : 0);
        Grid.SetColumn(ReaderSocialActions, compact ? 0 : 1);
        Grid.SetColumnSpan(ReaderSocialActions, compact ? 2 : 1);
    }
    private async void PreviousAnswer_Click(object sender, RoutedEventArgs args) => await MoveAnswerAsync(-1);
    private async void NextAnswer_Click(object sender, RoutedEventArgs args) => await MoveAnswerAsync(1);
    private void CommentsScrim_Tapped(object sender, TappedRoutedEventArgs args)
    {
        CloseComments();
        args.Handled = true;
    }
    private void FeedRoot_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Escape && CommentsOverlay.Visibility == Visibility.Visible)
        {
            CloseComments();
            args.Handled = true;
        }
    }
    private async void CollectionPicker_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_collectionsLoading || CollectionPicker.SelectedItem is not ComboBoxItem { Tag: string id } || id == _collectionId) return;
        _collectionId = id;
        await LoadFeedAsync(reset: true);
    }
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
    private void FeedSignIn_Click(object sender, RoutedEventArgs args) =>
        App.Current.SwitchToStartup(clearWebCookies: true, notice: "会话需要重新验证，请重新登录。");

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
    }
    private static string Key(ZhihuFeedItem item) => $"{item.Kind}:{(string.IsNullOrWhiteSpace(item.TargetId) ? item.Id : item.TargetId)}";
    private static ZhihuFeedItem PublicItem(string id, ZhihuContentKind kind, string title, string excerpt, string questionId,
        string? action = null) => new(id, kind, title, excerpt, "", questionId, id,
            new ZhihuUser("", "", "知乎热榜", "", ""), 0, 0, 0,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, ActionText: action);
}
