using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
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

public sealed record ReaderNavigationRequest(
    ZhihuContentKind Kind,
    string TargetId,
    string? QuestionId = null,
    string? InitialTitle = null,
    IReadOnlyList<ZhihuAnswerDetail>? PreloadedAnswers = null,
    int InitialAnswerIndex = 0);

public sealed partial class ReaderPage : Page
{
    private sealed record ReaderContent(
        string Id,
        ZhihuContentKind Kind,
        string QuestionId,
        string Title,
        ZhihuUser Author,
        ZhihuDocument Document,
        int VoteupCount,
        int CommentCount,
        DateTimeOffset CreatedTime,
        DateTimeOffset UpdatedTime,
        ZhihuVoteType UserVote = ZhihuVoteType.Neutral,
        string? IpInfo = null,
        bool IsThanked = false);

    private sealed class StreamCardEntry
    {
        public required ReaderContent Content { get; set; }
        public required Border Card { get; init; }
        public required Grid AuthorBar { get; init; }
        public required Button FollowButton { get; init; }
        public required TextBlock TopMetaText { get; init; }
        public required StackPanel BodyHost { get; init; }
        public ImageSource? AuthorAvatarImage { get; set; }
    }

    private readonly IZhihuClient _client;
    private readonly AppSettingsService _settings;
    private readonly LocalBookmarkService _bookmarks;
    private readonly NativeZhihuDocumentRenderer _renderer;
    private readonly List<StreamCardEntry> _streamEntries = [];
    private readonly HashSet<string> _renderedAnswerIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _followedAuthors = new(StringComparer.Ordinal);
    private ReaderNavigationRequest _request = new(ZhihuContentKind.Answer, "");
    private StreamCardEntry? _activeEntry;
    private ZhihuQuestionDetail? _questionDetail;
    private CancellationTokenSource? _loadCancellation;
    private string _questionId = "";
    private string _sortBy = "default";
    private int _answersOffset;
    private int _answersTotalCount;
    private bool _answersIsEnd;
    private bool _answersLoading;
    private bool _questionDetailExpanded;
    private bool _isFollowingQuestion;
    private bool _isGoodQuestion;
    private bool _suppressSortSelection;
    private bool _dockAuthorVisible;
    private bool _loaded;
    private bool _pendingLoad;
    private Storyboard? _commentsStoryboard;
    private Storyboard? _dockAuthorStoryboard;
    private Control? _commentsPreviousFocus;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _authorHoverTimer;
    private FrameworkElement? _authorHoverAnchor;
    private StreamCardEntry? _authorHoverEntry;
    private Flyout? _openAuthorFlyout;

    public ReaderPage()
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
        base.OnNavigatedTo(args);
        if (args.Parameter is ReaderNavigationRequest incoming)
        {
            _request = incoming;
            _sortBy = "default";
            _suppressSortSelection = true;
            try { SortBar.SelectedItem = SortDefaultItem; }
            finally { _suppressSortSelection = false; }
            if (_loaded) _ = LoadInitialAsync(forceRefresh: false);
            else _pendingLoad = true;
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs args)
    {
        base.OnNavigatedFrom(args);
        CancelAuthorHover();
        CloseComments();
    }

    public Task RefreshAsync() => LoadInitialAsync(forceRefresh: true);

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
        _loaded = true;
        _settings.Changed += OnSettingsChanged;
        if (!FloatingDockShadow.Receivers.Contains(ReaderScroll))
            FloatingDockShadow.Receivers.Add(ReaderScroll);
        UpdatePaperAndDockLayout();
        if (_pendingLoad)
        {
            _pendingLoad = false;
            await LoadInitialAsync(forceRefresh: false);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        _loaded = false;
        _settings.Changed -= OnSettingsChanged;
        CancelAuthorHover();
        CancelPending();
        CloseComments();
    }

    private void OnSettingsChanged(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(() =>
    {
        if (!_loaded) return;
        UpdatePaperAndDockLayout();
        foreach (var entry in _streamEntries)
        {
            entry.BodyHost.Children.Clear();
            entry.BodyHost.Children.Add(_renderer.Render(entry.Content.Document));
        }
    });

    private void CancelPending()
    {
        _loadCancellation?.Cancel();
        _loadCancellation?.Dispose();
        _loadCancellation = null;
    }

    private async Task LoadInitialAsync(bool forceRefresh)
    {
        if (string.IsNullOrWhiteSpace(_request.TargetId)) return;
        CancelPending();
        CancelAuthorHover();
        _loadCancellation = new CancellationTokenSource();
        var token = _loadCancellation.Token;

        CloseComments();
        HideNotice();
        _activeEntry = null;
        _questionDetail = null;
        _questionDetailExpanded = false;
        _isFollowingQuestion = false;
        _isGoodQuestion = false;
        _streamEntries.Clear();
        _renderedAnswerIds.Clear();
        _answersOffset = 0;
        _answersTotalCount = 0;
        _answersIsEnd = false;
        _answersLoading = false;
        _questionId = _request.QuestionId ?? "";

        AnswerStreamHost.Children.Clear();
        QuestionTopicPills.Children.Clear();
        QuestionTopicPills.Visibility = Visibility.Collapsed;
        QuestionDetailHost.Children.Clear();
        QuestionDetailBox.Visibility = Visibility.Collapsed;
        QuestionDetailToggleButton.Visibility = Visibility.Collapsed;
        QuestionStatsText.Visibility = Visibility.Collapsed;
        AnswerStreamHeader.Visibility = Visibility.Collapsed;
        AllAnswersLabel.Text = "查看全部回答";
        ErrorPlaceholder.Visibility = Visibility.Collapsed;
        FloatingDock.Visibility = Visibility.Collapsed;
        ResetDockAuthorImmediate();
        UpdateQuestionActionButtons();

        if (!string.IsNullOrWhiteSpace(_request.InitialTitle) &&
            _request.Kind != ZhihuContentKind.Article &&
            !string.IsNullOrWhiteSpace(_questionId))
        {
            QuestionContextHeader.Visibility = Visibility.Visible;
            QuestionTitleText.Text = _request.InitialTitle;
        }
        else
        {
            QuestionContextHeader.Visibility = Visibility.Collapsed;
        }

        // Fast-path when navigated from QuestionPage with preloaded answers
        if (!forceRefresh && _request.Kind == ZhihuContentKind.Answer &&
            _request.PreloadedAnswers is { Count: > 0 } preloaded)
        {
            var startIndex = Math.Clamp(_request.InitialAnswerIndex, 0, preloaded.Count - 1);
            var first = preloaded[startIndex];
            if (string.IsNullOrWhiteSpace(_questionId)) _questionId = first.QuestionId;
            _answersTotalCount = Math.Max(preloaded.Count, first.QuestionAnswerCount);
            _answersOffset = preloaded.Count;

            QuestionContextHeader.Visibility = !string.IsNullOrWhiteSpace(_questionId) ? Visibility.Visible : Visibility.Collapsed;
            QuestionTitleText.Text = first.QuestionTitle;
            AnswerStreamHeader.Visibility = !string.IsNullOrWhiteSpace(_questionId) ? Visibility.Visible : Visibility.Collapsed;

            AppendStreamContent(FromAnswer(first), token);
            for (var i = 0; i < preloaded.Count; i++)
            {
                if (i == startIndex) continue;
                AppendStreamContent(FromAnswer(preloaded[i]), token);
            }

            SetActiveEntry(_streamEntries.FirstOrDefault());
            UpdateQuestionHeaderState();
            FloatingDock.Visibility = _activeEntry is not null ? Visibility.Visible : Visibility.Collapsed;
            UpdatePaperAndDockLayout();
            ReaderScroll.ChangeView(null, 0, null, disableAnimation: true);

            if (!string.IsNullOrWhiteSpace(_questionId))
                _ = LoadQuestionDetailOnlyAsync(_questionId, token);
            return;
        }

        ReaderBusy.IsActive = true;
        ReaderBusy.Visibility = Visibility.Visible;
        try
        {
            switch (_request.Kind)
            {
                case ZhihuContentKind.Article:
                    var article = await _client.Content.GetArticleAsync(_request.TargetId, token);
                    token.ThrowIfCancellationRequested();
                    _questionId = "";
                    _answersIsEnd = true;
                    QuestionContextHeader.Visibility = Visibility.Collapsed;
                    AnswerStreamHeader.Visibility = Visibility.Collapsed;
                    AppendStreamContent(FromArticle(article), token);
                    SetActiveEntry(_streamEntries.FirstOrDefault());
                    break;

                case ZhihuContentKind.Answer:
                    var answer = await _client.Content.GetAnswerAsync(_request.TargetId, token);
                    token.ThrowIfCancellationRequested();
                    _questionId = string.IsNullOrWhiteSpace(answer.QuestionId) ? (_request.QuestionId ?? "") : answer.QuestionId;
                    _answersTotalCount = Math.Max(1, answer.QuestionAnswerCount);
                    _answersIsEnd = string.IsNullOrWhiteSpace(_questionId);

                    if (!string.IsNullOrWhiteSpace(_questionId))
                    {
                        QuestionContextHeader.Visibility = Visibility.Visible;
                        QuestionTitleText.Text = string.IsNullOrWhiteSpace(answer.QuestionTitle)
                            ? (_request.InitialTitle ?? "")
                            : answer.QuestionTitle;
                        AnswerStreamHeader.Visibility = Visibility.Visible;
                    }
                    AppendStreamContent(FromAnswer(answer), token);
                    SetActiveEntry(_streamEntries.FirstOrDefault());
                    UpdateQuestionHeaderState();
                    if (!string.IsNullOrWhiteSpace(_questionId))
                        _ = LoadQuestionContextAsync(_questionId, token);
                    break;

                case ZhihuContentKind.Question:
                    _questionId = string.IsNullOrWhiteSpace(_request.QuestionId) ? _request.TargetId : _request.QuestionId;
                    QuestionContextHeader.Visibility = Visibility.Visible;
                    AnswerStreamHeader.Visibility = Visibility.Visible;
                    await LoadQuestionContextAsync(_questionId, token);
                    token.ThrowIfCancellationRequested();
                    SetActiveEntry(_streamEntries.FirstOrDefault());
                    break;

                default:
                    throw new InvalidOperationException("当前内容类型暂不支持在阅读页打开，请通过浏览器查看。");
            }

            if (_streamEntries.Count > 0)
            {
                FloatingDock.Visibility = Visibility.Visible;
                UpdateDockState();
                UpdatePaperAndDockLayout();
                ReaderScroll.ChangeView(null, 0, null, disableAnimation: true);
            }
            else
            {
                ErrorPlaceholderText.Text = "暂时没有可阅读的内容。";
                ErrorPlaceholder.Visibility = Visibility.Visible;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                ShowError("正文加载失败", ex);
                ErrorPlaceholderText.Text = "全文暂不可用，可点击重新加载或在浏览器中打开";
                ErrorPlaceholder.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                ReaderBusy.IsActive = false;
                ReaderBusy.Visibility = Visibility.Collapsed;
            }
        }
    }

    private async Task ReloadStreamForSortAsync()
    {
        if (string.IsNullOrWhiteSpace(_questionId)) return;
        CancelPending();
        CancelAuthorHover();
        _loadCancellation = new CancellationTokenSource();
        var token = _loadCancellation.Token;

        CloseComments();
        _streamEntries.Clear();
        _renderedAnswerIds.Clear();
        AnswerStreamHost.Children.Clear();
        _activeEntry = null;
        _answersOffset = 0;
        _answersIsEnd = false;
        _answersLoading = true;
        ResetDockAuthorImmediate();
        ErrorPlaceholder.Visibility = Visibility.Collapsed;
        ReaderBusy.IsActive = true;
        ReaderBusy.Visibility = Visibility.Visible;
        try
        {
            var page = await _client.Content.GetQuestionAnswersAsync(_questionId, offset: 0, limit: 10, sortBy: _sortBy, cancellationToken: token);
            token.ThrowIfCancellationRequested();
            AppendAnswerPage(page, token);
            SetActiveEntry(_streamEntries.FirstOrDefault());
            FloatingDock.Visibility = _activeEntry is not null ? Visibility.Visible : Visibility.Collapsed;
            UpdateQuestionHeaderState();
            UpdatePaperAndDockLayout();
            ReaderScroll.ChangeView(null, 0, null, disableAnimation: true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested) ShowError("排序切换失败", ex);
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                _answersLoading = false;
                ReaderBusy.IsActive = false;
                ReaderBusy.Visibility = Visibility.Collapsed;
            }
        }
    }

    private async Task LoadQuestionDetailOnlyAsync(string questionId, CancellationToken token)
    {
        try
        {
            var detail = await _client.Content.GetQuestionAsync(questionId, token);
            token.ThrowIfCancellationRequested();
            if (_questionId != questionId) return;
            _questionDetail = detail;
            _isFollowingQuestion = detail.IsFollowing;
            _answersTotalCount = Math.Max(_answersTotalCount, detail.AnswerCount);
            UpdateQuestionHeaderState();
            UpdateQuestionActionButtons();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { }
    }

    private async Task LoadQuestionContextAsync(string questionId, CancellationToken token)
    {
        _answersLoading = true;
        try
        {
            var detailTask = TryGetQuestionDetailAsync(questionId, token);
            var answersTask = _client.Content.GetQuestionAnswersAsync(questionId, offset: 0, limit: 10, sortBy: _sortBy, cancellationToken: token);
            await Task.WhenAll(detailTask, answersTask);
            token.ThrowIfCancellationRequested();
            if (_questionId != questionId) return;

            _questionDetail = await detailTask;
            if (_questionDetail is not null)
            {
                _isFollowingQuestion = _questionDetail.IsFollowing;
                _answersTotalCount = Math.Max(_answersTotalCount, _questionDetail.AnswerCount);
            }
            var page = await answersTask;
            AppendAnswerPage(page, token);
            if (_activeEntry is null && _streamEntries.Count > 0)
            {
                SetActiveEntry(_streamEntries[0]);
                FloatingDock.Visibility = Visibility.Visible;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { }
        finally
        {
            if (!token.IsCancellationRequested && _questionId == questionId)
            {
                _answersLoading = false;
                UpdateQuestionHeaderState();
                UpdateQuestionActionButtons();
                UpdateDockState();
            }
        }
    }

    private async Task LoadMoreStreamAnswersAsync()
    {
        if (_answersLoading || _answersIsEnd || _loadCancellation is null || string.IsNullOrWhiteSpace(_questionId)) return;
        var token = _loadCancellation.Token;
        var qId = _questionId;
        _answersLoading = true;
        StreamMoreBusy.IsActive = true;
        StreamMoreBusy.Visibility = Visibility.Visible;
        try
        {
            var page = await _client.Content.GetQuestionAnswersAsync(qId, _answersOffset, limit: 10, sortBy: _sortBy, cancellationToken: token);
            token.ThrowIfCancellationRequested();
            if (_questionId != qId) return;
            AppendAnswerPage(page, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested) ShowError("更多回答加载失败", ex);
        }
        finally
        {
            if (!token.IsCancellationRequested && _questionId == qId)
            {
                _answersLoading = false;
                StreamMoreBusy.IsActive = false;
                StreamMoreBusy.Visibility = Visibility.Collapsed;
            }
        }
    }

    private async Task<ZhihuQuestionDetail?> TryGetQuestionDetailAsync(string questionId, CancellationToken token)
    {
        try { return await _client.Content.GetQuestionAsync(questionId, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { return null; }
    }

    private void AppendAnswerPage(ZhihuPagedResult<ZhihuAnswerDetail> page, CancellationToken token)
    {
        foreach (var answer in page.Items)
        {
            _answersTotalCount = Math.Max(_answersTotalCount, answer.QuestionAnswerCount);
            AppendStreamContent(FromAnswer(answer), token);
        }
        _answersOffset += page.Items.Count;
        _answersIsEnd = page.IsEnd || page.Items.Count == 0;
        _answersTotalCount = Math.Max(_answersTotalCount, page.TotalCount ?? 0);
        _answersTotalCount = Math.Max(_answersTotalCount, _streamEntries.Count);
        UpdateQuestionHeaderState();
    }

    private void AppendStreamContent(ReaderContent content, CancellationToken token)
    {
        if (content.Kind == ZhihuContentKind.Answer && !_renderedAnswerIds.Add(content.Id)) return;

        var compactPaper = ActualWidth > 0 && ActualWidth < 700;
        var bodyStack = new StackPanel { Spacing = 14 };

        if (content.Kind == ZhihuContentKind.Article && !string.IsNullOrWhiteSpace(content.Title))
        {
            bodyStack.Children.Add(new TextBlock
            {
                Text = content.Title,
                FontSize = 24,
                FontWeight = FontWeights.Bold,
                LineHeight = 34,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            });
        }

        // Author bar (40x40 avatar + name + headline + tactile follow button)
        var authorBar = new Grid { ColumnSpacing = 12 };
        authorBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        authorBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var avatar = new PersonPicture
        {
            Width = 40,
            Height = 40,
            DisplayName = string.IsNullOrWhiteSpace(content.Author.Name) ? "知乎用户" : content.Author.Name,
            VerticalAlignment = VerticalAlignment.Center
        };
        var authorTextStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        authorTextStack.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(content.Author.Name) ? "知乎用户" : content.Author.Name,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        if (!string.IsNullOrWhiteSpace(content.Author.Headline))
        {
            authorTextStack.Children.Add(new TextBlock
            {
                Text = content.Author.Headline,
                FontSize = 12,
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = ResourceBrush("TextFillColorSecondaryBrush")
            });
        }

        var authorIdentityRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        authorIdentityRow.Children.Add(avatar);
        authorIdentityRow.Children.Add(authorTextStack);

        var authorTrigger = new Button
        {
            Content = authorIdentityRow,
            Style = ResourceStyle("FluentSubtleButtonStyle"),
            Padding = new Thickness(4, 2, 8, 2),
            CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Left,
            HorizontalContentAlignment = HorizontalAlignment.Left
        };
        AutomationProperties.SetName(authorTrigger, $"查看作者 {content.Author.Name} 信息");
        authorBar.Children.Add(authorTrigger);

        var hasToken = !string.IsNullOrWhiteSpace(content.Author.UrlToken);
        var followButton = new Button
        {
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = hasToken,
            Visibility = hasToken ? Visibility.Visible : Visibility.Collapsed
        };
        ApplyFollowButtonStyle(followButton, _followedAuthors.Contains(content.Author.UrlToken));
        Grid.SetColumn(followButton, 1);
        authorBar.Children.Add(followButton);
        bodyStack.Children.Add(authorBar);

        // Top metadata strip (vote count + publish time + edit time + IP location)
        var topMetaText = new TextBlock
        {
            Text = BuildTopMetadataText(content),
            Style = ResourceStyle("FeedMetadataTextStyle"),
            FontSize = 12,
            Margin = new Thickness(2, -4, 0, 0)
        };
        topMetaText.Visibility = string.IsNullOrWhiteSpace(topMetaText.Text) ? Visibility.Collapsed : Visibility.Visible;
        bodyStack.Children.Add(topMetaText);

        // Crisp hairline divider
        bodyStack.Children.Add(new Border
        {
            Height = 1,
            Background = ResourceBrush("DividerStrokeColorDefaultBrush")
        });

        // Native body document
        var documentHost = new StackPanel { Spacing = 18 };
        documentHost.Children.Add(_renderer.Render(content.Document));
        bodyStack.Children.Add(documentHost);

        var card = new Border
        {
            Style = ResourceStyle("FluentCardStyle"),
            Padding = compactPaper ? new Thickness(20, 20, 20, 24) : new Thickness(28, 24, 28, 28),
            VerticalAlignment = VerticalAlignment.Top,
            Child = bodyStack
        };

        var entry = new StreamCardEntry
        {
            Content = content,
            Card = card,
            AuthorBar = authorBar,
            FollowButton = followButton,
            TopMetaText = topMetaText,
            BodyHost = documentHost
        };

        card.ContextFlyout = BuildCardContextFlyout(entry);
        followButton.Click += async (_, _) => await ToggleFollowAuthorAsync(entry.Content.Author.UrlToken);
        authorTrigger.Click += (_, _) =>
        {
            CancelAuthorHover();
            ShowAuthorCardFlyout(authorTrigger, entry, FlyoutPlacementMode.BottomEdgeAlignedLeft);
        };
        authorTrigger.PointerEntered += (_, _) => ScheduleAuthorHover(authorTrigger, entry, FlyoutPlacementMode.BottomEdgeAlignedLeft);
        authorTrigger.PointerExited += (_, _) => CancelAuthorHover();

        _ = LoadEntryAvatarAsync(entry, avatar, content.Author.AvatarUrl, token);

        _streamEntries.Add(entry);
        AnswerStreamHost.Children.Add(card);
    }

    private async Task LoadEntryAvatarAsync(StreamCardEntry entry, PersonPicture avatar, string? url, CancellationToken token)
    {
        try
        {
            var image = await ZhihuImageLoader.LoadAsync(url, 96, token);
            if (!token.IsCancellationRequested && image is not null)
            {
                entry.AuthorAvatarImage = image;
                avatar.ProfilePicture = image;
                if (ReferenceEquals(_activeEntry, entry))
                    DockAuthorAvatar.ProfilePicture = image;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { }
    }

    private void SetActiveEntry(StreamCardEntry? entry)
    {
        if (ReferenceEquals(_activeEntry, entry)) return;
        _activeEntry = entry;
        SyncDockAuthorContent();
        UpdateDockState();
    }

    private void SyncDockAuthorContent()
    {
        if (_activeEntry is null) return;
        var author = _activeEntry.Content.Author;
        DockAuthorAvatar.DisplayName = string.IsNullOrWhiteSpace(author.Name) ? "知乎用户" : author.Name;
        DockAuthorAvatar.ProfilePicture = _activeEntry.AuthorAvatarImage;
        ToolTipService.SetToolTip(DockAuthorButton, string.IsNullOrWhiteSpace(author.Name) ? "作者信息" : author.Name);
    }

    private void UpdateActiveEntryAndDockAuthorOnScroll()
    {
        if (_streamEntries.Count == 0 || ReaderScroll.ActualHeight <= 0) return;
        var viewportHeight = ReaderScroll.ActualHeight;
        var focalY = viewportHeight * 0.28;

        StreamCardEntry? best = null;
        double bestOverlap = -1;
        foreach (var entry in _streamEntries)
        {
            if (entry.Card.Visibility != Visibility.Visible || entry.Card.ActualHeight <= 0) continue;
            var top = entry.Card.TransformToVisual(ReaderScroll).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
            var bottom = top + entry.Card.ActualHeight;
            if (top <= focalY && bottom >= focalY)
            {
                best = entry;
                break;
            }
            var overlap = Math.Min(bottom, viewportHeight) - Math.Max(top, 0);
            if (overlap > bestOverlap)
            {
                bestOverlap = overlap;
                best = entry;
            }
        }

        if (best is not null && !ReferenceEquals(best, _activeEntry))
            SetActiveEntry(best);

        if (_activeEntry is not null && _activeEntry.AuthorBar.ActualHeight > 0)
        {
            var authorBottom = _activeEntry.AuthorBar
                .TransformToVisual(ReaderScroll)
                .TransformPoint(new Windows.Foundation.Point(0, _activeEntry.AuthorBar.ActualHeight)).Y;
            var shouldShow = authorBottom < 4;
            if (shouldShow != _dockAuthorVisible)
                AnimateDockAuthor(shouldShow);
        }
    }

    private void ResetDockAuthorImmediate()
    {
        _dockAuthorStoryboard?.Stop();
        _dockAuthorStoryboard = null;
        _dockAuthorVisible = false;
        DockAuthorHost.Opacity = 0;
        DockAuthorTransform.TranslateY = -12;
        DockAuthorTransform.ScaleX = 0.85;
        DockAuthorTransform.ScaleY = 0.85;
        DockAuthorHost.Visibility = Visibility.Collapsed;
    }

    private void AnimateDockAuthor(bool show)
    {
        _dockAuthorVisible = show;
        _dockAuthorStoryboard?.Stop();
        _dockAuthorStoryboard = null;

        if (show)
        {
            SyncDockAuthorContent();
            DockAuthorHost.Visibility = Visibility.Visible;
            var sb = new Storyboard();
            var dur = new Duration(TimeSpan.FromMilliseconds(220));
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

            var fade = new DoubleAnimation { From = DockAuthorHost.Opacity, To = 1, Duration = dur, EasingFunction = ease };
            Storyboard.SetTarget(fade, DockAuthorHost);
            Storyboard.SetTargetProperty(fade, "Opacity");

            var slide = new DoubleAnimation { From = -12, To = 0, Duration = dur, EasingFunction = ease };
            Storyboard.SetTarget(slide, DockAuthorTransform);
            Storyboard.SetTargetProperty(slide, "TranslateY");

            var scaleX = new DoubleAnimation { From = 0.85, To = 1, Duration = dur, EasingFunction = ease };
            Storyboard.SetTarget(scaleX, DockAuthorTransform);
            Storyboard.SetTargetProperty(scaleX, "ScaleX");

            var scaleY = new DoubleAnimation { From = 0.85, To = 1, Duration = dur, EasingFunction = ease };
            Storyboard.SetTarget(scaleY, DockAuthorTransform);
            Storyboard.SetTargetProperty(scaleY, "ScaleY");

            sb.Children.Add(fade);
            sb.Children.Add(slide);
            sb.Children.Add(scaleX);
            sb.Children.Add(scaleY);
            _dockAuthorStoryboard = sb;
            sb.Begin();
        }
        else
        {
            var sb = new Storyboard();
            var dur = new Duration(TimeSpan.FromMilliseconds(160));
            var ease = new CubicEase { EasingMode = EasingMode.EaseIn };

            var fade = new DoubleAnimation { From = DockAuthorHost.Opacity, To = 0, Duration = dur, EasingFunction = ease };
            Storyboard.SetTarget(fade, DockAuthorHost);
            Storyboard.SetTargetProperty(fade, "Opacity");

            var slide = new DoubleAnimation { From = DockAuthorTransform.TranslateY, To = -10, Duration = dur, EasingFunction = ease };
            Storyboard.SetTarget(slide, DockAuthorTransform);
            Storyboard.SetTargetProperty(slide, "TranslateY");

            sb.Children.Add(fade);
            sb.Children.Add(slide);
            sb.Completed += (_, _) =>
            {
                if (!_dockAuthorVisible)
                    DockAuthorHost.Visibility = Visibility.Collapsed;
            };
            _dockAuthorStoryboard = sb;
            sb.Begin();
        }
    }

    private void ScheduleAuthorHover(FrameworkElement anchor, StreamCardEntry entry, FlyoutPlacementMode placement)
    {
        CancelAuthorHover();
        _authorHoverAnchor = anchor;
        _authorHoverEntry = entry;
        _authorHoverTimer = DispatcherQueue.CreateTimer();
        _authorHoverTimer.Interval = TimeSpan.FromMilliseconds(260);
        _authorHoverTimer.IsRepeating = false;
        _authorHoverTimer.Tick += (_, _) =>
        {
            if (_authorHoverAnchor is not null && _authorHoverEntry is not null && _loaded)
                ShowAuthorCardFlyout(_authorHoverAnchor, _authorHoverEntry, placement);
        };
        _authorHoverTimer.Start();
    }

    private void CancelAuthorHover()
    {
        if (_authorHoverTimer is not null)
        {
            _authorHoverTimer.Stop();
            _authorHoverTimer = null;
        }
        _authorHoverAnchor = null;
        _authorHoverEntry = null;
    }

    private void ShowAuthorCardFlyout(FrameworkElement anchor, StreamCardEntry entry, FlyoutPlacementMode placement)
    {
        _openAuthorFlyout?.Hide();
        var author = entry.Content.Author;
        var root = new StackPanel { Width = 288, Spacing = 12 };

        // Header: Avatar + Name + Headline
        var header = new Grid { ColumnSpacing = 12 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var pic = new PersonPicture
        {
            Width = 48,
            Height = 48,
            DisplayName = string.IsNullOrWhiteSpace(author.Name) ? "知乎用户" : author.Name,
            ProfilePicture = entry.AuthorAvatarImage,
            VerticalAlignment = VerticalAlignment.Top
        };
        header.Children.Add(pic);
        var meta = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        meta.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(author.Name) ? "知乎用户" : author.Name,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        meta.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(author.Headline) ? "知乎答主" : author.Headline,
            FontSize = 12,
            Foreground = ResourceBrush("TextFillColorSecondaryBrush"),
            MaxLines = 2,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        Grid.SetColumn(meta, 1);
        header.Children.Add(meta);
        root.Children.Add(header);

        // 3D Stats Strip (回答 · 文章 · 关注者)
        var statsGrid = new Grid();
        statsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        statsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        statsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        statsGrid.Children.Add(BuildStatColumn("回答", FormatCompactCount(author.AnswerCount), 0));
        statsGrid.Children.Add(BuildStatColumn("文章", FormatCompactCount(author.ArticlesCount), 1));
        statsGrid.Children.Add(BuildStatColumn("关注者", FormatCompactCount(author.FollowerCount), 2));
        root.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(6),
            Background = ResourceBrush("SubtleFillColorSecondaryBrush"),
            Padding = new Thickness(8, 8, 8, 8),
            Child = statsGrid
        });

        // Action row: Follow + Open Profile
        var actionRow = new Grid { ColumnSpacing = 8 };
        actionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var hasToken = !string.IsNullOrWhiteSpace(author.UrlToken);
        var flyoutFollow = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsEnabled = hasToken
        };
        ApplyFollowButtonStyle(flyoutFollow, _followedAuthors.Contains(author.UrlToken));
        flyoutFollow.Click += async (_, _) =>
        {
            await ToggleFollowAuthorAsync(author.UrlToken);
            ApplyFollowButtonStyle(flyoutFollow, _followedAuthors.Contains(author.UrlToken));
        };
        actionRow.Children.Add(flyoutFollow);

        var openProfile = new Button
        {
            Content = "查看主页",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(12, 6, 12, 6),
            CornerRadius = new CornerRadius(6),
            IsEnabled = hasToken
        };
        openProfile.Click += async (_, _) =>
        {
            _openAuthorFlyout?.Hide();
            if (hasToken)
                await OpenInBrowserAsync($"https://www.zhihu.com/people/{author.UrlToken}");
        };
        Grid.SetColumn(openProfile, 1);
        actionRow.Children.Add(openProfile);
        root.Children.Add(actionRow);

        var flyout = new Flyout
        {
            Placement = placement,
            LightDismissOverlayMode = LightDismissOverlayMode.Off,
            Content = root
        };
        _openAuthorFlyout = flyout;
        flyout.ShowAt(anchor);
    }

    private StackPanel BuildStatColumn(string label, string value, int col)
    {
        var panel = new StackPanel { Spacing = 2, HorizontalAlignment = HorizontalAlignment.Center };
        panel.Children.Add(new TextBlock
        {
            Text = value,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center
        });
        panel.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 11,
            Foreground = ResourceBrush("TextFillColorSecondaryBrush"),
            HorizontalAlignment = HorizontalAlignment.Center
        });
        Grid.SetColumn(panel, col);
        return panel;
    }

    private void UpdateQuestionHeaderState()
    {
        if (QuestionContextHeader.Visibility != Visibility.Visible) return;
        if (_questionDetail is { } q)
        {
            QuestionTitleText.Text = q.Title;

            QuestionTopicPills.Children.Clear();
            if (q.Topics is { Count: > 0 })
            {
                foreach (var topic in q.Topics.Take(6))
                {
                    if (string.IsNullOrWhiteSpace(topic)) continue;
                    QuestionTopicPills.Children.Add(new Border
                    {
                        Background = ResourceBrush("ZhihuVotePillBrush"),
                        CornerRadius = new CornerRadius(12),
                        Padding = new Thickness(10, 3, 10, 3),
                        Child = new TextBlock
                        {
                            Text = topic,
                            FontSize = 12,
                            Foreground = ResourceBrush("ZhihuVotePillForegroundBrush")
                        }
                    });
                }
                QuestionTopicPills.Visibility = QuestionTopicPills.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            }

            var stats = new List<string>();
            if (q.AnswerCount > 0) stats.Add($"{q.AnswerCount:N0} 个回答");
            if (q.FollowerCount > 0) stats.Add($"{q.FollowerCount:N0} 人关注");
            if (q.VisitCount > 0) stats.Add($"{q.VisitCount:N0} 次浏览");
            if (stats.Count > 0)
            {
                QuestionStatsText.Text = string.Join(" · ", stats);
                QuestionStatsText.Visibility = Visibility.Visible;
            }
        }

        var count = Math.Max(_answersTotalCount, _streamEntries.Count);
        AllAnswersLabel.Text = count > 0 ? $"查看全部 {count:N0} 个回答" : "查看全部回答";
        StreamHeaderTitle.Text = count > 0 ? $"全部回答 ({count:N0})" : "全部回答";

        var hasDetail = _questionDetail?.DetailDocument.Blocks.Count > 0;
        QuestionDetailToggleButton.Visibility = hasDetail ? Visibility.Visible : Visibility.Collapsed;
        if (!hasDetail)
        {
            QuestionDetailBox.Visibility = Visibility.Collapsed;
            return;
        }
        QuestionDetailToggleLabel.Text = _questionDetailExpanded ? "收起描述" : "问题描述";
        QuestionDetailToggleIcon.Symbol = _questionDetailExpanded ? FluentSymbol.ChevronUp : FluentSymbol.ChevronDown;
        QuestionDetailBox.Visibility = _questionDetailExpanded ? Visibility.Visible : Visibility.Collapsed;
        if (_questionDetailExpanded && QuestionDetailHost.Children.Count == 0 && _questionDetail is not null)
        {
            QuestionDetailHost.Children.Add(_renderer.Render(_questionDetail.DetailDocument));
        }
    }

    private void UpdateQuestionActionButtons()
    {
        FollowQuestionLabel.Text = _isFollowingQuestion ? "已关注" : "关注问题";
        FollowQuestionIcon.Symbol = _isFollowingQuestion ? FluentSymbol.Checkmark : FluentSymbol.Add;
        FollowQuestionButton.Style = _isFollowingQuestion ? null : ResourceStyle("ZhihuVoteButtonStyle");
        FollowQuestionButton.Padding = new Thickness(12, 6, 12, 6);
        FollowQuestionButton.CornerRadius = new CornerRadius(6);

        GoodQuestionLabel.Text = _isGoodQuestion ? "已赞好问题" : "好问题";
        GoodQuestionIcon.IconVariant = _isGoodQuestion ? FluentIconVariant.Filled : FluentIconVariant.Regular;
        GoodQuestionButton.Style = _isGoodQuestion ? ResourceStyle("ZhihuVoteButtonStyle") : null;
        GoodQuestionButton.Padding = new Thickness(11, 6, 11, 6);
        GoodQuestionButton.CornerRadius = new CornerRadius(6);

        var commentCount = _questionDetail?.CommentCount ?? 0;
        QuestionCommentsLabel.Text = commentCount > 0 ? $"评论 {FormatCompactCount(commentCount)}" : "评论";
    }

    private void ApplyFollowButtonStyle(Button button, bool isFollowing)
    {
        button.Content = isFollowing ? "已关注" : "+ 关注";
        button.Style = isFollowing ? null : ResourceStyle("ZhihuVoteButtonStyle");
        button.Padding = new Thickness(14, 6, 14, 6);
        button.CornerRadius = new CornerRadius(6);
    }

    private void UpdateDockState()
    {
        if (_activeEntry?.Content is not { } article) return;
        var isAnswer = article.Kind == ZhihuContentKind.Answer;
        var isUp = article.UserVote == ZhihuVoteType.Up;
        var isDown = article.UserVote == ZhihuVoteType.Down;
        var isThanked = article.IsThanked;
        var pillBg = ResourceBrush("ZhihuVotePillBrush");
        var heartPillBg = ResourceBrush("ZhihuHeartPillBrush");
        var heartFg = ResourceBrush("ZhihuHeartForegroundBrush");
        var transparentBg = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        var accent = ResourceBrush("ZhihuVotePillForegroundBrush");
        var secondary = ResourceBrush("TextFillColorSecondaryBrush");

        DockUpvoteButton.IsEnabled = isAnswer;
        DockDownvoteButton.IsEnabled = isAnswer;
        DockUpvoteButton.Background = isUp ? pillBg : transparentBg;
        DockUpvoteIcon.IconVariant = isUp ? FluentIconVariant.Filled : FluentIconVariant.Regular;
        DockUpvoteIcon.Foreground = isUp ? accent : secondary;
        DockUpvoteText.Text = FormatCompactCount(article.VoteupCount);
        DockUpvoteText.Foreground = isUp ? accent : secondary;

        DockDownvoteButton.Background = isDown ? pillBg : transparentBg;
        DockDownvoteIcon.IconVariant = isDown ? FluentIconVariant.Filled : FluentIconVariant.Regular;
        DockDownvoteIcon.Foreground = isDown ? accent : secondary;

        DockCommentsText.Text = article.CommentCount > 0 ? FormatCompactCount(article.CommentCount) : "评论";

        DockHeartButton.IsEnabled = isAnswer;
        DockHeartButton.Background = isThanked ? heartPillBg : transparentBg;
        DockHeartIcon.IconVariant = isThanked ? FluentIconVariant.Filled : FluentIconVariant.Regular;
        DockHeartIcon.Foreground = isThanked ? heartFg : secondary;
        DockHeartText.Text = isThanked ? "已喜欢" : "喜欢";
        DockHeartText.Foreground = isThanked ? heartFg : secondary;

        var saved = _bookmarks.Contains(ToBookmarkItem(article));
        DockBookmarkButton.Background = saved ? pillBg : transparentBg;
        DockBookmarkIcon.IconVariant = saved ? FluentIconVariant.Filled : FluentIconVariant.Regular;
        DockBookmarkIcon.Foreground = saved ? accent : secondary;
        DockBookmarkText.Text = saved ? "已藏" : "收藏";
        DockBookmarkText.Foreground = saved ? accent : secondary;
    }

    private void UpdatePaperAndDockLayout()
    {
        var paperMax = Math.Clamp(_settings.Current.ReadingWidth, 680, 960);
        PaperColumn.MaxWidth = paperMax;

        var viewportWidth = ActualWidth;
        var compactPaper = viewportWidth > 0 && viewportWidth < 700;
        var horizontalPadding = compactPaper ? 16.0 : 24.0;
        var effectiveCardWidth = Math.Min(paperMax, Math.Max(0, viewportWidth - horizontalPadding * 2));
        var sideGutter = (viewportWidth - effectiveCardWidth) / 2.0;
        const double verticalDockWidth = 68.0;
        var wide = viewportWidth >= 1040 && sideGutter >= verticalDockWidth + 36;

        if (wide)
        {
            var rightMargin = Math.Max(16, sideGutter - 20 - verticalDockWidth);
            FloatingDock.HorizontalAlignment = HorizontalAlignment.Right;
            FloatingDock.VerticalAlignment = VerticalAlignment.Center;
            FloatingDock.Margin = new Thickness(0, 0, rightMargin, 0);
            FloatingDock.Padding = new Thickness(6, 10, 6, 10);
            FloatingDock.CornerRadius = new CornerRadius(14);
            FloatingDock.Translation = new System.Numerics.Vector3(0, 0, 16);
            DockPanel.Orientation = Orientation.Vertical;
            DockPanel.Spacing = 4;
            DockAuthorHost.Orientation = Orientation.Vertical;
            DockDownvoteButton.Width = 42;
            DockDownvoteButton.Height = 28;

            SetDividerOrientation(DockAuthorDivider, vertical: false);
            SetDividerOrientation(DockDivider1, vertical: false);
            SetDividerOrientation(DockDividerMore, vertical: false);
            PaperOuterHost.Padding = new Thickness(horizontalPadding, 16, horizontalPadding, 56);
        }
        else
        {
            // Floating elevated bottom bar (悬浮底栏)
            FloatingDock.HorizontalAlignment = HorizontalAlignment.Center;
            FloatingDock.VerticalAlignment = VerticalAlignment.Bottom;
            FloatingDock.Margin = new Thickness(16, 0, 16, 18);
            FloatingDock.Padding = new Thickness(12, 8, 12, 8);
            FloatingDock.CornerRadius = new CornerRadius(16);
            FloatingDock.Translation = new System.Numerics.Vector3(0, 0, 20);
            DockPanel.Orientation = Orientation.Horizontal;
            DockPanel.Spacing = 4;
            DockAuthorHost.Orientation = Orientation.Horizontal;
            DockDownvoteButton.Width = 34;
            DockDownvoteButton.Height = 34;

            SetDividerOrientation(DockAuthorDivider, vertical: true);
            SetDividerOrientation(DockDivider1, vertical: true);
            SetDividerOrientation(DockDividerMore, vertical: true);
            PaperOuterHost.Padding = new Thickness(horizontalPadding, 12, horizontalPadding, 108);
        }

        QuestionContextHeader.Padding = compactPaper
            ? new Thickness(18, 16, 18, 16)
            : new Thickness(28, 20, 28, 20);

        var cardPadding = compactPaper ? new Thickness(20, 20, 20, 24) : new Thickness(28, 24, 28, 28);
        foreach (var entry in _streamEntries)
            entry.Card.Padding = cardPadding;
    }

    private static void SetDividerOrientation(Border divider, bool vertical)
    {
        if (vertical)
        {
            divider.Width = 1;
            divider.Height = 24;
            divider.Margin = new Thickness(4, 4, 4, 4);
        }
        else
        {
            divider.Width = double.NaN;
            divider.Height = 1;
            divider.Margin = new Thickness(8, 4, 8, 4);
        }
    }

    private MenuFlyout BuildCardContextFlyout(StreamCardEntry entry)
    {
        var flyout = new MenuFlyout();
        var article = entry.Content;
        var contentUrl = GetCanonicalUrl(article.Kind, article.Id, _questionId);

        var notInterested = new MenuFlyoutItem
        {
            Text = "不感兴趣 / 我不喜欢",
            Icon = new FluentSymbolIcon { Symbol = FluentSymbol.EyeOff }
        };
        notInterested.Click += (_, _) => DismissEntry(entry);
        flyout.Items.Add(notInterested);

        var report = new MenuFlyoutItem
        {
            Text = "举报",
            Icon = new FluentSymbolIcon { Symbol = FluentSymbol.Flag }
        };
        report.Click += async (_, _) => await ReportContentAsync(article);
        flyout.Items.Add(report);

        flyout.Items.Add(new MenuFlyoutSeparator());

        var openBrowser = new MenuFlyoutItem
        {
            Text = "在浏览器中打开",
            Icon = new FluentSymbolIcon { Symbol = FluentSymbol.Open }
        };
        openBrowser.Click += async (_, _) => await OpenInBrowserAsync(contentUrl);
        flyout.Items.Add(openBrowser);

        if (article.Kind == ZhihuContentKind.Answer && !string.IsNullOrWhiteSpace(_questionId))
        {
            var questionUrl = $"https://www.zhihu.com/question/{_questionId}";
            var openQuestion = new MenuFlyoutItem
            {
                Text = "在浏览器中打开问题",
                Icon = new FluentSymbolIcon { Symbol = FluentSymbol.Open }
            };
            openQuestion.Click += async (_, _) => await OpenInBrowserAsync(questionUrl);
            flyout.Items.Add(openQuestion);
        }

        var copyLink = new MenuFlyoutItem
        {
            Text = "复制链接",
            Icon = new FluentSymbolIcon { Symbol = FluentSymbol.Copy }
        };
        copyLink.Click += (_, _) => CopyLink(contentUrl);
        flyout.Items.Add(copyLink);

        flyout.Items.Add(new MenuFlyoutSeparator());

        var refreshItem = new MenuFlyoutItem
        {
            Text = "刷新内容",
            Icon = new FluentSymbolIcon { Symbol = FluentSymbol.ArrowClockwise }
        };
        refreshItem.Click += async (_, _) => await RefreshAsync();
        flyout.Items.Add(refreshItem);

        return flyout;
    }

    private void DismissEntry(StreamCardEntry entry)
    {
        entry.Card.Visibility = Visibility.Collapsed;
        var nextVisible = _streamEntries.FirstOrDefault(e => e.Card.Visibility == Visibility.Visible);
        if (nextVisible is not null)
        {
            SetActiveEntry(nextVisible);
            UpdateActiveEntryAndDockAuthorOnScroll();
        }
        else if (!_answersIsEnd && !string.IsNullOrWhiteSpace(_questionId))
        {
            _ = LoadMoreStreamAnswersAsync();
        }
        App.Current.MainWindow?.ShowNotice("已减少类似内容", "已隐藏当前回答。");
    }

    private static async Task ReportContentAsync(ReaderContent article)
    {
        var type = article.Kind == ZhihuContentKind.Article ? "article" : "answer";
        var url = $"https://www.zhihu.com/report?id={article.Id}&type={type}";
        await OpenInBrowserAsync(url);
        App.Current.MainWindow?.ShowNotice("举报", "已在浏览器中打开知乎举报页面。");
    }

    private async Task VoteAsync(ZhihuVoteType requested)
    {
        if (_activeEntry is not { Content.Kind: ZhihuContentKind.Answer } entry || _loadCancellation is null) return;
        var article = entry.Content;
        var token = _loadCancellation.Token;
        var vote = article.UserVote == requested ? ZhihuVoteType.Neutral : requested;
        DockUpvoteButton.IsEnabled = false;
        DockDownvoteButton.IsEnabled = false;
        try
        {
            if (!await _client.Content.VoteAnswerAsync(article.Id, vote, token))
                throw new InvalidOperationException("知乎未接受本次投票，请稍后重试。");
            var newCount = Math.Max(0, article.VoteupCount + (vote == ZhihuVoteType.Up ? 1 : 0) - (article.UserVote == ZhihuVoteType.Up ? 1 : 0));
            entry.Content = article with { UserVote = vote, VoteupCount = newCount };
            entry.TopMetaText.Text = BuildTopMetadataText(entry.Content);
            entry.TopMetaText.Visibility = string.IsNullOrWhiteSpace(entry.TopMetaText.Text) ? Visibility.Collapsed : Visibility.Visible;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) ShowError("投票失败", ex); }
        finally { if (!token.IsCancellationRequested) UpdateDockState(); }
    }

    private async Task ThankActiveAsync()
    {
        if (_activeEntry is not { Content.Kind: ZhihuContentKind.Answer } entry || _loadCancellation is null) return;
        var article = entry.Content;
        var token = _loadCancellation.Token;
        var nextThank = !article.IsThanked;
        DockHeartButton.IsEnabled = false;
        try
        {
            if (!await _client.Content.ThankAnswerAsync(article.Id, nextThank, token))
                throw new InvalidOperationException("知乎未接受本次喜欢操作，请稍后重试。");
            entry.Content = article with { IsThanked = nextThank };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) ShowError("喜欢操作失败", ex); }
        finally { if (!token.IsCancellationRequested) UpdateDockState(); }
    }

    private async Task ToggleFollowAuthorAsync(string urlToken)
    {
        if (string.IsNullOrWhiteSpace(urlToken) || _loadCancellation is null) return;
        var token = _loadCancellation.Token;
        var follow = !_followedAuthors.Contains(urlToken);
        var matchingEntries = _streamEntries.Where(e => string.Equals(e.Content.Author.UrlToken, urlToken, StringComparison.Ordinal)).ToArray();
        foreach (var e in matchingEntries) e.FollowButton.IsEnabled = false;
        try
        {
            if (!await _client.Content.SetFollowMemberAsync(urlToken, follow, token))
                throw new InvalidOperationException("知乎未接受关注操作，请稍后重试。");
            token.ThrowIfCancellationRequested();
            if (follow) _followedAuthors.Add(urlToken);
            else _followedAuthors.Remove(urlToken);
            foreach (var e in matchingEntries) ApplyFollowButtonStyle(e.FollowButton, follow);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) ShowError("关注操作失败", ex); }
        finally
        {
            if (!token.IsCancellationRequested)
                foreach (var e in matchingEntries) e.FollowButton.IsEnabled = true;
        }
    }

    private void BookmarkActive()
    {
        if (_activeEntry?.Content is not { } article) return;
        try
        {
            var added = _bookmarks.Toggle(ToBookmarkItem(article));
            UpdateDockState();
            App.Current.MainWindow?.ShowNotice(
                added ? "已加入本地收藏" : "已取消本地收藏",
                added ? "可在左侧“收藏 · 本地阅读收藏”中查看。" : "已从本地阅读收藏移除。");
        }
        catch (Exception ex) { ShowError("收藏未保存", ex); }
    }

    private async Task ShowCommentsAsync(ZhihuContentKind kind, string targetId, int commentCount)
    {
        if (string.IsNullOrWhiteSpace(targetId)) return;
        if (CommentsOverlay.Visibility == Visibility.Visible)
        {
            CloseComments();
            return;
        }
        _commentsPreviousFocus = FocusManager.GetFocusedElement(XamlRoot) as Control;
        UpdateCommentsSheetLayout();
        CommentsOverlay.Visibility = Visibility.Visible;
        ReaderScroll.IsHitTestVisible = false;
        FloatingDock.IsHitTestVisible = false;
        AnimateCommentsOpen();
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
        ReaderScroll.IsHitTestVisible = true;
        FloatingDock.IsHitTestVisible = true;
        if (wasOpen && _loaded) _commentsPreviousFocus?.Focus(FocusState.Programmatic);
        _commentsPreviousFocus = null;
    }

    private static string BuildTopMetadataText(ReaderContent article)
    {
        var parts = new List<string>();
        if (article.Kind == ZhihuContentKind.Answer && article.VoteupCount > 0)
            parts.Add($"{article.VoteupCount:N0} 人赞同了该回答");
        if (article.CreatedTime > DateTimeOffset.UnixEpoch)
            parts.Add($"发布于 {article.CreatedTime.ToLocalTime():yyyy-MM-dd HH:mm}");
        if (article.UpdatedTime > DateTimeOffset.UnixEpoch &&
            Math.Abs((article.UpdatedTime - article.CreatedTime).TotalSeconds) > 60)
            parts.Add($"编辑于 {article.UpdatedTime.ToLocalTime():yyyy-MM-dd HH:mm}");
        if (!string.IsNullOrWhiteSpace(article.IpInfo))
            parts.Add($"IP 属地 {article.IpInfo}");
        return string.Join(" · ", parts);
    }

    private static ReaderContent FromAnswer(ZhihuAnswerDetail answer) => new(
        answer.Id,
        ZhihuContentKind.Answer,
        answer.QuestionId,
        answer.QuestionTitle,
        answer.Author,
        answer.Document,
        answer.VoteupCount,
        answer.CommentCount,
        answer.CreatedTime,
        answer.UpdatedTime,
        answer.UserVote,
        answer.IpInfo,
        answer.IsThanked);

    private static ReaderContent FromArticle(ZhihuArticleDetail article) => new(
        article.Id,
        ZhihuContentKind.Article,
        "",
        article.Title,
        article.Author,
        article.Document,
        article.VoteupCount,
        article.CommentCount,
        article.CreatedTime,
        article.UpdatedTime,
        ZhihuVoteType.Neutral,
        article.IpInfo,
        article.IsLiked);

    private static ZhihuFeedItem ToBookmarkItem(ReaderContent article) => new(
        article.Id,
        article.Kind,
        article.Title,
        article.Author.Headline,
        "",
        article.QuestionId,
        article.Id,
        article.Author,
        article.VoteupCount,
        article.CommentCount,
        0,
        article.CreatedTime,
        article.UpdatedTime,
        UserVote: article.UserVote);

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
            App.Current.MainWindow?.ShowNotice("已复制到剪贴板", url);
        }
        catch (Exception ex) { App.Current.MainWindow?.ShowNotice("复制失败", ex.Message); }
    }

    private async void ReaderScroll_ViewChanged(object sender, ScrollViewerViewChangedEventArgs args)
    {
        UpdateActiveEntryAndDockAuthorOnScroll();
        if (_request.Kind != ZhihuContentKind.Article &&
            !_answersLoading && !_answersIsEnd &&
            ReaderScroll.ScrollableHeight > 0 &&
            ReaderScroll.VerticalOffset >= ReaderScroll.ScrollableHeight - 650)
        {
            await LoadMoreStreamAnswersAsync();
        }
    }

    private async void SortBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_suppressSortSelection || !_loaded || string.IsNullOrWhiteSpace(_questionId)) return;
        var nextSort = sender.SelectedItem?.Tag as string ?? "default";
        if (string.Equals(nextSort, _sortBy, StringComparison.Ordinal)) return;
        _sortBy = nextSort;
        await ReloadStreamForSortAsync();
    }

    private async void FollowQuestion_Click(object sender, RoutedEventArgs args)
    {
        if (string.IsNullOrWhiteSpace(_questionId)) return;
        var next = !_isFollowingQuestion;
        FollowQuestionButton.IsEnabled = false;
        try
        {
            if (!await _client.Content.SetFollowQuestionAsync(_questionId, next))
                throw new InvalidOperationException("知乎未接受关注问题操作，请稍后重试。");
            _isFollowingQuestion = next;
            UpdateQuestionActionButtons();
        }
        catch (Exception ex) { ShowError("关注问题失败", ex); }
        finally { FollowQuestionButton.IsEnabled = true; }
    }

    private async void GoodQuestion_Click(object sender, RoutedEventArgs args)
    {
        if (string.IsNullOrWhiteSpace(_questionId)) return;
        var next = !_isGoodQuestion;
        GoodQuestionButton.IsEnabled = false;
        try
        {
            if (!await _client.Content.VoteGoodQuestionAsync(_questionId, next))
                throw new InvalidOperationException("知乎未接受好问题操作，请稍后重试。");
            _isGoodQuestion = next;
            UpdateQuestionActionButtons();
        }
        catch (Exception ex) { ShowError("操作失败", ex); }
        finally { GoodQuestionButton.IsEnabled = true; }
    }

    private async void QuestionComments_Click(object sender, RoutedEventArgs args)
    {
        if (string.IsNullOrWhiteSpace(_questionId)) return;
        await ShowCommentsAsync(ZhihuContentKind.Question, _questionId, _questionDetail?.CommentCount ?? 0);
    }

    private void QuestionShare_Click(object sender, RoutedEventArgs args)
    {
        if (string.IsNullOrWhiteSpace(_questionId)) return;
        var url = $"https://www.zhihu.com/question/{_questionId}";
        var title = _questionDetail?.Title ?? QuestionTitleText.Text;
        ShowShareMenu(QuestionShareButton, title, url);
    }

    private void DockShare_Click(object sender, RoutedEventArgs args)
    {
        if (_activeEntry?.Content is not { } article) return;
        var url = GetCanonicalUrl(article.Kind, article.Id, _questionId);
        ShowShareMenu(DockShareButton, article.Title, url);
    }

    private static void ShowShareMenu(FrameworkElement target, string title, string url)
    {
        var flyout = new MenuFlyout();
        var copyUrl = new MenuFlyoutItem { Text = "复制链接", Icon = new FluentSymbolIcon { Symbol = FluentSymbol.Copy } };
        copyUrl.Click += (_, _) => CopyLink(url);
        var copyBoth = new MenuFlyoutItem { Text = "复制标题与链接", Icon = new FluentSymbolIcon { Symbol = FluentSymbol.DocumentText } };
        copyBoth.Click += (_, _) => CopyLink($"{title} - 知乎\n{url}");
        var openBrowser = new MenuFlyoutItem { Text = "在浏览器中打开", Icon = new FluentSymbolIcon { Symbol = FluentSymbol.Open } };
        openBrowser.Click += async (_, _) => await OpenInBrowserAsync(url);
        flyout.Items.Add(copyUrl);
        flyout.Items.Add(copyBoth);
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(openBrowser);
        flyout.ShowAt(target);
    }

    private void DockAuthor_Click(object sender, RoutedEventArgs args)
    {
        if (_activeEntry is null) return;
        CancelAuthorHover();
        var placement = DockPanel.Orientation == Orientation.Vertical ? FlyoutPlacementMode.Left : FlyoutPlacementMode.Top;
        ShowAuthorCardFlyout(DockAuthorButton, _activeEntry, placement);
    }

    private void DockAuthor_PointerEntered(object sender, PointerRoutedEventArgs args)
    {
        if (_activeEntry is null) return;
        var placement = DockPanel.Orientation == Orientation.Vertical ? FlyoutPlacementMode.Left : FlyoutPlacementMode.Top;
        ScheduleAuthorHover(DockAuthorButton, _activeEntry, placement);
    }

    private void DockAuthor_PointerExited(object sender, PointerRoutedEventArgs args) => CancelAuthorHover();

    private void OpenQuestionPage_Click(object sender, RoutedEventArgs args)
    {
        if (string.IsNullOrWhiteSpace(_questionId)) return;
        var title = _questionDetail?.Title ?? _activeEntry?.Content.Title ?? _request.InitialTitle;
        App.Current.MainWindow?.NavigateToQuestion(new QuestionNavigationRequest(_questionId, title));
    }

    private void ToggleQuestionDetail_Click(object sender, RoutedEventArgs args)
    {
        _questionDetailExpanded = !_questionDetailExpanded;
        UpdateQuestionHeaderState();
    }

    private void DockMore_Click(object sender, RoutedEventArgs args)
    {
        if (_activeEntry is null) return;
        var flyout = BuildCardContextFlyout(_activeEntry);
        if (flyout.Items.Count > 0) flyout.ShowAt(DockMoreButton);
    }

    private void ReaderRoot_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (!_loaded) return;
        UpdatePaperAndDockLayout();
        UpdateActiveEntryAndDockAuthorOnScroll();
        if (CommentsOverlay.Visibility == Visibility.Visible) UpdateCommentsSheetLayout();
    }

    private void ReaderRoot_KeyDown(object sender, KeyRoutedEventArgs args)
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

    private async void Upvote_Click(object sender, RoutedEventArgs args) => await VoteAsync(ZhihuVoteType.Up);
    private async void Downvote_Click(object sender, RoutedEventArgs args) => await VoteAsync(ZhihuVoteType.Down);
    private async void Heart_Click(object sender, RoutedEventArgs args) => await ThankActiveAsync();
    private async void Comments_Click(object sender, RoutedEventArgs args)
    {
        if (_activeEntry?.Content is { } article)
            await ShowCommentsAsync(article.Kind, article.Id, article.CommentCount);
    }
    private void Bookmark_Click(object sender, RoutedEventArgs args) => BookmarkActive();
    private async void RetryArticle_Click(object sender, RoutedEventArgs args) => await LoadInitialAsync(forceRefresh: true);
    private void ReaderSignIn_Click(object sender, RoutedEventArgs args) =>
        App.Current.SwitchToStartup(clearWebCookies: true, notice: "会话需要重新验证，请重新登录。");
    private void ReaderNotice_Closed(InfoBar sender, InfoBarClosedEventArgs args) =>
        ReaderNoticeHost.Visibility = Visibility.Collapsed;

    private static bool RequiresSignIn(ZhihuApiException error) =>
        error.Kind is ZhihuErrorKind.Unauthorized or ZhihuErrorKind.RiskControlChallenge ||
        error.ZhihuErrorCode == 40352;

    private void ShowError(string title, Exception error)
    {
        ShowError(title, error.Message);
        if (error is ZhihuApiException apiError && RequiresSignIn(apiError))
        {
            ReaderNotice.Title = "会话需要重新验证";
            ReaderSignInButton.Visibility = Visibility.Visible;
        }
    }

    private void ShowError(string title, string message)
    {
        ReaderSignInButton.Visibility = Visibility.Collapsed;
        ReaderRecoveryActions.Visibility = Visibility.Visible;
        ReaderNotice.Severity = InfoBarSeverity.Warning;
        ReaderNotice.Title = title;
        ReaderNotice.Message = message;
        ReaderNotice.IsOpen = true;
        ReaderNoticeHost.Visibility = Visibility.Visible;
    }

    private void HideNotice()
    {
        ReaderNotice.IsOpen = false;
        ReaderSignInButton.Visibility = Visibility.Collapsed;
        ReaderRecoveryActions.Visibility = Visibility.Collapsed;
        ReaderNoticeHost.Visibility = Visibility.Collapsed;
    }

    private static Style ResourceStyle(string key) => (Style)Application.Current.Resources[key];
    private static Brush ResourceBrush(string key) => (Brush)Application.Current.Resources[key];
    private static string FormatCompactCount(int count) => count >= 10000 ? $"{count / 10000d:0.#}万" : Math.Max(0, count).ToString("N0");
}
