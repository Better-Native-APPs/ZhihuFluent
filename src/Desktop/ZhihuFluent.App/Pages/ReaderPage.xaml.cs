using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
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
        ZhihuVoteType UserVote = ZhihuVoteType.Neutral);

    private readonly IZhihuClient _client;
    private readonly AppSettingsService _settings;
    private readonly LocalBookmarkService _bookmarks;
    private readonly NativeZhihuDocumentRenderer _renderer;
    private readonly List<ZhihuAnswerDetail> _answers = [];
    private readonly HashSet<string> _followedAuthors = new(StringComparer.Ordinal);
    private ReaderNavigationRequest _request = new(ZhihuContentKind.Answer, "");
    private ReaderContent? _active;
    private ZhihuQuestionDetail? _questionDetail;
    private CancellationTokenSource? _loadCancellation;
    private Task? _questionLoadTask;
    private string _questionId = "";
    private int _currentAnswerIndex;
    private int _answersOffset;
    private int _answersTotalCount;
    private bool _answersIsEnd;
    private bool _answersLoading;
    private bool _answerSwitching;
    private bool _questionDetailExpanded;
    private bool _loaded;
    private bool _pendingLoad;
    private Storyboard? _commentsStoryboard;
    private Control? _commentsPreviousFocus;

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
            if (_loaded) _ = LoadInitialAsync(forceRefresh: false);
            else _pendingLoad = true;
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs args)
    {
        base.OnNavigatedFrom(args);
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
        CancelPending();
        CloseComments();
    }

    private void OnSettingsChanged(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(() =>
    {
        if (!_loaded) return;
        UpdatePaperAndDockLayout();
        if (_active is not null) RenderActiveContent(scrollToTop: false);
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
        _loadCancellation = new CancellationTokenSource();
        var token = _loadCancellation.Token;

        CloseComments();
        HideNotice();
        _active = null;
        _questionDetail = null;
        _questionDetailExpanded = false;
        _questionLoadTask = null;
        _answers.Clear();
        _currentAnswerIndex = 0;
        _answersOffset = 0;
        _answersTotalCount = 0;
        _answersIsEnd = false;
        _answersLoading = false;
        _answerSwitching = false;
        _questionId = _request.QuestionId ?? "";

        ReaderDocumentHost.Children.Clear();
        QuestionDetailHost.Children.Clear();
        QuestionDetailBox.Visibility = Visibility.Collapsed;
        QuestionDetailToggleButton.Visibility = Visibility.Collapsed;
        ErrorPlaceholder.Visibility = Visibility.Collapsed;
        AuthorBar.Visibility = Visibility.Collapsed;
        FooterDivider.Visibility = Visibility.Collapsed;
        FooterMetadataText.Visibility = Visibility.Collapsed;
        FloatingDock.Visibility = Visibility.Collapsed;

        if (!string.IsNullOrWhiteSpace(_request.InitialTitle))
        {
            if (_request.Kind == ZhihuContentKind.Answer && !string.IsNullOrWhiteSpace(_questionId))
            {
                QuestionContextHeader.Visibility = Visibility.Visible;
                QuestionTitleText.Text = _request.InitialTitle;
                ArticleTitleText.Visibility = Visibility.Collapsed;
            }
            else
            {
                QuestionContextHeader.Visibility = Visibility.Collapsed;
                ArticleTitleText.Text = _request.InitialTitle;
                ArticleTitleText.Visibility = Visibility.Visible;
            }
        }
        else
        {
            QuestionContextHeader.Visibility = Visibility.Collapsed;
            ArticleTitleText.Visibility = Visibility.Collapsed;
        }

        // Fast-path when navigated from QuestionPage with preloaded answers
        if (!forceRefresh && _request.Kind == ZhihuContentKind.Answer &&
            _request.PreloadedAnswers is { Count: > 0 } preloaded)
        {
            _answers.AddRange(preloaded);
            _answersOffset = preloaded.Count;
            _currentAnswerIndex = Math.Clamp(_request.InitialAnswerIndex, 0, preloaded.Count - 1);
            var answer = _answers[_currentAnswerIndex];
            if (string.IsNullOrWhiteSpace(_questionId)) _questionId = answer.QuestionId;
            _answersTotalCount = Math.Max(preloaded.Count, answer.QuestionAnswerCount);
            _active = FromAnswer(answer);
            RenderActiveContent(scrollToTop: true);
            if (!string.IsNullOrWhiteSpace(_questionId))
                _questionLoadTask = LoadQuestionDetailOnlyAsync(_questionId, token);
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
                    _active = new ReaderContent(
                        article.Id,
                        ZhihuContentKind.Article,
                        "",
                        article.Title,
                        article.Author,
                        article.Document,
                        article.VoteupCount,
                        article.CommentCount,
                        article.CreatedTime,
                        article.UpdatedTime);
                    break;

                case ZhihuContentKind.Answer:
                    var answer = await _client.Content.GetAnswerAsync(_request.TargetId, token);
                    token.ThrowIfCancellationRequested();
                    _answers.Add(answer);
                    _currentAnswerIndex = 0;
                    _questionId = string.IsNullOrWhiteSpace(answer.QuestionId) ? (_request.QuestionId ?? "") : answer.QuestionId;
                    _answersTotalCount = Math.Max(1, answer.QuestionAnswerCount);
                    _answersIsEnd = string.IsNullOrWhiteSpace(_questionId);
                    _active = FromAnswer(answer);
                    break;

                case ZhihuContentKind.Question:
                    _questionId = string.IsNullOrWhiteSpace(_request.QuestionId) ? _request.TargetId : _request.QuestionId;
                    await LoadQuestionContextAsync(_questionId, token);
                    token.ThrowIfCancellationRequested();
                    if (_answers.Count > 0)
                    {
                        _currentAnswerIndex = 0;
                        _active = FromAnswer(_answers[0]);
                    }
                    break;

                default:
                    throw new InvalidOperationException("当前内容类型暂不支持在阅读页打开，请通过浏览器查看。");
            }

            if (_active is not null)
            {
                RenderActiveContent(scrollToTop: true);
                if (_request.Kind == ZhihuContentKind.Answer && !string.IsNullOrWhiteSpace(_questionId))
                    _questionLoadTask = LoadQuestionContextAsync(_questionId, token);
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

    private async Task LoadQuestionDetailOnlyAsync(string questionId, CancellationToken token)
    {
        try
        {
            var detail = await _client.Content.GetQuestionAsync(questionId, token);
            token.ThrowIfCancellationRequested();
            if (_questionId != questionId) return;
            _questionDetail = detail;
            _answersTotalCount = Math.Max(_answersTotalCount, detail.AnswerCount);
            UpdateQuestionHeaderState();
            UpdateDockState();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { }
    }

    private async Task LoadQuestionContextAsync(string questionId, CancellationToken token)
    {
        _answersLoading = true;
        UpdateDockState();
        try
        {
            var detailTask = TryGetQuestionDetailAsync(questionId, token);
            var answersTask = _client.Content.GetQuestionAnswersAsync(questionId, offset: 0, limit: 15, cancellationToken: token);
            await Task.WhenAll(detailTask, answersTask);
            token.ThrowIfCancellationRequested();
            if (_questionId != questionId) return;
            _questionDetail = await detailTask;
            var page = await answersTask;
            MergeAnswers(page);
            _answersOffset = page.Items.Count;
            _answersTotalCount = Math.Max(_answersTotalCount, _questionDetail?.AnswerCount ?? 0);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { }
        finally
        {
            if (!token.IsCancellationRequested && _questionId == questionId)
            {
                _answersLoading = false;
                UpdateQuestionHeaderState();
                UpdateDockState();
            }
        }
    }

    private async Task<ZhihuQuestionDetail?> TryGetQuestionDetailAsync(string questionId, CancellationToken token)
    {
        try { return await _client.Content.GetQuestionAsync(questionId, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { return null; }
    }

    private void MergeAnswers(ZhihuPagedResult<ZhihuAnswerDetail> page)
    {
        var existing = _answers.Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var answer in page.Items)
        {
            if (existing.Add(answer.Id)) _answers.Add(answer);
            _answersTotalCount = Math.Max(_answersTotalCount, answer.QuestionAnswerCount);
        }
        _answersIsEnd = page.IsEnd || page.Items.Count == 0;
        _answersTotalCount = Math.Max(_answersTotalCount, page.TotalCount ?? 0);
        _answersTotalCount = Math.Max(_answersTotalCount, _answers.Count);
    }

    private async Task<bool> LoadMoreAnswersAsync(CancellationToken token)
    {
        if (_answersLoading || _answersIsEnd || string.IsNullOrWhiteSpace(_questionId)) return false;
        var qId = _questionId;
        _answersLoading = true;
        UpdateDockState();
        try
        {
            var page = await _client.Content.GetQuestionAnswersAsync(qId, _answersOffset, limit: 15, cancellationToken: token);
            token.ThrowIfCancellationRequested();
            if (_questionId != qId) return false;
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
            if (!token.IsCancellationRequested && _questionId == qId)
            {
                _answersLoading = false;
                UpdateDockState();
            }
        }
    }

    private async Task MoveAnswerAsync(int delta)
    {
        if (_answerSwitching || _loadCancellation is null || string.IsNullOrWhiteSpace(_questionId)) return;
        var token = _loadCancellation.Token;
        var targetIndex = _currentAnswerIndex + delta;
        if (targetIndex < 0) return;

        _answerSwitching = true;
        UpdateDockState();
        try
        {
            if (targetIndex >= _answers.Count && _questionLoadTask is { } pending)
                await pending;
            token.ThrowIfCancellationRequested();
            while (targetIndex >= _answers.Count && !_answersIsEnd)
            {
                if (!await LoadMoreAnswersAsync(token)) return;
                token.ThrowIfCancellationRequested();
            }
            if (targetIndex < _answers.Count)
            {
                CloseComments();
                _currentAnswerIndex = targetIndex;
                var answer = _answers[targetIndex];
                _active = FromAnswer(answer);
                _request = _request with { TargetId = answer.Id, InitialAnswerIndex = targetIndex };
                RenderActiveContent(scrollToTop: true);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                _answerSwitching = false;
                UpdateDockState();
            }
        }
    }

    private void RenderActiveContent(bool scrollToTop)
    {
        if (_active is not { } article) return;
        var token = _loadCancellation?.Token ?? default;

        ErrorPlaceholder.Visibility = Visibility.Collapsed;
        ReaderDocumentHost.Children.Clear();

        // Header
        if (article.Kind == ZhihuContentKind.Answer && !string.IsNullOrWhiteSpace(_questionId))
        {
            QuestionContextHeader.Visibility = Visibility.Visible;
            ArticleTitleText.Visibility = Visibility.Collapsed;
            QuestionTitleText.Text = _questionDetail?.Title ?? article.Title;
            UpdateQuestionHeaderState();
        }
        else
        {
            QuestionContextHeader.Visibility = Visibility.Collapsed;
            ArticleTitleText.Text = article.Title;
            ArticleTitleText.Visibility = Visibility.Visible;
        }

        // Author bar
        AuthorBar.Visibility = Visibility.Visible;
        AuthorAvatar.DisplayName = article.Author.Name;
        AuthorAvatar.ProfilePicture = null;
        _ = LoadAvatarAsync(AuthorAvatar, article.Author.AvatarUrl, token);
        AuthorNameText.Text = string.IsNullOrWhiteSpace(article.Author.Name) ? "知乎用户" : article.Author.Name;
        AuthorHeadlineText.Text = article.Author.Headline;
        AuthorHeadlineText.Visibility = string.IsNullOrWhiteSpace(article.Author.Headline) ? Visibility.Collapsed : Visibility.Visible;
        var hasToken = !string.IsNullOrWhiteSpace(article.Author.UrlToken);
        FollowAuthorButton.IsEnabled = hasToken;
        FollowAuthorButton.Visibility = hasToken ? Visibility.Visible : Visibility.Collapsed;
        FollowAuthorButton.Content = _followedAuthors.Contains(article.Author.UrlToken) ? "已关注" : "+ 关注";

        // Native body document
        ReaderDocumentHost.Children.Add(_renderer.Render(article.Document));

        // Footer metadata
        var parts = new List<string>();
        if (article.CreatedTime > DateTimeOffset.UnixEpoch)
            parts.Add($"发布于 {article.CreatedTime.ToLocalTime():yyyy-MM-dd}");
        if (article.UpdatedTime > DateTimeOffset.UnixEpoch)
            parts.Add($"更新于 {article.UpdatedTime.ToLocalTime():yyyy-MM-dd}");
        if (parts.Count > 0)
        {
            FooterMetadataText.Text = string.Join(" · ", parts);
            FooterDivider.Visibility = Visibility.Visible;
            FooterMetadataText.Visibility = Visibility.Visible;
        }
        else
        {
            FooterDivider.Visibility = Visibility.Collapsed;
            FooterMetadataText.Visibility = Visibility.Collapsed;
        }

        // Context menu on reading paper
        ReadingPaper.ContextFlyout = BuildPaperContextFlyout();

        // Show & sync Floating Action Dock
        FloatingDock.Visibility = Visibility.Visible;
        UpdateDockState();
        UpdatePaperAndDockLayout();

        if (scrollToTop)
            ReaderScroll.ChangeView(null, 0, null, disableAnimation: true);
    }

    private void UpdateQuestionHeaderState()
    {
        if (QuestionContextHeader.Visibility != Visibility.Visible) return;
        if (_questionDetail is { } q) QuestionTitleText.Text = q.Title;
        var count = Math.Max(_answersTotalCount, _answers.Count);
        AllAnswersLabel.Text = count > 0 ? $"查看全部 {count:N0} 个回答" : "查看全部回答";

        var hasDetail = _questionDetail?.DetailDocument.Blocks.Count > 0;
        QuestionDetailToggleButton.Visibility = hasDetail ? Visibility.Visible : Visibility.Collapsed;
        if (!hasDetail)
        {
            QuestionDetailBox.Visibility = Visibility.Collapsed;
            return;
        }
        QuestionDetailToggleLabel.Text = _questionDetailExpanded ? "收起问题描述" : "查看问题描述";
        QuestionDetailToggleIcon.Symbol = _questionDetailExpanded ? FluentSymbol.ChevronUp : FluentSymbol.ChevronDown;
        QuestionDetailBox.Visibility = _questionDetailExpanded ? Visibility.Visible : Visibility.Collapsed;
        if (_questionDetailExpanded && QuestionDetailHost.Children.Count == 0 && _questionDetail is not null)
        {
            QuestionDetailHost.Children.Add(_renderer.Render(_questionDetail.DetailDocument));
        }
    }

    private void UpdateDockState()
    {
        if (_active is not { } article) return;
        var isAnswer = article.Kind == ZhihuContentKind.Answer;
        var isUp = article.UserVote == ZhihuVoteType.Up;
        var isDown = article.UserVote == ZhihuVoteType.Down;
        var accent = ResourceBrush("ZhihuVotePillForegroundBrush");
        var primary = ResourceBrush("TextFillColorPrimaryBrush");

        DockUpvoteButton.IsEnabled = isAnswer;
        DockDownvoteButton.IsEnabled = isAnswer;
        DockUpvoteIcon.IconVariant = isUp ? FluentIconVariant.Filled : FluentIconVariant.Regular;
        DockUpvoteIcon.Foreground = isUp ? accent : primary;
        DockUpvoteText.Text = FormatCompactCount(article.VoteupCount);
        DockUpvoteText.Foreground = isUp ? accent : primary;

        DockDownvoteIcon.IconVariant = isDown ? FluentIconVariant.Filled : FluentIconVariant.Regular;
        DockDownvoteIcon.Foreground = isDown ? accent : primary;
        DockDownvoteText.Foreground = isDown ? accent : primary;

        DockCommentsText.Text = article.CommentCount > 0 ? FormatCompactCount(article.CommentCount) : "评论";

        var saved = _bookmarks.Contains(ToBookmarkItem(article));
        DockBookmarkIcon.IconVariant = saved ? FluentIconVariant.Filled : FluentIconVariant.Regular;
        DockBookmarkIcon.Foreground = saved ? accent : primary;
        DockBookmarkText.Text = saved ? "已藏" : "收藏";
        DockBookmarkText.Foreground = saved ? accent : primary;

        var hasQuestion = !string.IsNullOrWhiteSpace(_questionId);
        var qVis = hasQuestion ? Visibility.Visible : Visibility.Collapsed;
        DockQuestionDivider.Visibility = qVis;
        DockPrevButton.Visibility = qVis;
        DockIndexText.Visibility = qVis;
        DockNextButton.Visibility = qVis;
        DockAllAnswersButton.Visibility = qVis;

        if (hasQuestion)
        {
            var total = Math.Max(_answersTotalCount, _answers.Count);
            DockIndexText.Text = $"{_currentAnswerIndex + 1}/{Math.Max(1, total)}";
            DockPrevButton.IsEnabled = _currentAnswerIndex > 0 && !_answerSwitching;
            DockNextButton.IsEnabled = (_currentAnswerIndex + 1 < _answers.Count || !_answersIsEnd) && !_answerSwitching;
        }
    }

    private void UpdatePaperAndDockLayout()
    {
        var paperMax = Math.Clamp(_settings.Current.ReadingWidth, 640, 920);
        ReadingPaper.MaxWidth = paperMax;

        var viewportWidth = ActualWidth;
        var wide = viewportWidth >= 1020;

        if (wide)
        {
            var effectivePaperWidth = Math.Min(paperMax, Math.Max(0, viewportWidth - 52));
            var rightMargin = Math.Max(20, (viewportWidth - effectivePaperWidth) / 2.0 - 92);
            FloatingDock.HorizontalAlignment = HorizontalAlignment.Right;
            FloatingDock.VerticalAlignment = VerticalAlignment.Center;
            FloatingDock.Margin = new Thickness(0, 0, rightMargin, 0);
            FloatingDock.Padding = new Thickness(6, 10, 6, 10);
            FloatingDock.CornerRadius = new CornerRadius(12);
            DockPanel.Orientation = Orientation.Vertical;
            DockPanel.Spacing = 4;

            SetDividerOrientation(DockDivider1, vertical: false);
            SetDividerOrientation(DockQuestionDivider, vertical: false);
            SetDividerOrientation(DockDividerMore, vertical: false);
            PaperOuterHost.Padding = new Thickness(24, 16, 28, 56);
        }
        else
        {
            FloatingDock.HorizontalAlignment = HorizontalAlignment.Center;
            FloatingDock.VerticalAlignment = VerticalAlignment.Bottom;
            FloatingDock.Margin = new Thickness(16, 0, 16, 16);
            FloatingDock.Padding = new Thickness(10, 6, 10, 6);
            FloatingDock.CornerRadius = new CornerRadius(24);
            DockPanel.Orientation = Orientation.Horizontal;
            DockPanel.Spacing = 4;

            SetDividerOrientation(DockDivider1, vertical: true);
            SetDividerOrientation(DockQuestionDivider, vertical: true);
            SetDividerOrientation(DockDividerMore, vertical: true);
            // Extra bottom breathing space so the bottom pill never covers footer text
            PaperOuterHost.Padding = new Thickness(16, 12, 20, 96);
        }

        var compactPaper = viewportWidth > 0 && viewportWidth < 700;
        ReadingPaper.Padding = compactPaper
            ? new Thickness(20, 20, 20, 24)
            : new Thickness(36, 28, 36, 36);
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

    private MenuFlyout BuildPaperContextFlyout()
    {
        var flyout = new MenuFlyout();
        if (_active is not { } article) return flyout;

        var contentUrl = GetCanonicalUrl(article.Kind, article.Id, _questionId);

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

    private async Task VoteAsync(ZhihuVoteType requested)
    {
        if (_active is not { Kind: ZhihuContentKind.Answer } article || _loadCancellation is null) return;
        var token = _loadCancellation.Token;
        var vote = article.UserVote == requested ? ZhihuVoteType.Neutral : requested;
        DockUpvoteButton.IsEnabled = false;
        DockDownvoteButton.IsEnabled = false;
        try
        {
            if (!await _client.Content.VoteAnswerAsync(article.Id, vote, token))
                throw new InvalidOperationException("知乎未接受本次投票，请稍后重试。");
            if (_active?.Id != article.Id) return;
            var newCount = Math.Max(0, article.VoteupCount + (vote == ZhihuVoteType.Up ? 1 : 0) - (article.UserVote == ZhihuVoteType.Up ? 1 : 0));
            _active = article with { UserVote = vote, VoteupCount = newCount };
            var idx = _answers.FindIndex(a => a.Id == article.Id);
            if (idx >= 0) _answers[idx] = _answers[idx] with { UserVote = vote, VoteupCount = newCount };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) ShowError("投票失败", ex); }
        finally { if (!token.IsCancellationRequested) UpdateDockState(); }
    }

    private async void FollowAuthor_Click(object sender, RoutedEventArgs args)
    {
        if (_active is not { } article || _loadCancellation is null || string.IsNullOrWhiteSpace(article.Author.UrlToken)) return;
        var token = _loadCancellation.Token;
        var urlToken = article.Author.UrlToken;
        var follow = !_followedAuthors.Contains(urlToken);
        FollowAuthorButton.IsEnabled = false;
        try
        {
            if (!await _client.Content.SetFollowMemberAsync(urlToken, follow, token))
                throw new InvalidOperationException("知乎未接受关注操作，请稍后重试。");
            token.ThrowIfCancellationRequested();
            if (follow) _followedAuthors.Add(urlToken);
            else _followedAuthors.Remove(urlToken);
            FollowAuthorButton.Content = follow ? "已关注" : "+ 关注";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) ShowError("关注操作失败", ex); }
        finally { if (!token.IsCancellationRequested) FollowAuthorButton.IsEnabled = true; }
    }

    private void BookmarkActive()
    {
        if (_active is not { } article) return;
        try
        {
            var added = _bookmarks.Toggle(ToBookmarkItem(article));
            UpdateDockState();
            App.Current.MainWindow?.ShowNotice(
                added ? "已加入本地收藏" : "已取消本地收藏",
                added ? "可在左侧“收藏夹 · 本地阅读收藏”中查看。" : "已从本地阅读收藏移除。");
        }
        catch (Exception ex) { ShowError("收藏未保存", ex); }
    }

    private async Task ShowCommentsAsync()
    {
        if (_active is not { } article) return;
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
        await CommentsPane.LoadAsync(article.Kind, article.Id, article.CommentCount);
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
        answer.UserVote);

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
            App.Current.MainWindow?.ShowNotice("已复制链接", url);
        }
        catch (Exception ex) { App.Current.MainWindow?.ShowNotice("复制失败", ex.Message); }
    }

    private static async Task LoadAvatarAsync(PersonPicture avatar, string? url, CancellationToken token)
    {
        try
        {
            var image = await ZhihuImageLoader.LoadAsync(url, 96, token);
            if (!token.IsCancellationRequested) avatar.ProfilePicture = image;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { }
    }

    private void OpenQuestionPage_Click(object sender, RoutedEventArgs args)
    {
        if (string.IsNullOrWhiteSpace(_questionId)) return;
        var title = _questionDetail?.Title ?? _active?.Title ?? _request.InitialTitle;
        App.Current.MainWindow?.NavigateToQuestion(new QuestionNavigationRequest(_questionId, title));
    }

    private void ToggleQuestionDetail_Click(object sender, RoutedEventArgs args)
    {
        _questionDetailExpanded = !_questionDetailExpanded;
        UpdateQuestionHeaderState();
    }

    private void DockMore_Click(object sender, RoutedEventArgs args)
    {
        var flyout = BuildPaperContextFlyout();
        if (flyout.Items.Count > 0) flyout.ShowAt(DockMoreButton);
    }

    private void ReaderRoot_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (!_loaded) return;
        UpdatePaperAndDockLayout();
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
    private async void Comments_Click(object sender, RoutedEventArgs args) => await ShowCommentsAsync();
    private void Bookmark_Click(object sender, RoutedEventArgs args) => BookmarkActive();
    private async void PreviousAnswer_Click(object sender, RoutedEventArgs args) => await MoveAnswerAsync(-1);
    private async void NextAnswer_Click(object sender, RoutedEventArgs args) => await MoveAnswerAsync(1);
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

    private static Brush ResourceBrush(string key) => (Brush)Application.Current.Resources[key];
    private static string FormatCompactCount(int count) => count >= 10000 ? $"{count / 10000d:0.#}万" : Math.Max(0, count).ToString("N0");
}
