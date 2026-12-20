using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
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
    private enum LayoutTier { Narrow, MediumTwoCol, WideThreeCol }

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
        bool IsThanked = false,
        IReadOnlyList<ZhihuSegmentInfo>? SegmentInfos = null);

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
    private readonly LocalHistoryService _history;
    private readonly PinnedItemsService _pinnedItems;
    private readonly NativeZhihuDocumentRenderer _renderer;
    private readonly List<StreamCardEntry> _streamEntries = [];
    private readonly HashSet<string> _renderedAnswerIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _followedAuthors = new(StringComparer.Ordinal);
    private readonly Dictionary<(string TargetId, string Pid, int Start, int End), IReadOnlyList<string>> _resolvedSegmentIds = [];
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
    private bool _inlineCommentsCollapsed;
    private bool _inlineCommentsShowingQuestion;
    private (ZhihuContentKind Kind, string Id)? _inlineCommentsLoadedTarget;
    private LayoutTier _layoutTier = LayoutTier.Narrow;
    private bool _loaded;
    private bool _pendingLoad;
    private Storyboard? _commentsStoryboard;
    private Storyboard? _sideAuthorStoryboard;
    private Storyboard? _dockAuthorStoryboard;
    private Control? _commentsPreviousFocus;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _authorHoverTimer;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _inlineCommentsSyncTimer;
    private ReaderContent? _pendingInlineCommentsContent;
    private FrameworkElement? _authorHoverAnchor;
    private StreamCardEntry? _authorHoverEntry;
    private Flyout? _openAuthorFlyout;
    private long _lastScrollTrackTick;
    private bool _scrollTrackQueued;
    private (long Timestamp, double Target)? _sidebarWheelScroll;

    private bool HasQuestionContext => !string.IsNullOrWhiteSpace(_questionId) && _request.Kind != ZhihuContentKind.Article;
    private bool CanUseInlineCommentsSidebar => ComputeFreeSideWidth(ActualWidth) >= 356;

    private double ComputeFreeSideWidth(double width)
    {
        if (width <= 0) width = 1280;
        var horizontalPad = width < 700 ? 14.0 : 20.0;
        var targetCenterWidth = Math.Clamp(Math.Max(940, _settings.Current.ReadingWidth), 680, 1020);
        var effectiveCenterWidth = Math.Min(targetCenterWidth, Math.Max(320, width - horizontalPad * 2));
        return Math.Max(0, (width - effectiveCenterWidth) / 2.0);
    }

    public ReaderPage()
    {
        InitializeComponent();
        _client = App.Services.GetRequiredService<IZhihuClient>();
        _settings = App.Services.GetRequiredService<AppSettingsService>();
        _bookmarks = App.Services.GetRequiredService<LocalBookmarkService>();
        _history = App.Services.GetRequiredService<LocalHistoryService>();
        _pinnedItems = App.Services.GetRequiredService<PinnedItemsService>();
        _renderer = App.Services.GetRequiredService<NativeZhihuDocumentRenderer>();
        var questionPinFlyout = BuildPinFlyout(GetQuestionPinnedItem, "固定问题", "取消固定问题", "ReaderQuestion_TogglePin");
        QuestionContextHeader.ContextFlyout = questionPinFlyout;
        QuestionShareButton.ContextFlyout = questionPinFlyout;
        var authorPinFlyout = BuildPinFlyout(
            () => GetAuthorPinnedItem(_activeEntry?.Content.Author),
            "固定作者", "取消固定作者", "ReaderSideAuthor_TogglePin");
        ActiveAuthorCard.ContextFlyout = authorPinFlyout;
        SideAuthorProfileButton.ContextFlyout = authorPinFlyout;
        CommentsPane.CloseRequested += (_, _) => CloseComments();
        InlineCommentsPane.CloseRequested += (_, _) => CollapseInlineCommentsSidebar();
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
        CancelInlineCommentsSync();
        InlineCommentsPane.Cancel();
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
        if (!InlineCommentsShadow.Receivers.Contains(ReaderScroll))
            InlineCommentsShadow.Receivers.Add(ReaderScroll);
        if (!CommentsSheetShadow.Receivers.Contains(CommentsScrim))
            CommentsSheetShadow.Receivers.Add(CommentsScrim);
        UpdateResponsiveLayout();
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
        CancelInlineCommentsSync();
        InlineCommentsPane.Cancel();
        CancelPending();
        CloseComments();
    }

    private void OnSettingsChanged(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(() =>
    {
        if (!_loaded) return;
        UpdateResponsiveLayout();
        foreach (var entry in _streamEntries)
            RenderContentDocument(entry.BodyHost, entry.Content);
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
        ResetInlineComments();
        HideNotice();
        ResetDockAuthorImmediate();
        _activeEntry = null;
        _questionDetail = null;
        _questionDetailExpanded = false;
        _isFollowingQuestion = false;
        _isGoodQuestion = false;
        _streamEntries.Clear();
        _renderedAnswerIds.Clear();
        _resolvedSegmentIds.Clear();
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
        QuestionDetailClip.MaxHeight = 160;
        UpdateQuestionDetailClip(QuestionDetailClip);
        QuestionStatsText.Visibility = Visibility.Collapsed;
        AnswerStreamHeader.Visibility = Visibility.Collapsed;
        ActiveAuthorCard.Visibility = Visibility.Collapsed;
        AllAnswersLabel.Text = "全部回答";
        ErrorPlaceholder.Visibility = Visibility.Collapsed;
        FloatingDock.Visibility = Visibility.Collapsed;
        UpdateQuestionActionButtons();

        if (!string.IsNullOrWhiteSpace(_request.InitialTitle) && HasQuestionContext)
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

            QuestionContextHeader.Visibility = HasQuestionContext ? Visibility.Visible : Visibility.Collapsed;
            QuestionTitleText.Text = first.QuestionTitle;

            var firstContent = FromAnswer(first);
            AppendStreamContent(firstContent, token);
            RecordHistory(firstContent);
            for (var i = 0; i < preloaded.Count; i++)
            {
                if (i == startIndex) continue;
                AppendStreamContent(FromAnswer(preloaded[i]), token);
            }

            SetActiveEntry(_streamEntries.FirstOrDefault(), immediateCommentsSync: true);
            UpdateQuestionHeaderState();
            FloatingDock.Visibility = _activeEntry is not null ? Visibility.Visible : Visibility.Collapsed;
            UpdateResponsiveLayout();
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
                    var articleContent = FromArticle(article);
                    AppendStreamContent(articleContent, token);
                    RecordHistory(articleContent);
                    SetActiveEntry(_streamEntries.FirstOrDefault(), immediateCommentsSync: true);
                    break;

                case ZhihuContentKind.Answer:
                    var answer = await _client.Content.GetAnswerAsync(_request.TargetId, token);
                    token.ThrowIfCancellationRequested();
                    _questionId = string.IsNullOrWhiteSpace(answer.QuestionId) ? (_request.QuestionId ?? "") : answer.QuestionId;
                    _answersTotalCount = Math.Max(1, answer.QuestionAnswerCount);
                    _answersIsEnd = string.IsNullOrWhiteSpace(_questionId);

                    if (HasQuestionContext)
                    {
                        QuestionContextHeader.Visibility = Visibility.Visible;
                        QuestionTitleText.Text = string.IsNullOrWhiteSpace(answer.QuestionTitle)
                            ? (_request.InitialTitle ?? "")
                            : answer.QuestionTitle;
                    }
                    var answerContent = FromAnswer(answer);
                    AppendStreamContent(answerContent, token);
                    RecordHistory(answerContent);
                    SetActiveEntry(_streamEntries.FirstOrDefault(), immediateCommentsSync: true);
                    UpdateQuestionHeaderState();
                    if (!string.IsNullOrWhiteSpace(_questionId))
                        _ = LoadQuestionContextAsync(_questionId, token);
                    break;

                case ZhihuContentKind.Question:
                    _questionId = string.IsNullOrWhiteSpace(_request.QuestionId) ? _request.TargetId : _request.QuestionId;
                    QuestionContextHeader.Visibility = Visibility.Visible;
                    await LoadQuestionContextAsync(_questionId, token);
                    token.ThrowIfCancellationRequested();
                    if (_streamEntries.FirstOrDefault() is { } firstEntry)
                    {
                        RecordHistory(firstEntry.Content);
                        SetActiveEntry(firstEntry, immediateCommentsSync: true);
                    }
                    break;

                default:
                    throw new InvalidOperationException("当前内容类型暂不支持在阅读页打开，请通过浏览器查看。");
            }

            if (_streamEntries.Count > 0)
            {
                FloatingDock.Visibility = Visibility.Visible;
                UpdateDockState();
                UpdateResponsiveLayout();
                ReaderScroll.ChangeView(null, 0, null, disableAnimation: true);
                var loadedTitle = _streamEntries[0].Content.Title;
                if (!string.IsNullOrWhiteSpace(loadedTitle))
                    AccessibilityAnnouncer.Announce(ReaderRoot, $"已加载正文：{loadedTitle}", "ZhihuFluent.ReaderLoaded");
            }
            else
            {
                ErrorPlaceholderText.Text = "暂时没有可阅读的内容。";
                ErrorPlaceholder.Visibility = Visibility.Visible;
                UpdateResponsiveLayout();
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
        ResetInlineComments();
        ResetDockAuthorImmediate();
        _streamEntries.Clear();
        _renderedAnswerIds.Clear();
        _resolvedSegmentIds.Clear();
        AnswerStreamHost.Children.Clear();
        _activeEntry = null;
        _answersOffset = 0;
        _answersIsEnd = false;
        _answersLoading = true;
        ActiveAuthorCard.Visibility = Visibility.Collapsed;
        ErrorPlaceholder.Visibility = Visibility.Collapsed;
        ReaderBusy.IsActive = true;
        ReaderBusy.Visibility = Visibility.Visible;
        try
        {
            var page = await _client.Content.GetQuestionAnswersAsync(_questionId, offset: 0, limit: 10, sortBy: _sortBy, cancellationToken: token);
            token.ThrowIfCancellationRequested();
            AppendAnswerPage(page, token);
            SetActiveEntry(_streamEntries.FirstOrDefault(), immediateCommentsSync: true);
            FloatingDock.Visibility = _activeEntry is not null ? Visibility.Visible : Visibility.Collapsed;
            UpdateQuestionHeaderState();
            UpdateResponsiveLayout();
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
                SetActiveEntry(_streamEntries[0], immediateCommentsSync: true);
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
                UpdateResponsiveLayout();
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
        if (!string.IsNullOrWhiteSpace(content.Id))
        {
            var dedupeKey = $"{content.Kind}:{content.Id}";
            if (!_renderedAnswerIds.Add(dedupeKey)) return;
        }

        var compactPaper = ActualWidth > 0 && ActualWidth < 700;
        var bodyStack = new StackPanel { Spacing = 14 };

        if (content.Kind == ZhihuContentKind.Article && !string.IsNullOrWhiteSpace(content.Title))
        {
            var articleTitle = new TextBlock
            {
                Text = content.Title,
                FontSize = 24,
                FontWeight = FontWeights.Bold,
                LineHeight = 34,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            };
            AutomationProperties.SetAutomationId(articleTitle, "ArticleTitleText");
            AutomationProperties.SetHeadingLevel(articleTitle, AutomationHeadingLevel.Level1);
            bodyStack.Children.Add(articleTitle);
        }

        // Author bar (40x40 avatar + name + headline + Fluent follow button)
        var authorBar = new Grid { ColumnSpacing = 12 };
        authorBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        authorBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var displayAuthorName = string.IsNullOrWhiteSpace(content.Author.Name) ? "知乎用户" : content.Author.Name;
        var avatar = new PersonPicture
        {
            Width = 40,
            Height = 40,
            DisplayName = displayAuthorName,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetAccessibilityView(avatar, AccessibilityView.Raw);
        var authorTextStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var authorNameBlock = new TextBlock
        {
            Text = displayAuthorName,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        AutomationProperties.SetHeadingLevel(authorNameBlock, AutomationHeadingLevel.Level3);
        authorTextStack.Children.Add(authorNameBlock);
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
            CornerRadius = new CornerRadius(4),
            HorizontalAlignment = HorizontalAlignment.Left,
            HorizontalContentAlignment = HorizontalAlignment.Left
        };
        AutomationProperties.SetName(authorTrigger, $"查看作者 {displayAuthorName} 信息");
        authorBar.Children.Add(authorTrigger);

        var hasToken = !string.IsNullOrWhiteSpace(content.Author.UrlToken);
        var followButton = new Button
        {
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = hasToken,
            Visibility = hasToken ? Visibility.Visible : Visibility.Collapsed
        };
        ApplyFollowButtonStyle(followButton, _followedAuthors.Contains(content.Author.UrlToken), displayAuthorName);
        Grid.SetColumn(followButton, 1);
        authorBar.Children.Add(followButton);
        bodyStack.Children.Add(authorBar);

        // Top vote count line ONLY ("N 人赞同了该回答")
        var topMetaText = new TextBlock
        {
            Text = BuildTopVoteMetaText(content),
            Style = ResourceStyle("FeedMetadataTextStyle"),
            FontSize = 12,
            Margin = new Thickness(2, -4, 0, 0)
        };
        topMetaText.Visibility = string.IsNullOrWhiteSpace(topMetaText.Text) ? Visibility.Collapsed : Visibility.Visible;
        bodyStack.Children.Add(topMetaText);

        // Crisp hairline divider
        var divider = new Border
        {
            Height = 1,
            Background = ResourceBrush("DividerStrokeColorDefaultBrush")
        };
        AutomationProperties.SetAccessibilityView(divider, AccessibilityView.Raw);
        bodyStack.Children.Add(divider);

        // Native body document (with interactive segment highlights & 划线评论 pills)
        var documentHost = new StackPanel { Spacing = 16 };
        RenderContentDocument(documentHost, content);
        bodyStack.Children.Add(documentHost);

        // Calm bottom publish time & IP location footer ONLY (no duplicate vote/action bar!)
        var bottomMeta = BuildBottomPublishMetaText(content);
        if (!string.IsNullOrWhiteSpace(bottomMeta))
        {
            bodyStack.Children.Add(new TextBlock
            {
                Text = bottomMeta,
                Style = ResourceStyle("FeedMetadataTextStyle"),
                FontSize = 12,
                Margin = new Thickness(0, 10, 0, 0)
            });
        }

        var card = new Border
        {
            Style = ResourceStyle("FluentCardStyle"),
            Padding = compactPaper ? new Thickness(20, 20, 20, 22) : new Thickness(28, 24, 28, 26),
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
                {
                    SideAuthorAvatar.ProfilePicture = image;
                    DockAuthorAvatar.ProfilePicture = image;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { }
    }

    private void RecordHistory(ReaderContent content)
    {
        if (string.IsNullOrWhiteSpace(content.Id)) return;
        try
        {
            _history.Record(ToBookmarkItem(content));
        }
        catch
        {
            // Best-effort local reading history recording.
        }
    }

    private void SetActiveEntry(StreamCardEntry? entry, bool immediateCommentsSync = false)
    {
        if (ReferenceEquals(_activeEntry, entry)) return;
        var hadPrevious = _activeEntry is not null;
        _activeEntry = entry;
        _inlineCommentsShowingQuestion = false;
        SyncDockAuthorContent();
        UpdateSideAuthorCard(entry, animate: hadPrevious && _layoutTier == LayoutTier.WideThreeCol);
        if (entry is null)
            ResetInlineComments();
        else if (CanUseInlineCommentsSidebar && !_inlineCommentsCollapsed)
            ScheduleInlineCommentsSync(entry.Content, immediate: immediateCommentsSync);
        UpdateDockState();
    }

    private void SyncDockAuthorContent()
    {
        if (_activeEntry is null) return;
        var author = _activeEntry.Content.Author;
        var name = string.IsNullOrWhiteSpace(author.Name) ? "知乎用户" : author.Name;
        DockAuthorAvatar.DisplayName = name;
        DockAuthorAvatar.ProfilePicture = _activeEntry.AuthorAvatarImage;
        ToolTipService.SetToolTip(DockAuthorButton, name);
        AutomationProperties.SetName(DockAuthorButton, $"查看当前回答作者 {name}");
    }

    private void UpdateSideAuthorCard(StreamCardEntry? entry, bool animate)
    {
        if (entry is null)
        {
            ActiveAuthorCard.Visibility = Visibility.Collapsed;
            return;
        }
        var author = entry.Content.Author;
        var displayName = string.IsNullOrWhiteSpace(author.Name) ? "知乎用户" : author.Name;
        SideAuthorAvatar.DisplayName = displayName;
        SideAuthorAvatar.ProfilePicture = entry.AuthorAvatarImage;
        SideAuthorName.Text = displayName;
        SideAuthorHeadline.Text = string.IsNullOrWhiteSpace(author.Headline) ? "知乎答主" : author.Headline;
        SideAuthorAnswersText.Text = FormatCompactCount(author.AnswerCount);
        SideAuthorArticlesText.Text = FormatCompactCount(author.ArticlesCount);
        SideAuthorFollowersText.Text = FormatCompactCount(author.FollowerCount);

        var hasToken = !string.IsNullOrWhiteSpace(author.UrlToken);
        SideAuthorFollowButton.IsEnabled = hasToken;
        SideAuthorProfileButton.IsEnabled = hasToken;
        ApplyFollowButtonStyle(SideAuthorFollowButton, hasToken && _followedAuthors.Contains(author.UrlToken), displayName);
        AutomationProperties.SetName(SideAuthorProfileButton, $"查看 {displayName} 的主页");
        ActiveAuthorCard.Visibility = _layoutTier == LayoutTier.WideThreeCol ? Visibility.Visible : Visibility.Collapsed;

        if (animate && ActiveAuthorCard.Visibility == Visibility.Visible)
        {
            _sideAuthorStoryboard?.Stop();
            var fade = new DoubleAnimation
            {
                From = 0.45,
                To = 1.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(180)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(fade, ActiveAuthorCard);
            Storyboard.SetTargetProperty(fade, "Opacity");
            _sideAuthorStoryboard = new Storyboard();
            _sideAuthorStoryboard.Children.Add(fade);
            _sideAuthorStoryboard.Begin();
        }
        else
        {
            ActiveAuthorCard.Opacity = 1;
        }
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
            if (!entry.Card.IsLoaded || entry.Card.Visibility != Visibility.Visible || entry.Card.ActualHeight <= 0) continue;
            double top;
            try
            {
                top = entry.Card.TransformToVisual(ReaderScroll).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
            }
            catch
            {
                continue;
            }
            if (!double.IsFinite(top)) continue;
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
            SetActiveEntry(best, immediateCommentsSync: false);

        if (_activeEntry is not null && _activeEntry.AuthorBar.IsLoaded && _activeEntry.AuthorBar.ActualHeight > 0)
        {
            var leftAuthorVisible = LeftSidebarScroll.Visibility == Visibility.Visible
                && ActiveAuthorCard.Visibility == Visibility.Visible;
            if (leftAuthorVisible)
            {
                if (_dockAuthorVisible || DockAuthorHost.Visibility == Visibility.Visible)
                    ResetDockAuthorImmediate();
            }
            else
            {
                try
                {
                    var authorBottom = _activeEntry.AuthorBar
                        .TransformToVisual(ReaderScroll)
                        .TransformPoint(new Windows.Foundation.Point(0, _activeEntry.AuthorBar.ActualHeight)).Y;
                    if (double.IsFinite(authorBottom))
                    {
                        var shouldShow = authorBottom < 4;
                        if (shouldShow != _dockAuthorVisible)
                            AnimateDockAuthor(shouldShow);
                    }
                }
                catch
                {
                    // Ignore transient transform race during layout/unload.
                }
            }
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

    private void UpdateResponsiveLayout()
    {
        var width = ActualWidth;
        if (width <= 0) width = 1280;

        var hasQuestion = HasQuestionContext;

        // Generous dead-center reading column — ALWAYS mathematically locked at viewport center,
        // NEVER shifted or narrowed when left sidebar opens or collapses!
        var compactPaper = width < 700;
        var horizontalPad = compactPaper ? 14.0 : 20.0;
        var targetCenterWidth = Math.Clamp(Math.Max(940, _settings.Current.ReadingWidth), 680, 1020);
        var effectiveCenterWidth = Math.Min(targetCenterWidth, Math.Max(320, width - horizontalPad * 2));
        var freeSide = Math.Max(0, (width - effectiveCenterWidth) / 2.0);

        // Left pinned sidebar only appears when there is genuine zero-overlap space on the left
        var showLeftSidebar = hasQuestion && freeSide >= 336;
        // Far-right pinned normal comments sidebar ONLY when there is genuine non-overlapping space on the right!
        // On smaller windows without dedicated right space, right sidebar collapses cleanly and comments open as a floating modal.
        var canShowInlineComments = freeSide >= 356;
        var hasInlineCommentsContent = _activeEntry is not null || (_inlineCommentsShowingQuestion && !string.IsNullOrWhiteSpace(_questionId));
        var showInlineComments = canShowInlineComments && !_inlineCommentsCollapsed && hasInlineCommentsContent;
        var inlineCommentsWidth = freeSide >= 380 ? 352.0 : freeSide >= 364 ? 344.0 : 336.0;
        var verticalDock = width >= 960;

        var nextTier = showLeftSidebar
            ? LayoutTier.WideThreeCol
            : width >= 960
                ? LayoutTier.MediumTwoCol
                : LayoutTier.Narrow;
        var tierChanged = nextTier != _layoutTier;
        _layoutTier = nextTier;

        // Dead-center Reading Waterfall (strictly symmetric padding so it NEVER moves off-center)
        PaperColumn.MaxWidth = targetCenterWidth;
        PaperOuterHost.Padding = new Thickness(
            horizontalPad,
            14,
            horizontalPad,
            verticalDock ? 56 : 96);

        // Far-Left Pinned Sidebar (independent layer, 320px wide, zero shift to center)
        LeftSidebarScroll.Width = freeSide >= 360 ? 336 : 316;
        LeftSidebarScroll.Visibility = showLeftSidebar ? Visibility.Visible : Visibility.Collapsed;
        ActiveAuthorCard.Visibility = showLeftSidebar && _activeEntry is not null ? Visibility.Visible : Visibility.Collapsed;

        // Far-Right Pinned Normal Comments Sidebar (independent layer, 336-352px wide, zero shift to center)
        var wasInlineCommentsVisible = InlineCommentsHost.Visibility == Visibility.Visible;
        InlineCommentsHost.Width = inlineCommentsWidth;
        InlineCommentsHost.Visibility = showInlineComments ? Visibility.Visible : Visibility.Collapsed;
        if (!showInlineComments)
        {
            CancelInlineCommentsSync();
        }
        else if (!wasInlineCommentsVisible)
        {
            if (_inlineCommentsShowingQuestion && !string.IsNullOrWhiteSpace(_questionId))
            {
                if (!IsInlineCommentsDisplaying(ZhihuContentKind.Question, _questionId))
                    _ = EnsureInlineQuestionCommentsLoadedAsync();
            }
            else if (_activeEntry is not null && !IsInlineCommentsDisplaying(_activeEntry.Content.Kind, _activeEntry.Content.Id))
            {
                ScheduleInlineCommentsSync(_activeEntry.Content, immediate: true);
            }
        }

        // Dynamic Author Deduplication: hide dock author avatar whenever left Author Card is already shown
        if (showLeftSidebar && _activeEntry is not null && (_dockAuthorVisible || DockAuthorHost.Visibility == Visibility.Visible))
            ResetDockAuthorImmediate();

        // Reparent QuestionContextHeader cleanly without duplicating controls
        MoveQuestionHeaderTo(showLeftSidebar ? LeftSidebarQuestionHost : InlineQuestionHost);
        ApplyQuestionHeaderLayout(inSidebar: showLeftSidebar, compact: compactPaper);

        // Windows 11 Fluent FloatingDock (hugs right edge of dead-center reading column, never collides with right sidebar)
        if (verticalDock)
        {
            const double dockWidth = 58;
            var dockLeft = Math.Round((width + effectiveCenterWidth) / 2.0 + 12);
            var rightEdgeLimit = showInlineComments ? (width - inlineCommentsWidth - 28) : (width - 16);

            if (dockLeft + dockWidth <= rightEdgeLimit)
            {
                FloatingDock.HorizontalAlignment = HorizontalAlignment.Left;
                FloatingDock.Margin = new Thickness(dockLeft, 0, 0, 0);
            }
            else if (showInlineComments)
            {
                FloatingDock.HorizontalAlignment = HorizontalAlignment.Right;
                FloatingDock.Margin = new Thickness(0, 0, inlineCommentsWidth + 24, 0);
            }
            else
            {
                FloatingDock.HorizontalAlignment = HorizontalAlignment.Right;
                FloatingDock.Margin = new Thickness(0, 0, 12, 0);
            }

            FloatingDock.VerticalAlignment = VerticalAlignment.Center;
            FloatingDock.Padding = new Thickness(4, 6, 4, 6);
            FloatingDock.CornerRadius = new CornerRadius(8);
            FloatingDock.Translation = new System.Numerics.Vector3(0, 0, 16);
            DockPanel.Orientation = Orientation.Vertical;
            DockPanel.Spacing = 2;
            DockAuthorHost.Orientation = Orientation.Vertical;
            DockDownvoteButton.Width = 42;
            DockDownvoteButton.Height = 28;
            SetDividerOrientation(DockAuthorDivider, vertical: false);
            SetDividerOrientation(DockDivider1, vertical: false);
            SetDividerOrientation(DockDividerMore, vertical: false);
        }
        else
        {
            FloatingDock.HorizontalAlignment = HorizontalAlignment.Center;
            FloatingDock.VerticalAlignment = VerticalAlignment.Bottom;
            FloatingDock.Margin = new Thickness(16, 0, 16, 18);
            FloatingDock.Padding = new Thickness(6, 4, 6, 4);
            FloatingDock.CornerRadius = new CornerRadius(8);
            FloatingDock.Translation = new System.Numerics.Vector3(0, 0, 20);
            DockPanel.Orientation = Orientation.Horizontal;
            DockPanel.Spacing = 2;
            DockAuthorHost.Orientation = Orientation.Horizontal;
            DockDownvoteButton.Width = 34;
            DockDownvoteButton.Height = 34;
            SetDividerOrientation(DockAuthorDivider, vertical: true);
            SetDividerOrientation(DockDivider1, vertical: true);
            SetDividerOrientation(DockDividerMore, vertical: true);
        }

        // Stream header (sort bar for questions + subtle "评论栏" toggle when ActualWidth >= 1120)
        var showCommentsToggle = canShowInlineComments && (_streamEntries.Count > 0 || hasQuestion);
        ToggleCommentsSidebarButton.Visibility = showCommentsToggle ? Visibility.Visible : Visibility.Collapsed;
        if (hasQuestion)
        {
            StreamHeaderTitle.Visibility = Visibility.Visible;
            SortBar.Visibility = Visibility.Visible;
            AnswerStreamHeader.Visibility = _streamEntries.Count > 0 || !string.IsNullOrWhiteSpace(_questionId)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
        else
        {
            StreamHeaderTitle.Visibility = Visibility.Collapsed;
            SortBar.Visibility = Visibility.Collapsed;
            AnswerStreamHeader.Visibility = showCommentsToggle ? Visibility.Visible : Visibility.Collapsed;
        }

        UpdateInlineCommentsToggleState();
        UpdateDockState();

        DockShareLabel.Visibility = !verticalDock && width < 560 ? Visibility.Collapsed : Visibility.Visible;

        var cardPad = width < 700 ? new Thickness(20, 20, 20, 22) : new Thickness(28, 24, 28, 26);
        foreach (var entry in _streamEntries)
            entry.Card.Padding = cardPad;

        if (tierChanged)
            RenderQuestionTopicPills();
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
            divider.Margin = new Thickness(6, 4, 6, 4);
        }
    }

    private Panel? _pendingQuestionHost;

    private void MoveQuestionHeaderTo(Panel targetHost)
    {
        if (ReferenceEquals(QuestionContextHeader.Parent, targetHost))
        {
            _pendingQuestionHost = null;
            return;
        }
        // Defer reparenting out of SizeChanged/layout passes so WinUI never hits a mid-layout E_INVALIDARG fast-fail!
        _pendingQuestionHost = targetHost;
        DispatcherQueue?.TryEnqueue(() =>
        {
            try
            {
                if (!_loaded || _pendingQuestionHost is not { } dest) return;
                if (ReferenceEquals(QuestionContextHeader.Parent, dest)) return;
                if (QuestionContextHeader.Parent is Panel oldParent)
                    oldParent.Children.Remove(QuestionContextHeader);
                if (!dest.Children.Contains(QuestionContextHeader))
                    dest.Children.Insert(0, QuestionContextHeader);
            }
            catch
            {
                // Ignore transient detach races during rapid navigation/resize.
            }
        });
    }

    private void ApplyQuestionHeaderLayout(bool inSidebar, bool compact)
    {
        if (inSidebar)
        {
            QuestionContextHeader.Padding = new Thickness(22, 20, 22, 20);
            QuestionTitleText.FontSize = 20;
            QuestionTitleText.LineHeight = 29;
            QuestionActionsLayout.MaxWidth = double.PositiveInfinity;
            QuestionActionsLayout.HorizontalAlignment = HorizontalAlignment.Stretch;
        }
        else
        {
            QuestionContextHeader.Padding = compact ? new Thickness(18, 16, 18, 16) : new Thickness(24, 20, 24, 20);
            QuestionTitleText.FontSize = compact ? 20 : 22;
            QuestionTitleText.LineHeight = compact ? 28 : 32;
            QuestionActionsLayout.MaxWidth = compact ? double.PositiveInfinity : 440;
            QuestionActionsLayout.HorizontalAlignment = compact ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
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
            try
            {
                if (_authorHoverAnchor is { IsLoaded: true, XamlRoot: not null, Visibility: Visibility.Visible } a &&
                    _authorHoverEntry is not null && _loaded)
                {
                    ShowAuthorCardFlyout(a, _authorHoverEntry, placement);
                }
            }
            catch
            {
                // Ignore detached element flyout races.
            }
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

        var header = new Grid { ColumnSpacing = 12 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var displayAuthorName = string.IsNullOrWhiteSpace(author.Name) ? "知乎用户" : author.Name;
        var pic = new PersonPicture
        {
            Width = 48,
            Height = 48,
            DisplayName = displayAuthorName,
            ProfilePicture = entry.AuthorAvatarImage,
            VerticalAlignment = VerticalAlignment.Top
        };
        AutomationProperties.SetAccessibilityView(pic, AccessibilityView.Raw);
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

        var statsGrid = new Grid();
        statsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        statsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        statsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        statsGrid.Children.Add(BuildStatColumn("回答", FormatCompactCount(author.AnswerCount), 0));
        statsGrid.Children.Add(BuildStatColumn("文章", FormatCompactCount(author.ArticlesCount), 1));
        statsGrid.Children.Add(BuildStatColumn("关注者", FormatCompactCount(author.FollowerCount), 2));
        root.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(4),
            Background = ResourceBrush("SubtleFillColorSecondaryBrush"),
            Padding = new Thickness(8, 8, 8, 8),
            Child = statsGrid
        });

        var actionRow = new Grid { ColumnSpacing = 8 };
        actionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var hasToken = !string.IsNullOrWhiteSpace(author.UrlToken);
        var flyoutFollow = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsEnabled = hasToken
        };
        ApplyFollowButtonStyle(flyoutFollow, _followedAuthors.Contains(author.UrlToken), displayAuthorName);
        flyoutFollow.Click += async (_, _) =>
        {
            await ToggleFollowAuthorAsync(author.UrlToken);
            ApplyFollowButtonStyle(flyoutFollow, _followedAuthors.Contains(author.UrlToken), displayAuthorName);
        };
        actionRow.Children.Add(flyoutFollow);

        var openProfile = new Button
        {
            Content = "主页",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(12, 6, 12, 6),
            CornerRadius = new CornerRadius(4),
            IsEnabled = hasToken
        };
        AutomationProperties.SetName(openProfile, $"查看 {displayAuthorName} 的主页");
        openProfile.Click += async (_, _) =>
        {
            _openAuthorFlyout?.Hide();
            if (hasToken)
                await OpenInBrowserAsync($"https://www.zhihu.com/people/{author.UrlToken}");
        };
        Grid.SetColumn(openProfile, 1);
        actionRow.Children.Add(openProfile);
        root.Children.Add(actionRow);
        var authorPinFlyout = BuildPinFlyout(
            () => GetAuthorPinnedItem(author),
            "固定作者", "取消固定作者", "ReaderAuthorFlyout_TogglePin");
        root.ContextFlyout = authorPinFlyout;
        openProfile.ContextFlyout = authorPinFlyout;

        var flyout = new Flyout
        {
            Placement = placement,
            LightDismissOverlayMode = LightDismissOverlayMode.Off,
            Content = root
        };
        _openAuthorFlyout = flyout;
        try
        {
            if (anchor.IsLoaded && anchor.XamlRoot is not null && anchor.Visibility == Visibility.Visible)
                flyout.ShowAt(anchor);
        }
        catch
        {
            // Ignore detached element flyout races.
        }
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
            RenderQuestionTopicPills();

            var stats = new List<string>();
            if (q.AnswerCount > 0) stats.Add($"{q.AnswerCount:N0} 回答");
            if (q.FollowerCount > 0) stats.Add($"{FormatCompactCount(q.FollowerCount)} 关注");
            if (q.VisitCount > 0) stats.Add($"{FormatCompactCount(q.VisitCount)} 浏览");
            if (stats.Count > 0)
            {
                QuestionStatsText.Text = string.Join(" · ", stats);
                QuestionStatsText.Visibility = Visibility.Visible;
            }
        }

        var count = Math.Max(_answersTotalCount, _streamEntries.Count);
        AllAnswersLabel.Text = count > 0 ? $"全部 {count:N0} 个回答" : "全部回答";
        AutomationProperties.SetName(AllAnswersButton, count > 0 ? $"查看全部 {count:N0} 个回答" : "查看全部回答");
        if (HasQuestionContext)
            StreamHeaderTitle.Text = count > 0 ? $"全部回答 ({count:N0})" : "全部回答";

        var hasDetail = _questionDetail?.DetailDocument.Blocks.Count > 0;
        if (!hasDetail)
        {
            QuestionDetailBox.Visibility = Visibility.Collapsed;
            QuestionDetailToggleButton.Visibility = Visibility.Collapsed;
            return;
        }

        // Inline description directly visible whenever the question has a description
        QuestionDetailBox.Visibility = Visibility.Visible;
        if (QuestionDetailHost.Children.Count == 0 && _questionDetail is not null)
        {
            QuestionDetailHost.Children.Add(_renderer.Render(_questionDetail.DetailDocument));
        }
        UpdateQuestionDetailExpandState();
    }

    private void UpdateQuestionDetailExpandState()
    {
        QuestionDetailClip.MaxHeight = _questionDetailExpanded ? double.PositiveInfinity : 160;
        UpdateQuestionDetailClip(QuestionDetailClip);
        QuestionDetailToggleLabel.Text = _questionDetailExpanded ? "收起" : "展开全部";
        QuestionDetailToggleIcon.Symbol = _questionDetailExpanded ? FluentSymbol.ChevronUp : FluentSymbol.ChevronDown;
        AutomationProperties.SetName(QuestionDetailToggleButton, _questionDetailExpanded ? "收起问题描述" : "展开问题描述");
        var isTall = QuestionDetailHost.ActualHeight > QuestionDetailClip.MaxHeight;
        QuestionDetailToggleButton.Visibility = isTall || _questionDetailExpanded ? Visibility.Visible : Visibility.Collapsed;
    }

    private void QuestionDetailClip_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (sender is Border clip)
            UpdateQuestionDetailClip(clip);
    }

    private void UpdateQuestionDetailClip(Border clip)
    {
        if (_questionDetailExpanded)
        {
            clip.Clip = null;
            return;
        }

        var width = clip.ActualWidth;
        var height = clip.ActualHeight;
        if (!double.IsFinite(width) || !double.IsFinite(height)) return;

        clip.Clip = new RectangleGeometry
        {
            Rect = new Windows.Foundation.Rect(0, 0, Math.Max(0, width), Math.Max(0, height))
        };
    }

    private void QuestionDetailHost_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (QuestionDetailBox.Visibility == Visibility.Visible)
            UpdateQuestionDetailExpandState();
    }

    private void RenderQuestionTopicPills()
    {
        QuestionTopicPills.Children.Clear();
        var topics = _questionDetail?.Topics;
        if (topics is null || topics.Count == 0)
        {
            QuestionTopicPills.Visibility = Visibility.Collapsed;
            return;
        }

        var maxCharsPerRow = _layoutTier == LayoutTier.WideThreeCol ? 20 : 48;
        StackPanel? currentRow = null;
        var currentLen = 0;

        foreach (var topic in topics.Take(5))
        {
            if (string.IsNullOrWhiteSpace(topic)) continue;
            var weight = topic.Length + 2;
            if (currentRow is null || (currentLen > 0 && currentLen + weight > maxCharsPerRow))
            {
                currentRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                QuestionTopicPills.Children.Add(currentRow);
                currentLen = 0;
            }
            currentRow.Children.Add(new Border
            {
                Background = ResourceBrush("ControlFillColorDefaultBrush"),
                BorderBrush = ResourceBrush("ControlStrokeColorDefaultBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8, 3, 8, 3),
                Child = new TextBlock
                {
                    Text = topic,
                    FontSize = 12,
                    Foreground = ResourceBrush("TextFillColorSecondaryBrush")
                }
            });
            currentLen += weight;
        }
        QuestionTopicPills.Visibility = QuestionTopicPills.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateQuestionActionButtons()
    {
        FollowQuestionLabel.Text = _isFollowingQuestion ? "已关注" : "关注问题";
        FollowQuestionIcon.Symbol = _isFollowingQuestion ? FluentSymbol.Checkmark : FluentSymbol.Add;
        FollowQuestionButton.Style = _isFollowingQuestion
            ? TryResourceStyle("DefaultButtonStyle")
            : TryResourceStyle("AccentButtonStyle");
        FollowQuestionButton.Padding = new Thickness(10, 7, 10, 7);
        FollowQuestionButton.CornerRadius = new CornerRadius(4);
        AutomationProperties.SetName(FollowQuestionButton, _isFollowingQuestion ? "已关注问题" : "关注问题");

        GoodQuestionLabel.Text = _isGoodQuestion ? "已赞" : "好问题";
        GoodQuestionIcon.IconVariant = _isGoodQuestion ? FluentIconVariant.Filled : FluentIconVariant.Regular;
        var goodFg = _isGoodQuestion
            ? ResourceBrush("AccentTextFillColorPrimaryBrush")
            : ResourceBrush("TextFillColorSecondaryBrush");
        GoodQuestionIcon.Foreground = goodFg;
        GoodQuestionLabel.Foreground = goodFg;
        AutomationProperties.SetName(GoodQuestionButton, _isGoodQuestion ? "已赞好问题" : "标记为好问题");

        var commentCount = _questionDetail?.CommentCount ?? 0;
        QuestionCommentsLabel.Text = commentCount > 0 ? $"评论 {FormatCompactCount(commentCount)}" : "评论";
        AutomationProperties.SetName(QuestionCommentsButton, commentCount > 0 ? $"问题评论，{commentCount:N0} 条评论" : "问题评论");
    }

    private void ApplyFollowButtonStyle(Button button, bool isFollowing, string? authorName = null)
    {
        button.Content = isFollowing ? "已关注" : "+ 关注";
        button.Style = isFollowing
            ? TryResourceStyle("DefaultButtonStyle")
            : TryResourceStyle("AccentButtonStyle");
        button.Padding = new Thickness(12, 6, 12, 6);
        button.CornerRadius = new CornerRadius(4);
        var accessible = isFollowing
            ? (string.IsNullOrWhiteSpace(authorName) ? "已关注" : $"已关注 {authorName}")
            : (string.IsNullOrWhiteSpace(authorName) ? "关注作者" : $"关注作者 {authorName}");
        AutomationProperties.SetName(button, accessible);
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
        DockDownvoteButton.Visibility = isAnswer ? Visibility.Visible : Visibility.Collapsed;
        DockUpvoteButton.Background = isUp ? pillBg : transparentBg;
        DockUpvoteIcon.IconVariant = isUp ? FluentIconVariant.Filled : FluentIconVariant.Regular;
        DockUpvoteIcon.Foreground = isUp ? accent : secondary;
        DockUpvoteText.Text = article.VoteupCount > 0 ? FormatCompactCount(article.VoteupCount) : "赞同";
        DockUpvoteText.Foreground = isUp ? accent : secondary;
        AutomationProperties.SetName(
            DockUpvoteButton,
            isUp ? $"已赞同，{article.VoteupCount:N0} 赞同" : $"赞同，{article.VoteupCount:N0} 赞同");

        DockDownvoteButton.Background = isDown ? pillBg : transparentBg;
        DockDownvoteIcon.IconVariant = isDown ? FluentIconVariant.Filled : FluentIconVariant.Regular;
        DockDownvoteIcon.Foreground = isDown ? accent : secondary;
        AutomationProperties.SetName(DockDownvoteButton, isDown ? "已反对" : "反对");

        var inlineCommentsActive = InlineCommentsHost.Visibility == Visibility.Visible && !_inlineCommentsShowingQuestion;
        DockCommentsButton.Background = inlineCommentsActive ? pillBg : transparentBg;
        DockCommentsIcon.IconVariant = inlineCommentsActive ? FluentIconVariant.Filled : FluentIconVariant.Regular;
        DockCommentsIcon.Foreground = inlineCommentsActive ? accent : secondary;
        DockCommentsText.Text = article.CommentCount > 0 ? FormatCompactCount(article.CommentCount) : "评论";
        DockCommentsText.Foreground = inlineCommentsActive ? accent : secondary;
        AutomationProperties.SetName(
            DockCommentsButton,
            inlineCommentsActive ? $"收起评论，{article.CommentCount:N0} 条评论" : $"评论，{article.CommentCount:N0} 条评论");

        DockHeartButton.Visibility = isAnswer ? Visibility.Visible : Visibility.Collapsed;
        DockHeartButton.IsEnabled = isAnswer;
        DockHeartButton.Background = isThanked ? heartPillBg : transparentBg;
        DockHeartIcon.IconVariant = isThanked ? FluentIconVariant.Filled : FluentIconVariant.Regular;
        DockHeartIcon.Foreground = isThanked ? heartFg : secondary;
        DockHeartText.Text = isThanked ? "已喜欢" : "喜欢";
        DockHeartText.Foreground = isThanked ? heartFg : secondary;
        AutomationProperties.SetName(DockHeartButton, isThanked ? "已喜欢" : "喜欢");

        var saved = _bookmarks.Contains(ToBookmarkItem(article));
        DockBookmarkButton.Background = saved ? pillBg : transparentBg;
        DockBookmarkIcon.IconVariant = saved ? FluentIconVariant.Filled : FluentIconVariant.Regular;
        DockBookmarkIcon.Foreground = saved ? accent : secondary;
        DockBookmarkText.Text = saved ? "已藏" : "收藏";
        DockBookmarkText.Foreground = saved ? accent : secondary;
        AutomationProperties.SetName(DockBookmarkButton, saved ? "已收藏" : "收藏");
    }

    private MenuFlyout BuildCardContextFlyout(StreamCardEntry entry)
    {
        var flyout = new MenuFlyout();
        var article = entry.Content;
        var contentUrl = GetCanonicalUrl(article.Kind, article.Id, _questionId);

        var pinnedItem = PinnedItemsService.FromFeedItem(ToBookmarkItem(article));
        var pinItem = new MenuFlyoutItem
        {
            Text = _pinnedItems.IsPinned(pinnedItem.Id) ? "取消顶栏固定" : "固定到顶栏",
            Icon = new FluentSymbolIcon { Symbol = FluentSymbol.Pin }
        };
        AutomationProperties.SetAutomationId(pinItem, "ReaderContent_TogglePin");
        AutomationProperties.SetName(pinItem, pinItem.Text);
        AutomationProperties.SetAccessibilityView(pinItem.Icon, AccessibilityView.Raw);
        pinItem.Click += (_, _) => TogglePinnedItem(PinnedItemsService.FromFeedItem(ToBookmarkItem(entry.Content)));
        flyout.Items.Add(pinItem);
        flyout.Opening += (_, _) =>
        {
            pinItem.Text = _pinnedItems.IsPinned(pinnedItem.Id) ? "取消顶栏固定" : "固定到顶栏";
            AutomationProperties.SetName(pinItem, pinItem.Text);
        };
        flyout.Items.Add(new MenuFlyoutSeparator());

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

    private PinnedItem? GetQuestionPinnedItem()
    {
        if (string.IsNullOrWhiteSpace(_questionId)) return null;
        return _questionDetail is not null
            ? PinnedItemsService.FromQuestion(_questionDetail)
            : PinnedItemsService.CreateFromUrl($"https://www.zhihu.com/question/{_questionId}", QuestionTitleText.Text);
    }

    private static PinnedItem? GetAuthorPinnedItem(ZhihuUser? author) =>
        author is not null && !string.IsNullOrWhiteSpace(author.UrlToken)
            ? PinnedItemsService.FromUser(author)
            : null;

    private MenuFlyout BuildPinFlyout(Func<PinnedItem?> getItem, string pinLabel, string unpinLabel, string automationId)
    {
        var flyout = new MenuFlyout();
        var pinItem = new MenuFlyoutItem
        {
            Text = pinLabel,
            Icon = new FluentSymbolIcon { Symbol = FluentSymbol.Pin }
        };
        AutomationProperties.SetAutomationId(pinItem, automationId);
        AutomationProperties.SetName(pinItem, pinLabel);
        AutomationProperties.SetAccessibilityView(pinItem.Icon, AccessibilityView.Raw);
        flyout.Opening += (_, _) =>
        {
            var item = getItem();
            pinItem.IsEnabled = item is not null;
            pinItem.Text = item is not null && _pinnedItems.IsPinned(item.Id) ? unpinLabel : pinLabel;
            AutomationProperties.SetName(pinItem, pinItem.Text);
        };
        pinItem.Click += (_, _) =>
        {
            if (getItem() is { } item) TogglePinnedItem(item);
        };
        flyout.Items.Add(pinItem);
        return flyout;
    }

    private void TogglePinnedItem(PinnedItem item)
    {
        try
        {
            if (_pinnedItems.IsPinned(item.Id))
            {
                _pinnedItems.Unpin(item.Id);
                AccessibilityAnnouncer.Announce(ReaderRoot, $"已取消顶栏固定：{item.Title}", "ZhihuFluent.Unpin");
            }
            else App.Current.MainWindow?.PinItemWithFeedback(item);
        }
        catch (Exception ex) { ShowError("固定栏未保存", ex); }
    }

    private void DismissEntry(StreamCardEntry entry)
    {
        entry.Card.Visibility = Visibility.Collapsed;
        var nextVisible = _streamEntries.FirstOrDefault(e => e.Card.Visibility == Visibility.Visible);
        if (nextVisible is not null)
        {
            SetActiveEntry(nextVisible, immediateCommentsSync: true);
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

    private async Task VoteEntryAsync(StreamCardEntry entry, ZhihuVoteType requested)
    {
        if (entry.Content.Kind != ZhihuContentKind.Answer || _loadCancellation is null) return;
        var article = entry.Content;
        var token = _loadCancellation.Token;
        var vote = article.UserVote == requested ? ZhihuVoteType.Neutral : requested;
        if (ReferenceEquals(_activeEntry, entry))
        {
            DockUpvoteButton.IsEnabled = false;
            DockDownvoteButton.IsEnabled = false;
        }
        try
        {
            if (!await _client.Content.VoteAnswerAsync(article.Id, vote, token))
                throw new InvalidOperationException("知乎未接受本次投票，请稍后重试。");
            var newCount = Math.Max(0, article.VoteupCount + (vote == ZhihuVoteType.Up ? 1 : 0) - (article.UserVote == ZhihuVoteType.Up ? 1 : 0));
            entry.Content = article with { UserVote = vote, VoteupCount = newCount };
            entry.TopMetaText.Text = BuildTopVoteMetaText(entry.Content);
            entry.TopMetaText.Visibility = string.IsNullOrWhiteSpace(entry.TopMetaText.Text) ? Visibility.Collapsed : Visibility.Visible;
            var voteStatus = vote switch
            {
                ZhihuVoteType.Up => "已赞同",
                ZhihuVoteType.Down => "已反对",
                _ => article.UserVote == ZhihuVoteType.Up ? "已取消赞同" : "已取消反对"
            };
            AccessibilityAnnouncer.Announce(DockUpvoteButton, voteStatus, "ZhihuFluent.Vote");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) ShowError("投票失败", ex); }
        finally
        {
            if (!token.IsCancellationRequested)
                UpdateDockState();
        }
    }

    private async Task ThankEntryAsync(StreamCardEntry entry)
    {
        if (entry.Content.Kind != ZhihuContentKind.Answer || _loadCancellation is null) return;
        var article = entry.Content;
        var token = _loadCancellation.Token;
        var nextThank = !article.IsThanked;
        if (ReferenceEquals(_activeEntry, entry))
            DockHeartButton.IsEnabled = false;
        try
        {
            if (!await _client.Content.ThankAnswerAsync(article.Id, nextThank, token))
                throw new InvalidOperationException("知乎未接受本次喜欢操作，请稍后重试。");
            entry.Content = article with { IsThanked = nextThank };
            AccessibilityAnnouncer.Announce(DockHeartButton, nextThank ? "已喜欢" : "已取消喜欢", "ZhihuFluent.Like");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) ShowError("喜欢操作失败", ex); }
        finally
        {
            if (!token.IsCancellationRequested)
                UpdateDockState();
        }
    }

    private async Task ToggleFollowAuthorAsync(string urlToken)
    {
        if (string.IsNullOrWhiteSpace(urlToken) || _loadCancellation is null) return;
        var token = _loadCancellation.Token;
        var follow = !_followedAuthors.Contains(urlToken);
        var matchingEntries = _streamEntries.Where(e => string.Equals(e.Content.Author.UrlToken, urlToken, StringComparison.Ordinal)).ToArray();
        foreach (var e in matchingEntries) e.FollowButton.IsEnabled = false;
        if (_activeEntry is not null && string.Equals(_activeEntry.Content.Author.UrlToken, urlToken, StringComparison.Ordinal))
            SideAuthorFollowButton.IsEnabled = false;
        try
        {
            if (!await _client.Content.SetFollowMemberAsync(urlToken, follow, token))
                throw new InvalidOperationException("知乎未接受关注操作，请稍后重试。");
            token.ThrowIfCancellationRequested();
            if (follow) _followedAuthors.Add(urlToken);
            else _followedAuthors.Remove(urlToken);
            foreach (var e in matchingEntries) ApplyFollowButtonStyle(e.FollowButton, follow, e.Content.Author.Name);
            if (_activeEntry is not null && string.Equals(_activeEntry.Content.Author.UrlToken, urlToken, StringComparison.Ordinal))
                ApplyFollowButtonStyle(SideAuthorFollowButton, follow, _activeEntry.Content.Author.Name);
            AccessibilityAnnouncer.Announce(ReaderRoot, follow ? "已关注作者" : "已取消关注作者", "ZhihuFluent.FollowAuthor");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) ShowError("关注操作失败", ex); }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                foreach (var e in matchingEntries) e.FollowButton.IsEnabled = true;
                if (_activeEntry is not null && string.Equals(_activeEntry.Content.Author.UrlToken, urlToken, StringComparison.Ordinal))
                    SideAuthorFollowButton.IsEnabled = true;
            }
        }
    }

    private void BookmarkEntry(StreamCardEntry entry)
    {
        try
        {
            var added = _bookmarks.Toggle(ToBookmarkItem(entry.Content));
            UpdateDockState();
            App.Current.MainWindow?.ShowNotice(
                added ? "已加入本地收藏" : "已取消本地收藏",
                added ? "可在左侧“收藏 · 本地阅读收藏”中查看。" : "已从本地阅读收藏移除。");
        }
        catch (Exception ex) { ShowError("收藏未保存", ex); }
    }

    private void RenderContentDocument(StackPanel host, ReaderContent content)
    {
        host.Children.Clear();
        var elements = _renderer.Render(
            content.Document,
            content.SegmentInfos,
            onSegmentClick: (segInfo, mark, snippet) => _ = OpenSegmentCommentsAsync(content, segInfo, mark, snippet),
            onSegmentLike: (segInfo, mark, snippet, like) => HandleSegmentLikeAsync(content, segInfo, mark, snippet, like));
        foreach (var element in elements)
            host.Children.Add(element);
    }

    private async Task OpenSegmentCommentsAsync(
        ReaderContent content,
        ZhihuSegmentInfo segInfo,
        ZhihuSegmentMark mark,
        string snippet)
    {
        var key = (content.Id, segInfo.Pid, mark.StartIndex, mark.EndIndex);
        var candidateIds = _resolvedSegmentIds.TryGetValue(key, out var cachedIds) ? cachedIds : mark.SegmentIds;
        var segmentId = candidateIds.FirstOrDefault(id => !string.IsNullOrWhiteSpace(id));
        if (string.IsNullOrWhiteSpace(segmentId))
            return;

        var quote = string.IsNullOrWhiteSpace(snippet) ? segInfo.Text : snippet;
        var authorName = string.IsNullOrWhiteSpace(content.Author.Name) ? "匿名用户" : content.Author.Name;
        var subtitle = content.Kind == ZhihuContentKind.Article
            ? "专栏文章 · 划线评论"
            : $"{authorName} 的回答 · 划线评论";

        await ShowSegmentCommentsOverlayAsync(content, segmentId, quote, mark.CommentCount, subtitle);
    }

    private async Task ShowSegmentCommentsOverlayAsync(
        ReaderContent content,
        string segmentId,
        string quotedText,
        int expectedCount,
        string subtitle)
    {
        if (string.IsNullOrWhiteSpace(content.Id))
            return;
        OpenCommentsOverlayChrome();
        CommentsPane.SetContextSubtitle(subtitle);
        await CommentsPane.LoadSegmentAsync(
            content.Kind,
            content.Id,
            segmentId,
            quotedText,
            expectedCount,
            onBackToAll: () => _ = ReturnToAllCommentsAsync(content));
    }

    private static string BuildContentCommentsSubtitle(ReaderContent content)
    {
        var authorName = string.IsNullOrWhiteSpace(content.Author.Name) ? "匿名用户" : content.Author.Name;
        return content.Kind == ZhihuContentKind.Article
            ? "专栏文章评论"
            : $"{authorName} 的回答评论";
    }

    private bool IsInlineCommentsDisplaying(ZhihuContentKind kind, string targetId) =>
        _inlineCommentsLoadedTarget is { } current &&
        current.Kind == kind &&
        string.Equals(current.Id, targetId, StringComparison.Ordinal) &&
        InlineCommentsPane.IsDisplayingTarget(kind, targetId);

    private void CancelInlineCommentsSync()
    {
        if (_inlineCommentsSyncTimer is not null)
        {
            _inlineCommentsSyncTimer.Stop();
            _inlineCommentsSyncTimer = null;
        }
        _pendingInlineCommentsContent = null;
    }

    private void ResetInlineComments()
    {
        CancelInlineCommentsSync();
        _inlineCommentsShowingQuestion = false;
        _inlineCommentsLoadedTarget = null;
        InlineCommentsPane.Clear();
        InlineCommentsHost.Visibility = Visibility.Collapsed;
    }

    private void ScheduleInlineCommentsSync(ReaderContent content, bool immediate)
    {
        CancelInlineCommentsSync();
        if (string.IsNullOrWhiteSpace(content.Id))
            return;
        if (immediate)
        {
            _ = LoadInlineContentCommentsAsync(content);
            return;
        }

        _pendingInlineCommentsContent = content;
        _inlineCommentsSyncTimer = DispatcherQueue.CreateTimer();
        _inlineCommentsSyncTimer.Interval = TimeSpan.FromMilliseconds(350);
        _inlineCommentsSyncTimer.IsRepeating = false;
        _inlineCommentsSyncTimer.Tick += (_, _) =>
        {
            var target = _pendingInlineCommentsContent;
            CancelInlineCommentsSync();
            if (target is not null &&
                _loaded &&
                CanUseInlineCommentsSidebar &&
                !_inlineCommentsCollapsed &&
                !_inlineCommentsShowingQuestion)
            {
                _ = LoadInlineContentCommentsAsync(target);
            }
        };
        _inlineCommentsSyncTimer.Start();
    }

    private async Task LoadInlineContentCommentsAsync(ReaderContent content)
    {
        if (string.IsNullOrWhiteSpace(content.Id))
            return;
        _inlineCommentsShowingQuestion = false;
        if (IsInlineCommentsDisplaying(content.Kind, content.Id))
            return;
        _inlineCommentsLoadedTarget = (content.Kind, content.Id);
        InlineCommentsPane.SetContextSubtitle(BuildContentCommentsSubtitle(content));
        await InlineCommentsPane.LoadAsync(content.Kind, content.Id, content.CommentCount);
    }

    private async Task EnsureInlineQuestionCommentsLoadedAsync()
    {
        if (string.IsNullOrWhiteSpace(_questionId))
            return;
        if (IsInlineCommentsDisplaying(ZhihuContentKind.Question, _questionId))
            return;
        _inlineCommentsLoadedTarget = (ZhihuContentKind.Question, _questionId);
        InlineCommentsPane.SetContextSubtitle("问题评论");
        await InlineCommentsPane.LoadAsync(ZhihuContentKind.Question, _questionId, _questionDetail?.CommentCount ?? 0);
    }

    private async Task LoadInlineQuestionCommentsAsync(bool focusSidebar)
    {
        if (string.IsNullOrWhiteSpace(_questionId))
            return;
        CancelInlineCommentsSync();
        _inlineCommentsShowingQuestion = true;
        _inlineCommentsCollapsed = false;
        UpdateResponsiveLayout();
        await EnsureInlineQuestionCommentsLoadedAsync();
        if (focusSidebar && InlineCommentsHost.Visibility == Visibility.Visible)
            InlineCommentsPane.FocusCloseButton();
    }

    private void CollapseInlineCommentsSidebar()
    {
        _inlineCommentsCollapsed = true;
        CancelInlineCommentsSync();
        UpdateResponsiveLayout();
        AccessibilityAnnouncer.Announce(ReaderRoot, "已收起右侧评论栏", "ZhihuFluent.CommentsClose");
        if (ToggleCommentsSidebarButton.Visibility == Visibility.Visible)
            ToggleCommentsSidebarButton.Focus(FocusState.Programmatic);
        else if (DockCommentsButton.Visibility == Visibility.Visible)
            DockCommentsButton.Focus(FocusState.Programmatic);
    }

    private void UpdateInlineCommentsToggleState()
    {
        var open = !_inlineCommentsCollapsed && InlineCommentsHost.Visibility == Visibility.Visible;
        var brush = open
            ? ResourceBrush("AccentTextFillColorPrimaryBrush")
            : ResourceBrush("TextFillColorSecondaryBrush");
        ToggleCommentsSidebarIcon.IconVariant = open ? FluentIconVariant.Filled : FluentIconVariant.Regular;
        ToggleCommentsSidebarIcon.Foreground = brush;
        ToggleCommentsSidebarLabel.Foreground = brush;
        ToolTipService.SetToolTip(ToggleCommentsSidebarButton, open ? "收起右侧评论栏" : "展开右侧评论栏");
        AutomationProperties.SetName(ToggleCommentsSidebarButton, open ? "收起右侧评论栏" : "展开右侧评论栏");
    }

    private async Task ReturnToAllCommentsAsync(ReaderContent content)
    {
        if (CanUseInlineCommentsSidebar)
        {
            // Wide screens: cleanly dismiss the centered segment popup and focus the independent right sidebar
            CloseComments();
            CancelInlineCommentsSync();
            _inlineCommentsCollapsed = false;
            _inlineCommentsShowingQuestion = false;
            UpdateResponsiveLayout();
            await LoadInlineContentCommentsAsync(content);
            if (InlineCommentsHost.Visibility == Visibility.Visible)
                InlineCommentsPane.FocusCloseButton();
            return;
        }

        // Narrow screens: switch the modal overlay directly to all comments for this content
        CommentsPane.SetContextSubtitle(BuildContentCommentsSubtitle(content));
        await CommentsPane.LoadAsync(content.Kind, content.Id, content.CommentCount);
    }

    private async Task<bool> HandleSegmentLikeAsync(
        ReaderContent content,
        ZhihuSegmentInfo segInfo,
        ZhihuSegmentMark mark,
        string snippet,
        bool like)
    {
        if (content.Kind is not (ZhihuContentKind.Answer or ZhihuContentKind.Article))
            return false;
        var token = _loadCancellation?.Token ?? CancellationToken.None;
        var key = (content.Id, segInfo.Pid, mark.StartIndex, mark.EndIndex);
        var currentIds = _resolvedSegmentIds.TryGetValue(key, out var cached) ? cached : mark.SegmentIds;
        var quote = string.IsNullOrWhiteSpace(snippet) ? segInfo.Text : snippet;
        try
        {
            var returnedSegId = await _client.Content.SetSegmentReactionAsync(
                content.Kind,
                content.Id,
                segInfo.Pid,
                mark.StartIndex,
                mark.EndIndex,
                quote,
                currentIds,
                like,
                token);
            if (like && !string.IsNullOrWhiteSpace(returnedSegId) &&
                !currentIds.Contains(returnedSegId, StringComparer.Ordinal))
            {
                _resolvedSegmentIds[key] = (string[])[.. currentIds, returnedSegId];
            }
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                ShowError("划线点赞失败", ex);
            return false;
        }
    }

    private void OpenCommentsOverlayChrome(Control? trigger = null)
    {
        if (CommentsOverlay.Visibility == Visibility.Visible)
            return;
        _commentsPreviousFocus = trigger ?? FocusManager.GetFocusedElement(XamlRoot) as Control;
        UpdateCommentsSheetLayout();
        CommentsOverlay.Visibility = Visibility.Visible;
        ReaderScroll.IsHitTestVisible = false;
        LeftSidebarScroll.IsHitTestVisible = false;
        InlineCommentsHost.IsHitTestVisible = false;
        FloatingDock.IsHitTestVisible = false;
        AnimateCommentsOpen();
        AccessibilityAnnouncer.Announce(CommentsSheetHost, "已打开评论窗口", "ZhihuFluent.CommentsOpen");
        DispatcherQueue.TryEnqueue(() =>
        {
            if (CommentsOverlay.Visibility == Visibility.Visible) CommentsPane.FocusCloseButton();
        });
    }

    private async Task ShowCommentsOverlayAsync(ZhihuContentKind kind, string targetId, int commentCount, string? subtitle = null, Control? trigger = null)
    {
        if (string.IsNullOrWhiteSpace(targetId)) return;
        if (CommentsOverlay.Visibility == Visibility.Visible && CommentsPane.IsDisplayingTarget(kind, targetId))
        {
            CloseComments();
            return;
        }
        OpenCommentsOverlayChrome(trigger);
        CommentsPane.SetContextSubtitle(subtitle);
        await CommentsPane.LoadAsync(kind, targetId, commentCount);
    }

    private void UpdateCommentsSheetLayout()
    {
        if (ActualWidth >= 700)
        {
            CommentsSheetHost.HorizontalAlignment = HorizontalAlignment.Center;
            CommentsSheetHost.VerticalAlignment = VerticalAlignment.Center;
            CommentsSheetHost.Width = Math.Min(640, Math.Max(400, ActualWidth - 64));
            CommentsSheetHost.Height = Math.Min(780, Math.Max(460, ActualHeight * 0.84));
            CommentsSheetHost.CornerRadius = new CornerRadius(8);
            CommentsPane.SetSheetMode(isBottomSheet: false);
        }
        else
        {
            CommentsSheetHost.HorizontalAlignment = HorizontalAlignment.Stretch;
            CommentsSheetHost.VerticalAlignment = VerticalAlignment.Bottom;
            CommentsSheetHost.Width = double.NaN;
            CommentsSheetHost.Height = Math.Min(780, Math.Max(420, ActualHeight * 0.82));
            CommentsSheetHost.CornerRadius = new CornerRadius(8, 8, 0, 0);
            CommentsPane.SetSheetMode(isBottomSheet: true);
        }
    }

    private void AnimateCommentsOpen()
    {
        _commentsStoryboard?.Stop();
        var slide = new DoubleAnimation
        {
            From = ActualWidth < 700 ? 48 : 20,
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
        LeftSidebarScroll.IsHitTestVisible = true;
        InlineCommentsHost.IsHitTestVisible = true;
        FloatingDock.IsHitTestVisible = true;
        if (wasOpen && _loaded)
        {
            _commentsPreviousFocus?.Focus(FocusState.Programmatic);
            AccessibilityAnnouncer.Announce(ReaderRoot, "已关闭评论窗口", "ZhihuFluent.CommentsClose");
        }
        _commentsPreviousFocus = null;
    }

    private static string BuildTopVoteMetaText(ReaderContent article)
    {
        if (article.VoteupCount <= 0) return "";
        return article.Kind == ZhihuContentKind.Article
            ? $"{article.VoteupCount:N0} 人赞同了该文章"
            : $"{article.VoteupCount:N0} 人赞同了该回答";
    }

    private static string BuildBottomPublishMetaText(ReaderContent article)
    {
        var parts = new List<string>();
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
        answer.IsThanked,
        answer.SegmentInfos);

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
        article.IsLiked,
        article.SegmentInfos);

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

    private static void ShareOrCopyFallback(string title, string url, string? description = null)
    {
        if (!WindowsShareService.TryShare(App.Current.MainWindow, title, url, description))
            CopyLink(url);
    }

    private void LeftSidebarStack_PointerWheelChanged(object sender, PointerRoutedEventArgs args)
    {
        if (sender is not StackPanel panel || LeftSidebarScroll is not { } sidebar || ReaderScroll is not { } mainScroll)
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

    private async void ReaderScroll_ViewChanged(object sender, ScrollViewerViewChangedEventArgs args)
    {
        var now = Environment.TickCount64;
        if (!args.IsIntermediate || now - _lastScrollTrackTick >= 96)
        {
            _lastScrollTrackTick = now;
            if (!_scrollTrackQueued)
            {
                _scrollTrackQueued = true;
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    _scrollTrackQueued = false;
                    if (_loaded) UpdateActiveEntryAndDockAuthorOnScroll();
                });
            }
        }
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
            AccessibilityAnnouncer.Announce(FollowQuestionButton, next ? "已关注问题" : "已取消关注问题", "ZhihuFluent.FollowQuestion");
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
            AccessibilityAnnouncer.Announce(GoodQuestionButton, next ? "已标记为好问题" : "已取消好问题", "ZhihuFluent.GoodQuestion");
        }
        catch (Exception ex) { ShowError("操作失败", ex); }
        finally { GoodQuestionButton.IsEnabled = true; }
    }

    private async void QuestionComments_Click(object sender, RoutedEventArgs args)
    {
        if (string.IsNullOrWhiteSpace(_questionId)) return;
        if (CanUseInlineCommentsSidebar)
        {
            await LoadInlineQuestionCommentsAsync(focusSidebar: true);
            return;
        }
        var count = _questionDetail?.CommentCount ?? 0;
        await ShowCommentsOverlayAsync(ZhihuContentKind.Question, _questionId, count, "问题评论", QuestionCommentsButton);
    }

    private async void ToggleCommentsSidebar_Click(object sender, RoutedEventArgs args)
    {
        if (!CanUseInlineCommentsSidebar) return;
        _inlineCommentsCollapsed = !_inlineCommentsCollapsed;
        UpdateResponsiveLayout();
        if (!_inlineCommentsCollapsed)
        {
            if (_inlineCommentsShowingQuestion && !string.IsNullOrWhiteSpace(_questionId))
                await LoadInlineQuestionCommentsAsync(focusSidebar: true);
            else if (_activeEntry is not null)
                await LoadInlineContentCommentsAsync(_activeEntry.Content);
        }
    }

    private void QuestionShare_Click(object sender, RoutedEventArgs args)
    {
        if (string.IsNullOrWhiteSpace(_questionId)) return;
        var url = $"https://www.zhihu.com/question/{_questionId}";
        var title = _questionDetail?.Title ?? QuestionTitleText.Text;
        var description = string.IsNullOrWhiteSpace(QuestionStatsText.Text) ? null : QuestionStatsText.Text;
        ShareOrCopyFallback(title, url, description);
    }

    private void DockShare_Click(object sender, RoutedEventArgs args)
    {
        if (_activeEntry?.Content is not { } article) return;
        var url = GetCanonicalUrl(article.Kind, article.Id, _questionId);
        var description = string.IsNullOrWhiteSpace(article.Author.Name)
            ? null
            : $"{article.Author.Name} 的{(article.Kind == ZhihuContentKind.Article ? "专栏文章" : "知乎回答")}";
        ShareOrCopyFallback(article.Title, url, description);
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

    private async void SideAuthorFollow_Click(object sender, RoutedEventArgs args)
    {
        if (_activeEntry?.Content.Author.UrlToken is { Length: > 0 } urlToken)
            await ToggleFollowAuthorAsync(urlToken);
    }

    private async void SideAuthorProfile_Click(object sender, RoutedEventArgs args)
    {
        if (_activeEntry?.Content.Author.UrlToken is { Length: > 0 } urlToken)
            await OpenInBrowserAsync($"https://www.zhihu.com/people/{urlToken}");
    }

    private void OpenQuestionPage_Click(object sender, RoutedEventArgs args)
    {
        if (string.IsNullOrWhiteSpace(_questionId)) return;
        var title = _questionDetail?.Title ?? _activeEntry?.Content.Title ?? _request.InitialTitle;
        App.Current.MainWindow?.NavigateToQuestion(new QuestionNavigationRequest(_questionId, title));
    }

    private void ToggleQuestionDetail_Click(object sender, RoutedEventArgs args)
    {
        _questionDetailExpanded = !_questionDetailExpanded;
        UpdateQuestionDetailExpandState();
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
        UpdateResponsiveLayout();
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

    private async void Upvote_Click(object sender, RoutedEventArgs args)
    {
        if (_activeEntry is not null) await VoteEntryAsync(_activeEntry, ZhihuVoteType.Up);
    }

    private async void Downvote_Click(object sender, RoutedEventArgs args)
    {
        if (_activeEntry is not null) await VoteEntryAsync(_activeEntry, ZhihuVoteType.Down);
    }

    private async void Heart_Click(object sender, RoutedEventArgs args)
    {
        if (_activeEntry is not null) await ThankEntryAsync(_activeEntry);
    }

    private async void Comments_Click(object sender, RoutedEventArgs args)
    {
        if (_activeEntry?.Content is not { } article) return;
        if (CanUseInlineCommentsSidebar)
        {
            if (_inlineCommentsCollapsed)
            {
                _inlineCommentsCollapsed = false;
                _inlineCommentsShowingQuestion = false;
                UpdateResponsiveLayout();
                await LoadInlineContentCommentsAsync(article);
            }
            else if (_inlineCommentsShowingQuestion)
            {
                _inlineCommentsShowingQuestion = false;
                UpdateResponsiveLayout();
                await LoadInlineContentCommentsAsync(article);
                if (InlineCommentsHost.Visibility == Visibility.Visible)
                    InlineCommentsPane.FocusCloseButton();
            }
            else
            {
                CollapseInlineCommentsSidebar();
            }
            return;
        }

        await ShowCommentsOverlayAsync(article.Kind, article.Id, article.CommentCount, BuildContentCommentsSubtitle(article), DockCommentsButton);
    }

    private void Bookmark_Click(object sender, RoutedEventArgs args)
    {
        if (_activeEntry is not null) BookmarkEntry(_activeEntry);
    }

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
        AccessibilityAnnouncer.Announce(ReaderNotice, $"{title}：{message}", "ZhihuFluent.ReaderError");
    }

    private void HideNotice()
    {
        ReaderNotice.IsOpen = false;
        ReaderSignInButton.Visibility = Visibility.Collapsed;
        ReaderRecoveryActions.Visibility = Visibility.Collapsed;
        ReaderNoticeHost.Visibility = Visibility.Collapsed;
    }

    private static Style ResourceStyle(string key) => (Style)Application.Current.Resources[key];
    private static Style? TryResourceStyle(string key) =>
        Application.Current.Resources.TryGetValue(key, out var value) ? value as Style : null;
    private static Brush ResourceBrush(string key) => (Brush)Application.Current.Resources[key];
    private static string FormatCompactCount(int count) => count >= 10000 ? $"{count / 10000d:0.#}万" : Math.Max(0, count).ToString("N0");
}
