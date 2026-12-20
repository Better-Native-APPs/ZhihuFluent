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

public sealed record QuestionNavigationRequest(string QuestionId, string? InitialTitle = null);

public sealed partial class QuestionPage : Page
{
    private readonly IZhihuClient _client;
    private readonly AppSettingsService _settings;
    private readonly LocalBookmarkService _bookmarks;
    private readonly LocalHistoryService _history;
    private readonly PinnedItemsService _pinnedItems;
    private readonly NativeZhihuDocumentRenderer _renderer;
    private readonly List<ZhihuAnswerDetail> _answers = [];
    private readonly HashSet<string> _answerIds = new(StringComparer.Ordinal);
    private readonly List<(TextBlock AuthorName, TextBlock? Excerpt)> _answerTypographyBlocks = [];
    private QuestionNavigationRequest _request = new("");
    private ZhihuQuestionDetail? _detail;
    private CancellationTokenSource? _loadCancellation;
    private string _sortBy = "default";
    private int _offset;
    private int _totalAnswerCount;
    private bool _loading;
    private bool _isEnd;
    private bool _failed;
    private bool _detailExpanded;
    private bool _detailNeedsCollapse;
    private bool _isFollowingQuestion;
    private bool _isGoodQuestion;
    private bool _suppressSortSelection;
    private bool _hasLoadedOnce;
    private bool _pendingReload;
    private bool _settingsSubscribed;
    private Storyboard? _commentsStoryboard;
    private Control? _commentsPreviousFocus;

    public QuestionPage()
    {
        InitializeComponent();
        NavigationCacheMode = NavigationCacheMode.Enabled;
        _client = App.Services.GetRequiredService<IZhihuClient>();
        _settings = App.Services.GetRequiredService<AppSettingsService>();
        _bookmarks = App.Services.GetRequiredService<LocalBookmarkService>();
        _history = App.Services.GetRequiredService<LocalHistoryService>();
        _pinnedItems = App.Services.GetRequiredService<PinnedItemsService>();
        _renderer = App.Services.GetRequiredService<NativeZhihuDocumentRenderer>();
        CommentsPane.CloseRequested += (_, _) => CloseComments();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    protected override void OnNavigatedTo(NavigationEventArgs args)
    {
        base.OnNavigatedTo(args);
        if (args.NavigationMode == NavigationMode.Back && _hasLoadedOnce) return;
        if (args.Parameter is QuestionNavigationRequest incoming &&
            (!_hasLoadedOnce || !string.Equals(incoming.QuestionId, _request.QuestionId, StringComparison.Ordinal)))
        {
            _request = incoming;
            _sortBy = "default";
            _suppressSortSelection = true;
            try { SortBar.SelectedItem = SortDefaultItem; }
            finally { _suppressSortSelection = false; }
            if (!string.IsNullOrWhiteSpace(incoming.InitialTitle))
                QuestionTitleText.Text = incoming.InitialTitle;
            if (IsLoaded) _ = LoadQuestionAsync();
            else _pendingReload = true;
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs args)
    {
        base.OnNavigatedFrom(args);
        CloseComments();
    }

    public Task RefreshAsync() => LoadQuestionAsync();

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
        if (!BackToTopShadow.Receivers.Contains(QuestionScroll))
            BackToTopShadow.Receivers.Add(QuestionScroll);
        if (!RefreshFabShadow.Receivers.Contains(QuestionScroll))
            RefreshFabShadow.Receivers.Add(QuestionScroll);
        ApplyTypography();
        if (_pendingReload || !_hasLoadedOnce)
        {
            _pendingReload = false;
            await LoadQuestionAsync();
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        if (_settingsSubscribed)
        {
            _settings.Changed -= OnSettingsChanged;
            _settingsSubscribed = false;
        }
    }

    private void OnSettingsChanged(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(ApplyTypography);

    private void ApplyTypography()
    {
        var current = _settings.Current;
        var readingFont = AppSettingsService.ResolveReadingFontFamily(current);
        QuestionTitleText.FontFamily = readingFont;
        var excerptSize = Math.Clamp(Math.Max(15, current.FontSize - 1), 15, 22);
        var excerptLineHeight = Math.Round(excerptSize * 1.62);
        foreach (var (authorName, excerpt) in _answerTypographyBlocks)
        {
            authorName.FontFamily = readingFont;
            if (excerpt is not null)
            {
                excerpt.FontFamily = readingFont;
                excerpt.FontSize = excerptSize;
                excerpt.LineHeight = excerptLineHeight;
            }
        }
        if (_detail is not null && QuestionDetailSection.Visibility == Visibility.Visible)
            RenderQuestionDetailBody();
    }

    private async Task LoadQuestionAsync()
    {
        if (string.IsNullOrWhiteSpace(_request.QuestionId)) return;
        _loadCancellation?.Cancel();
        _loadCancellation?.Dispose();
        _loadCancellation = new CancellationTokenSource();
        var token = _loadCancellation.Token;

        _hasLoadedOnce = true;
        _loading = true;
        _isEnd = false;
        _failed = false;
        _offset = 0;
        _totalAnswerCount = 0;
        _detail = null;
        _detailExpanded = false;
        _detailNeedsCollapse = false;
        _isFollowingQuestion = false;
        _isGoodQuestion = false;
        UpdateQuestionActionButtons();
        _answers.Clear();
        _answerIds.Clear();
        _answerTypographyBlocks.Clear();
        AnswerCards.Children.Clear();
        TopicPills.Children.Clear();
        TopicPills.Visibility = Visibility.Collapsed;
        QuestionDetailHost.Children.Clear();
        QuestionDetailSection.Visibility = Visibility.Collapsed;
        ToggleDetailButton.Visibility = Visibility.Collapsed;
        QuestionStatsText.Visibility = Visibility.Collapsed;
        QuestionTitleText.Text = string.IsNullOrWhiteSpace(_request.InitialTitle) ? "正在加载问题…" : _request.InitialTitle;
        HideNotice();
        EmptyAnswersText.Visibility = Visibility.Collapsed;
        AnswersRetryButton.Visibility = Visibility.Collapsed;
        InitialBusy.IsActive = true;
        InitialBusy.Visibility = Visibility.Visible;
        QuestionScroll.ChangeView(null, 0, null, disableAnimation: true);
        BackToTopButton.Visibility = Visibility.Collapsed;
        QuestionHeaderCard.ContextFlyout = BuildQuestionHeaderFlyout();

        try
        {
            var detailTask = TryGetDetailAsync(_request.QuestionId, token);
            var answersTask = _client.Content.GetQuestionAnswersAsync(_request.QuestionId, offset: 0, limit: 15, sortBy: _sortBy, cancellationToken: token);
            await Task.WhenAll(detailTask, answersTask);
            token.ThrowIfCancellationRequested();

            _detail = await detailTask;
            RenderQuestionHeader();
            if (_detail is not null)
                RecordQuestionHistory(_detail);

            var page = await answersTask;
            AppendAnswers(page, token);
            QuestionHeaderCard.ContextFlyout = BuildQuestionHeaderFlyout();
            AccessibilityAnnouncer.Announce(
                QuestionTitleText,
                $"已加载问题：{QuestionTitleText.Text}，共 {_answers.Count} 条回答",
                "ZhihuFluent.QuestionLoaded");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                _failed = true;
                AnswersRetryButton.Visibility = Visibility.Visible;
                ShowError("问题加载失败", ex);
            }
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                _loading = false;
                InitialBusy.IsActive = false;
                InitialBusy.Visibility = Visibility.Collapsed;
            }
        }
    }

    private async Task<ZhihuQuestionDetail?> TryGetDetailAsync(string questionId, CancellationToken token)
    {
        try { return await _client.Content.GetQuestionAsync(questionId, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { return null; }
    }

    private async Task ReloadAnswersOnlyAsync()
    {
        if (string.IsNullOrWhiteSpace(_request.QuestionId)) return;
        _loadCancellation?.Cancel();
        _loadCancellation?.Dispose();
        _loadCancellation = new CancellationTokenSource();
        var token = _loadCancellation.Token;

        _loading = true;
        _isEnd = false;
        _failed = false;
        _offset = 0;
        _answers.Clear();
        _answerIds.Clear();
        _answerTypographyBlocks.Clear();
        AnswerCards.Children.Clear();
        EmptyAnswersText.Visibility = Visibility.Collapsed;
        AnswersRetryButton.Visibility = Visibility.Collapsed;
        InitialBusy.IsActive = true;
        InitialBusy.Visibility = Visibility.Visible;
        try
        {
            var page = await _client.Content.GetQuestionAnswersAsync(_request.QuestionId, offset: 0, limit: 15, sortBy: _sortBy, cancellationToken: token);
            token.ThrowIfCancellationRequested();
            AppendAnswers(page, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                _failed = true;
                AnswersRetryButton.Visibility = Visibility.Visible;
                ShowError("回答加载失败", ex);
            }
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                _loading = false;
                InitialBusy.IsActive = false;
                InitialBusy.Visibility = Visibility.Collapsed;
            }
        }
    }

    private async Task LoadMoreAnswersAsync()
    {
        if (_loading || _isEnd || _loadCancellation is null) return;
        var token = _loadCancellation.Token;
        _loading = true;
        _failed = false;
        AnswersRetryButton.Visibility = Visibility.Collapsed;
        MoreBusy.IsActive = true;
        MoreBusy.Visibility = Visibility.Visible;
        try
        {
            var page = await _client.Content.GetQuestionAnswersAsync(_request.QuestionId, _offset, limit: 15, sortBy: _sortBy, cancellationToken: token);
            token.ThrowIfCancellationRequested();
            AppendAnswers(page, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                _failed = true;
                AnswersRetryButton.Visibility = Visibility.Visible;
                ShowError("更多回答加载失败", ex);
            }
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                _loading = false;
                MoreBusy.IsActive = false;
                MoreBusy.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void RenderQuestionHeader()
    {
        if (_detail is null) return;
        QuestionTitleText.Text = _detail.Title;

        TopicPills.Children.Clear();
        if (_detail.Topics is { Count: > 0 })
        {
            foreach (var topic in _detail.Topics.Take(6))
            {
                if (string.IsNullOrWhiteSpace(topic)) continue;
                TopicPills.Children.Add(new Border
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
            TopicPills.Visibility = TopicPills.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        _totalAnswerCount = Math.Max(_totalAnswerCount, _detail.AnswerCount);
        _isFollowingQuestion = _detail.IsFollowing;
        UpdateQuestionActionButtons();
        var stats = new List<string> { $"{_detail.AnswerCount:N0} 个回答" };
        if (_detail.FollowerCount > 0) stats.Add($"{_detail.FollowerCount:N0} 人关注");
        if (_detail.VisitCount > 0) stats.Add($"{_detail.VisitCount:N0} 次浏览");
        QuestionStatsText.Text = string.Join(" · ", stats);
        QuestionStatsText.Visibility = Visibility.Visible;

        if (_detail.DetailDocument.Blocks.Count > 0)
        {
            var plain = _client.DocumentParser.ExtractPlainText(_detail.DetailHtml, 400);
            _detailNeedsCollapse = plain.Length > 140 || _detail.DetailDocument.Blocks.Count > 2;
            _detailExpanded = !_detailNeedsCollapse;
            RenderQuestionDetailBody();
            QuestionDetailSection.Visibility = Visibility.Visible;
        }
    }

    private void RenderQuestionDetailBody()
    {
        if (_detail is null) return;
        QuestionDetailHost.Children.Clear();
        if (_detailExpanded)
        {
            QuestionDetailHost.Children.Add(_renderer.Render(_detail.DetailDocument));
        }
        else
        {
            var summary = _client.DocumentParser.ExtractPlainText(_detail.DetailHtml, 180);
            var excerptSize = Math.Clamp(Math.Max(15, _settings.Current.FontSize - 1), 15, 22);
            QuestionDetailHost.Children.Add(new TextBlock
            {
                Text = summary,
                Style = ResourceStyle("FeedExcerptTextStyle"),
                FontFamily = AppSettingsService.ResolveReadingFontFamily(_settings.Current),
                FontSize = excerptSize,
                LineHeight = Math.Round(excerptSize * 1.62),
                MaxLines = 3
            });
        }
        if (_detailNeedsCollapse)
        {
            ToggleDetailButton.Visibility = Visibility.Visible;
            ToggleDetailText.Text = _detailExpanded ? "收起问题描述" : "展开问题描述";
            ToggleDetailIcon.Symbol = _detailExpanded ? FluentSymbol.ChevronUp : FluentSymbol.ChevronDown;
            AutomationProperties.SetName(ToggleDetailButton, _detailExpanded ? "收起问题描述" : "展开问题描述");
        }
        else
        {
            ToggleDetailButton.Visibility = Visibility.Collapsed;
        }
    }

    private void AppendAnswers(ZhihuPagedResult<ZhihuAnswerDetail> page, CancellationToken token)
    {
        foreach (var answer in page.Items)
        {
            if (!_answerIds.Add(answer.Id)) continue;
            var index = _answers.Count;
            _answers.Add(answer);
            _totalAnswerCount = Math.Max(_totalAnswerCount, answer.QuestionAnswerCount);
            if (_detail is null && !string.IsNullOrWhiteSpace(answer.QuestionTitle))
                QuestionTitleText.Text = answer.QuestionTitle;
            AnswerCards.Children.Add(BuildAnswerCard(answer, index, token));
        }
        _offset += page.Items.Count;
        _totalAnswerCount = Math.Max(_totalAnswerCount, page.TotalCount ?? _answers.Count);
        _isEnd = page.IsEnd || page.Items.Count == 0;

        AnswersHeaderText.Text = _totalAnswerCount > 0 ? $"全部回答 ({_totalAnswerCount:N0})" : "全部回答";
        EmptyAnswersText.Visibility = _answers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateQuestionActionButtons()
    {
        FollowQuestionLabel.Text = _isFollowingQuestion ? "已关注" : "关注问题";
        FollowQuestionIcon.Symbol = _isFollowingQuestion ? FluentSymbol.Checkmark : FluentSymbol.Add;
        FollowQuestionButton.Style = _isFollowingQuestion ? null : ResourceStyle("ZhihuVoteButtonStyle");
        FollowQuestionButton.Padding = new Thickness(12, 6, 12, 6);
        FollowQuestionButton.CornerRadius = new CornerRadius(6);
        AutomationProperties.SetName(FollowQuestionButton, _isFollowingQuestion ? "已关注问题" : "关注问题");

        GoodQuestionLabel.Text = _isGoodQuestion ? "已赞好问题" : "好问题";
        GoodQuestionIcon.IconVariant = _isGoodQuestion ? FluentIconVariant.Filled : FluentIconVariant.Regular;
        GoodQuestionButton.Style = _isGoodQuestion ? ResourceStyle("ZhihuVoteButtonStyle") : null;
        GoodQuestionButton.Padding = new Thickness(11, 6, 11, 6);
        GoodQuestionButton.CornerRadius = new CornerRadius(6);
        AutomationProperties.SetName(GoodQuestionButton, _isGoodQuestion ? "已赞好问题" : "标记为好问题");

        var cCount = _detail?.CommentCount ?? 0;
        QuestionCommentsLabel.Text = cCount > 0 ? $"评论 {FormatCount(cCount)}" : "评论";
        AutomationProperties.SetName(QuestionCommentsButton, cCount > 0 ? $"问题评论，{cCount:N0} 条评论" : "问题评论");
    }

    private Border BuildAnswerCard(ZhihuAnswerDetail answer, int index, CancellationToken token)
    {
        var body = new StackPanel { Spacing = 12 };
        var content = new StackPanel { Spacing = 10 };

        // Author row (28x28 avatar + name + headline + updated date)
        var authorRow = new Grid { ColumnSpacing = 10 };
        authorRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        authorRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        authorRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var avatar = new PersonPicture
        {
            Width = 28,
            Height = 28,
            DisplayName = answer.Author.Name,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetAccessibilityView(avatar, AccessibilityView.Raw);
        _ = LoadAvatarAsync(avatar, answer.Author.AvatarUrl, token);
        authorRow.Children.Add(avatar);

        var readingFont = AppSettingsService.ResolveReadingFontFamily(_settings.Current);
        var authorMeta = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        var authorNameBlock = new TextBlock
        {
            Text = answer.Author.Name,
            FontFamily = readingFont,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        AutomationProperties.SetHeadingLevel(authorNameBlock, AutomationHeadingLevel.Level3);
        authorMeta.Children.Add(authorNameBlock);
        if (!string.IsNullOrWhiteSpace(answer.Author.Headline))
        {
            authorMeta.Children.Add(new TextBlock
            {
                Text = answer.Author.Headline,
                FontSize = 12,
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = ResourceBrush("TextFillColorSecondaryBrush")
            });
        }
        Grid.SetColumn(authorMeta, 1);
        authorRow.Children.Add(authorMeta);

        if (answer.UpdatedTime > DateTimeOffset.UnixEpoch)
        {
            var date = new TextBlock
            {
                Text = $"{answer.UpdatedTime.ToLocalTime():yyyy-MM-dd}",
                Style = ResourceStyle("FeedMetadataTextStyle"),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(date, 2);
            authorRow.Children.Add(date);
        }
        content.Children.Add(authorRow);

        // 4-line excerpt scaled to user reading font size
        TextBlock? excerptBlock = null;
        var excerptText = _client.DocumentParser.ExtractPlainText(answer.RawHtml, 340);
        if (!string.IsNullOrWhiteSpace(excerptText))
        {
            var excerptSize = Math.Clamp(Math.Max(15, _settings.Current.FontSize - 1), 15, 22);
            excerptBlock = new TextBlock
            {
                Text = excerptText,
                Style = ResourceStyle("FeedExcerptTextStyle"),
                FontFamily = readingFont,
                FontSize = excerptSize,
                LineHeight = Math.Round(excerptSize * 1.62),
                MaxLines = 4
            };
            content.Children.Add(excerptBlock);
        }
        _answerTypographyBlocks.Add((authorNameBlock, excerptBlock));

        var openArea = new Border
        {
            Child = content,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            IsTapEnabled = true,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        openArea.Tapped += (_, args) =>
        {
            args.Handled = true;
            OpenAnswer(answer, index);
        };
        body.Children.Add(openArea);

        // Action bar
        var footer = new Grid { ColumnSpacing = 8 };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var votePill = new Border
        {
            Background = ResourceBrush(answer.UserVote == ZhihuVoteType.Up ? "ZhihuVotePillActiveBrush" : "ZhihuVotePillBrush"),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 5, 10, 5),
            VerticalAlignment = VerticalAlignment.Center
        };
        var voteInner = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var voteFg = answer.UserVote == ZhihuVoteType.Up
            ? new SolidColorBrush(Microsoft.UI.Colors.White)
            : ResourceBrush("ZhihuVotePillForegroundBrush");
        var voteIcon = new FluentSymbolIcon
        {
            Symbol = FluentSymbol.CaretUp,
            IconVariant = FluentIconVariant.Filled,
            FontSize = 14,
            Foreground = voteFg,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetAccessibilityView(voteIcon, AccessibilityView.Raw);
        voteInner.Children.Add(voteIcon);
        var voteCountText = FormatCount(answer.VoteupCount);
        var voteText = new TextBlock
        {
            Text = $"赞同 {voteCountText}",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = voteFg,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(voteText, answer.UserVote == ZhihuVoteType.Up ? $"已赞同，{voteCountText} 赞同" : $"赞同，{voteCountText} 赞同");
        voteInner.Children.Add(voteText);
        votePill.Child = voteInner;
        actions.Children.Add(votePill);

        var commentsCountText = FormatCount(answer.CommentCount);
        var commentsButton = CreateActionButton(FluentSymbol.Comment, $"{commentsCountText} 条评论", $"评论，{commentsCountText} 条评论");
        commentsButton.Click += async (_, _) => await ShowCommentsAsync(ZhihuContentKind.Answer, answer.Id, answer.CommentCount, commentsButton);
        actions.Children.Add(commentsButton);

        footer.Children.Add(actions);

        var readMore = new Button
        {
            Style = ResourceStyle("FluentSubtleButtonStyle"),
            Foreground = ResourceBrush("AccentFillColorDefaultBrush"),
            Padding = new Thickness(8, 4, 6, 4),
            VerticalAlignment = VerticalAlignment.Center
        };
        var readMoreRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        readMoreRow.Children.Add(new TextBlock { Text = "阅读全文", FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        var readMoreChevron = new FluentSymbolIcon { Symbol = FluentSymbol.ChevronRight, FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAccessibilityView(readMoreChevron, AccessibilityView.Raw);
        readMoreRow.Children.Add(readMoreChevron);
        readMore.Content = readMoreRow;
        AutomationProperties.SetName(readMore, $"阅读 {answer.Author.Name} 的回答全文");
        readMore.Click += (_, _) => OpenAnswer(answer, index);
        Grid.SetColumn(readMore, 1);
        footer.Children.Add(readMore);

        body.Children.Add(footer);

        var card = new Border { Style = ResourceStyle("FluentCardStyle"), Child = body };
        card.ContextFlyout = BuildAnswerContextFlyout(answer);
        card.PointerEntered += (_, _) => card.Background = ResourceBrush("ZhihuCardHoverBrush");
        card.PointerExited += (_, _) => card.Background = ResourceBrush("CardBackgroundFillColorDefaultBrush");
        return card;
    }

    private MenuFlyout BuildQuestionHeaderFlyout()
    {
        var flyout = new MenuFlyout();
        var url = $"https://www.zhihu.com/question/{_request.QuestionId}";

        var pinQuestion = new MenuFlyoutItem
        {
            Icon = new FluentSymbolIcon { Symbol = FluentSymbol.Pin }
        };
        AutomationProperties.SetAutomationId(pinQuestion, "QuestionHeader_TogglePin");
        AutomationProperties.SetAccessibilityView(pinQuestion.Icon, AccessibilityView.Raw);
        void UpdatePinQuestion()
        {
            pinQuestion.Text = _pinnedItems.IsPinned($"question:{_request.QuestionId}") ? "取消固定问题" : "固定问题到顶栏";
            AutomationProperties.SetName(pinQuestion, pinQuestion.Text);
        }
        UpdatePinQuestion();
        flyout.Opening += (_, _) => UpdatePinQuestion();
        pinQuestion.Click += (_, _) =>
        {
            var item = _detail is not null
                ? PinnedItemsService.FromQuestion(_detail)
                : PinnedItemsService.CreateFromUrl(url, QuestionTitleText.Text);
            if (item is not null) TogglePinnedItem(item);
        };
        flyout.Items.Add(pinQuestion);
        flyout.Items.Add(new MenuFlyoutSeparator());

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

        return flyout;
    }

    private MenuFlyout BuildAnswerContextFlyout(ZhihuAnswerDetail answer)
    {
        var flyout = new MenuFlyout();
        var qId = string.IsNullOrWhiteSpace(answer.QuestionId) ? _request.QuestionId : answer.QuestionId;
        var url = string.IsNullOrWhiteSpace(qId)
            ? $"https://www.zhihu.com/answer/{answer.Id}"
            : $"https://www.zhihu.com/question/{qId}/answer/{answer.Id}";
        var bookmarkTarget = ToBookmarkItem(answer);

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

        flyout.Items.Add(new MenuFlyoutSeparator());

        var bookmarkItem = new MenuFlyoutItem
        {
            Text = _bookmarks.Contains(bookmarkTarget) ? "取消收藏" : "收藏",
            Icon = new FluentSymbolIcon { Symbol = FluentSymbol.Bookmark }
        };
        bookmarkItem.Click += (_, _) =>
        {
            try
            {
                var added = _bookmarks.Toggle(bookmarkTarget);
                App.Current.MainWindow?.ShowNotice(
                    added ? "已加入本地收藏" : "已取消本地收藏",
                    added ? "可在收藏夹 · 本地阅读收藏中查看。" : "已从本地阅读收藏移除。");
            }
            catch (Exception ex) { ShowError("收藏未保存", ex); }
        };
        flyout.Items.Add(bookmarkItem);

        var pinnedItem = PinnedItemsService.FromFeedItem(bookmarkTarget);
        var pinAnswer = new MenuFlyoutItem
        {
            Text = _pinnedItems.IsPinned(pinnedItem.Id) ? "取消顶栏固定" : "固定回答到顶栏",
            Icon = new FluentSymbolIcon { Symbol = FluentSymbol.Pin }
        };
        AutomationProperties.SetAutomationId(pinAnswer, "QuestionAnswer_TogglePin");
        AutomationProperties.SetName(pinAnswer, pinAnswer.Text);
        AutomationProperties.SetAccessibilityView(pinAnswer.Icon, AccessibilityView.Raw);
        pinAnswer.Click += (_, _) => TogglePinnedItem(pinnedItem);
        flyout.Items.Add(pinAnswer);

        flyout.Opening += (_, _) =>
        {
            bookmarkItem.Text = _bookmarks.Contains(bookmarkTarget) ? "取消收藏" : "收藏";
            pinAnswer.Text = _pinnedItems.IsPinned(pinnedItem.Id) ? "取消顶栏固定" : "固定回答到顶栏";
            AutomationProperties.SetName(pinAnswer, pinAnswer.Text);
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
                AccessibilityAnnouncer.Announce(QuestionRoot, $"已取消顶栏固定：{item.Title}", "ZhihuFluent.Unpin");
            }
            else App.Current.MainWindow?.PinItemWithFeedback(item);
        }
        catch (Exception ex) { ShowError("固定栏未保存", ex); }
    }

    private ZhihuFeedItem ToBookmarkItem(ZhihuAnswerDetail answer)
    {
        var title = !string.IsNullOrWhiteSpace(_detail?.Title)
            ? _detail.Title
            : !string.IsNullOrWhiteSpace(answer.QuestionTitle) ? answer.QuestionTitle : QuestionTitleText.Text;
        var excerpt = _client.DocumentParser.ExtractPlainText(answer.RawHtml, 200);
        var qId = string.IsNullOrWhiteSpace(answer.QuestionId) ? _request.QuestionId : answer.QuestionId;
        return new ZhihuFeedItem(
            answer.Id,
            ZhihuContentKind.Answer,
            title,
            excerpt,
            answer.RawHtml,
            qId,
            answer.Id,
            answer.Author,
            answer.VoteupCount,
            answer.CommentCount,
            0,
            answer.CreatedTime,
            answer.UpdatedTime,
            Topics: answer.Topics,
            UserVote: answer.UserVote);
    }

    private void OpenAnswer(ZhihuAnswerDetail answer, int index)
    {
        var title = _detail?.Title ?? (string.IsNullOrWhiteSpace(answer.QuestionTitle) ? QuestionTitleText.Text : answer.QuestionTitle);
        App.Current.MainWindow?.NavigateToReader(new ReaderNavigationRequest(
            ZhihuContentKind.Answer,
            answer.Id,
            _request.QuestionId,
            title,
            _answers.ToArray(),
            index));
    }

    private async Task ShowCommentsAsync(ZhihuContentKind kind, string targetId, int commentCount, Control? trigger = null)
    {
        _commentsPreviousFocus = trigger ?? FocusManager.GetFocusedElement(XamlRoot) as Control;
        UpdateCommentsSheetLayout();
        CommentsOverlay.Visibility = Visibility.Visible;
        QuestionScroll.IsHitTestVisible = false;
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
        QuestionScroll.IsHitTestVisible = true;
        if (wasOpen && IsLoaded)
        {
            _commentsPreviousFocus?.Focus(FocusState.Programmatic);
            AccessibilityAnnouncer.Announce(QuestionRoot, "已关闭评论窗口", "ZhihuFluent.CommentsClose");
        }
        _commentsPreviousFocus = null;
    }

    private static Button CreateActionButton(FluentSymbol symbol, string label, string accessibleName)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var icon = new FluentSymbolIcon { Symbol = symbol, FontSize = 15, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        content.Children.Add(icon);
        content.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        var button = new Button { Content = content, Style = ResourceStyle("FeedActionButtonStyle") };
        AutomationProperties.SetName(button, accessibleName);
        return button;
    }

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
            var image = await ZhihuImageLoader.LoadAsync(url, 64, token);
            if (!token.IsCancellationRequested) avatar.ProfilePicture = image;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { }
    }

    private async void SortBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_suppressSortSelection || !_hasLoadedOnce) return;
        var nextSort = sender.SelectedItem?.Tag as string ?? "default";
        if (string.Equals(nextSort, _sortBy, StringComparison.Ordinal)) return;
        _sortBy = nextSort;
        await ReloadAnswersOnlyAsync();
    }

    private async void FollowQuestion_Click(object sender, RoutedEventArgs args)
    {
        if (string.IsNullOrWhiteSpace(_request.QuestionId)) return;
        var next = !_isFollowingQuestion;
        FollowQuestionButton.IsEnabled = false;
        try
        {
            if (!await _client.Content.SetFollowQuestionAsync(_request.QuestionId, next))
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
        if (string.IsNullOrWhiteSpace(_request.QuestionId)) return;
        var next = !_isGoodQuestion;
        GoodQuestionButton.IsEnabled = false;
        try
        {
            if (!await _client.Content.VoteGoodQuestionAsync(_request.QuestionId, next))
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
        if (string.IsNullOrWhiteSpace(_request.QuestionId)) return;
        await ShowCommentsAsync(ZhihuContentKind.Question, _request.QuestionId, _detail?.CommentCount ?? 0, QuestionCommentsButton);
    }

    private void QuestionShare_Click(object sender, RoutedEventArgs args)
    {
        if (string.IsNullOrWhiteSpace(_request.QuestionId)) return;
        var url = $"https://www.zhihu.com/question/{_request.QuestionId}";
        var title = string.IsNullOrWhiteSpace(_detail?.Title) ? QuestionTitleText.Text : _detail.Title;
        var description = _detail is not null
            ? _client.DocumentParser.ExtractPlainText(_detail.DetailHtml, 160)
            : null;
        if (!WindowsShareService.TryShare(App.Current.MainWindow, title, url, description))
            CopyLink($"{title} - 知乎\n{url}");
    }

    private void RecordQuestionHistory(ZhihuQuestionDetail detail)
    {
        var excerpt = _client.DocumentParser.ExtractPlainText(detail.DetailHtml, 200);
        if (string.IsNullOrWhiteSpace(excerpt))
            excerpt = $"{detail.AnswerCount:N0} 个回答 · {detail.FollowerCount:N0} 人关注";
        var now = DateTimeOffset.Now;
        _history.Record(new ZhihuFeedItem(
            Id: $"question:{detail.Id}",
            Kind: ZhihuContentKind.Question,
            Title: detail.Title,
            Excerpt: excerpt,
            RawHtml: detail.DetailHtml,
            QuestionId: detail.Id,
            TargetId: detail.Id,
            Author: new ZhihuUser("", "", "知乎问题", "", ""),
            VoteupCount: detail.FollowerCount,
            CommentCount: detail.AnswerCount,
            ThanksCount: 0,
            CreatedTime: now,
            UpdatedTime: now,
            Topics: detail.Topics));
    }

    private void ToggleDetail_Click(object sender, RoutedEventArgs args)
    {
        _detailExpanded = !_detailExpanded;
        RenderQuestionDetailBody();
    }

    private void BackToTop_Click(object sender, RoutedEventArgs args) =>
        QuestionScroll.ChangeView(null, 0, null, disableAnimation: false);

    private async void QuestionScroll_ViewChanged(object sender, ScrollViewerViewChangedEventArgs args)
    {
        var showTop = QuestionScroll.VerticalOffset > 320 ? Visibility.Visible : Visibility.Collapsed;
        if (BackToTopButton.Visibility != showTop)
            BackToTopButton.Visibility = showTop;
        if (QuestionScroll.ScrollableHeight > 0 &&
            QuestionScroll.VerticalOffset >= QuestionScroll.ScrollableHeight - 400 &&
            !_loading && !_isEnd && !_failed)
        {
            await LoadMoreAnswersAsync();
        }
    }

    private void QuestionRoot_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (CommentsOverlay.Visibility == Visibility.Visible) UpdateCommentsSheetLayout();
    }

    private void QuestionRoot_KeyDown(object sender, KeyRoutedEventArgs args)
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

    private async void RetryQuestion_Click(object sender, RoutedEventArgs args) => await LoadQuestionAsync();
    private async void RetryAnswers_Click(object sender, RoutedEventArgs args)
    {
        if (_answers.Count == 0) await LoadQuestionAsync();
        else await LoadMoreAnswersAsync();
    }

    private void QuestionSignIn_Click(object sender, RoutedEventArgs args) =>
        App.Current.SwitchToStartup(clearWebCookies: true, notice: "会话需要重新验证，请重新登录。");

    private void QuestionNotice_Closed(InfoBar sender, InfoBarClosedEventArgs args) =>
        QuestionNoticeHost.Visibility = Visibility.Collapsed;

    private static bool RequiresSignIn(ZhihuApiException error) =>
        error.Kind is ZhihuErrorKind.Unauthorized or ZhihuErrorKind.RiskControlChallenge ||
        error.ZhihuErrorCode == 40352;

    private void ShowError(string title, Exception error)
    {
        ShowError(title, error.Message);
        if (error is ZhihuApiException apiError && RequiresSignIn(apiError))
        {
            QuestionNotice.Title = "会话需要重新验证";
            QuestionSignInButton.Visibility = Visibility.Visible;
        }
    }

    private void ShowError(string title, string message)
    {
        QuestionSignInButton.Visibility = Visibility.Collapsed;
        QuestionRecoveryActions.Visibility = Visibility.Visible;
        QuestionNotice.Severity = InfoBarSeverity.Warning;
        QuestionNotice.Title = title;
        QuestionNotice.Message = message;
        QuestionNotice.IsOpen = true;
        QuestionNoticeHost.Visibility = Visibility.Visible;
        AccessibilityAnnouncer.Announce(QuestionNotice, $"{title}：{message}", "ZhihuFluent.QuestionError");
    }

    private void HideNotice()
    {
        QuestionNotice.IsOpen = false;
        QuestionSignInButton.Visibility = Visibility.Collapsed;
        QuestionRecoveryActions.Visibility = Visibility.Collapsed;
        QuestionNoticeHost.Visibility = Visibility.Collapsed;
    }

    private static Style ResourceStyle(string key) => (Style)Application.Current.Resources[key];
    private static Brush ResourceBrush(string key) => (Brush)Application.Current.Resources[key];
    private static string FormatCount(int count) => count >= 10000 ? $"{count / 10000d:0.#} 万" : Math.Max(0, count).ToString("N0");
}
