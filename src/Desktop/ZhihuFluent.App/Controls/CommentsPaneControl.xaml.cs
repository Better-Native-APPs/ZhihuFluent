using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using ZhihuFluent.App.Rendering;
using ZhihuFluent.App.Services;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;
using FluentSymbol = FluentIcons.Common.Symbol;
using FluentSymbolIcon = FluentIcons.WinUI.SymbolIcon;
using FontWeights = Microsoft.UI.Text.FontWeights;

namespace ZhihuFluent.App.Controls;

public sealed partial class CommentsPaneControl : UserControl
{
    private readonly IZhihuCommentService _comments;
    private readonly IZhihuDocumentParser _parser;
    private readonly NativeZhihuDocumentRenderer _renderer;
    private Task? _stickerWarmup;
    private CancellationTokenSource? _request;
    private ZhihuContentKind _kind;
    private string _targetId = "";
    private string? _segmentId;
    private Action? _onBackToAll;
    private string _orderBy = "score";
    private string? _nextUrl;
    private bool _busy;
    private bool _isEnd;
    private bool _loadFailed;
    private bool _suppressSortChange;
    private bool _isEmbeddedSidebar;
    private int _totalCount;
    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);
    public event EventHandler? CloseRequested;

    public bool IsShowingSegmentComments => !string.IsNullOrEmpty(_segmentId);

    public bool IsEmbeddedSidebar
    {
        get => _isEmbeddedSidebar;
        set => SetEmbeddedMode(value);
    }

    public CommentsPaneControl()
    {
        InitializeComponent();
        _comments = App.Services.GetRequiredService<IZhihuCommentService>();
        _parser = App.Services.GetRequiredService<IZhihuDocumentParser>();
        _renderer = App.Services.GetRequiredService<NativeZhihuDocumentRenderer>();
        Unloaded += (_, _) => Cancel();
    }

    public void SetSheetMode(bool isBottomSheet) =>
        DragHandle.Visibility = !_isEmbeddedSidebar && isBottomSheet ? Visibility.Visible : Visibility.Collapsed;

    public void SetEmbeddedMode(bool embedded)
    {
        _isEmbeddedSidebar = embedded;
        if (embedded) DragHandle.Visibility = Visibility.Collapsed;
        HeaderGrid.Padding = embedded ? new Thickness(16, 12, 12, 10) : new Thickness(20, 14, 14, 10);
        SegmentQuoteBanner.Margin = embedded ? new Thickness(16, 8, 16, 2) : new Thickness(20, 10, 20, 2);
        CommentNoticeHost.Padding = embedded ? new Thickness(16, 8, 16, 0) : new Thickness(20, 10, 20, 0);
        CommentsListPanel.Padding = embedded ? new Thickness(16, 12, 16, 20) : new Thickness(20, 16, 24, 24);
        HeaderTitleText.FontSize = embedded ? 16 : 20;
        HeaderTitleText.FontWeight = FontWeights.SemiBold;
        CloseButtonIcon.Symbol = embedded ? FluentSymbol.PanelRightContract : FluentSymbol.Dismiss;
        ToolTipService.SetToolTip(CloseButton, embedded ? "收起评论栏" : "关闭 (Esc)");
        AutomationProperties.SetName(CloseButton, embedded ? "收起评论栏" : "关闭评论");
        UpdateCountLabel();
    }

    public void SetContextSubtitle(string? subtitle)
    {
        TargetSubtitleText.Text = subtitle ?? "";
        TargetSubtitleText.Visibility = string.IsNullOrWhiteSpace(subtitle) ? Visibility.Collapsed : Visibility.Visible;
    }

    public bool IsDisplayingTarget(ZhihuContentKind kind, string targetId) =>
        _kind == kind &&
        string.Equals(_targetId, targetId, StringComparison.Ordinal) &&
        string.IsNullOrEmpty(_segmentId) &&
        !_loadFailed;

    public void Clear()
    {
        Cancel();
        _targetId = "";
        _segmentId = null;
        _onBackToAll = null;
        _totalCount = 0;
        _nextUrl = null;
        _isEnd = false;
        _loadFailed = false;
        _ids.Clear();
        CommentItems.Children.Clear();
        HideNotice();
        SegmentQuoteText.Text = "";
        SegmentQuoteBanner.Visibility = Visibility.Collapsed;
        EmptyText.Text = "暂无评论";
        EmptyText.Visibility = Visibility.Collapsed;
        CommentsEndCaption.Visibility = Visibility.Collapsed;
        RetryButton.Visibility = Visibility.Collapsed;
        SetContextSubtitle(null);
        UpdateCountLabel();
    }

    public void FocusCloseButton() => CloseButton.Focus(FocusState.Programmatic);

    public async Task LoadAsync(ZhihuContentKind kind, string targetId, int totalCount = 0)
    {
        _kind = kind;
        _targetId = targetId;
        _segmentId = null;
        _onBackToAll = null;
        SegmentQuoteText.Text = "";
        SegmentQuoteBanner.Visibility = Visibility.Collapsed;
        EmptyText.Text = "暂无评论";
        _totalCount = Math.Max(0, totalCount);
        _orderBy = "score";
        _suppressSortChange = true;
        SortBar.SelectedItem = SortScoreItem;
        _suppressSortChange = false;
        await ReloadAsync();
    }

    public async Task LoadSegmentAsync(
        ZhihuContentKind targetKind,
        string targetId,
        string segmentId,
        string quotedText,
        int expectedCount = 0,
        Action? onBackToAll = null)
    {
        _kind = targetKind;
        _targetId = targetId;
        _segmentId = segmentId;
        _onBackToAll = onBackToAll;
        _totalCount = Math.Max(0, expectedCount);
        _orderBy = "score";
        _suppressSortChange = true;
        SortBar.SelectedItem = SortScoreItem;
        _suppressSortChange = false;
        var cleanQuote = string.IsNullOrWhiteSpace(quotedText) ? "划线内容" : quotedText.Trim();
        SegmentQuoteText.Text = $"「{cleanQuote}」";
        SegmentQuoteBanner.Visibility = Visibility.Visible;
        EmptyText.Text = "暂无划线评论";
        await ReloadAsync();
    }

    private async Task ReloadAsync()
    {
        Cancel();
        if (string.IsNullOrWhiteSpace(_targetId)) return;
        _request = new CancellationTokenSource();
        var token = _request.Token;
        _stickerWarmup = App.Services.GetRequiredService<ZhihuStickerService>().WarmAsync(token);
        _nextUrl = null;
        _isEnd = false;
        _loadFailed = false;
        _ids.Clear();
        CommentItems.Children.Clear();
        HideNotice();
        EmptyText.Visibility = Visibility.Collapsed;
        CommentsEndCaption.Visibility = Visibility.Collapsed;
        RetryButton.Visibility = Visibility.Collapsed;
        UpdateCountLabel();
        CommentsScroll.ChangeView(null, 0, null, disableAnimation: true);
        await LoadMoreAsync(token);
    }

    public void Cancel()
    {
        _request?.Cancel();
        _request?.Dispose();
        _request = null;
        _busy = false;
        Busy.IsActive = false;
        Busy.Visibility = Visibility.Collapsed;
        MoreBusy.IsActive = false;
        MoreBusy.Visibility = Visibility.Collapsed;
    }

    private async Task LoadMoreAsync(CancellationToken token)
    {
        if (_busy || _isEnd || token.IsCancellationRequested) return;
        _busy = true;
        _loadFailed = false;
        RetryButton.Visibility = Visibility.Collapsed;
        var initial = _ids.Count == 0;
        Busy.IsActive = initial;
        Busy.Visibility = initial ? Visibility.Visible : Visibility.Collapsed;
        MoreBusy.IsActive = !initial;
        MoreBusy.Visibility = initial ? Visibility.Collapsed : Visibility.Visible;
        try
        {
            var page = !string.IsNullOrEmpty(_segmentId)
                ? await _comments.GetSegmentCommentsAsync(_kind, _targetId, _segmentId, _nextUrl, limit: 20, orderBy: _orderBy, cancellationToken: token)
                : await _comments.GetCommentsAsync(_kind, _targetId, _nextUrl, limit: 20, orderBy: _orderBy, cancellationToken: token);
            token.ThrowIfCancellationRequested();
            foreach (var comment in page.Items)
            {
                if (_ids.Add(comment.Id))
                {
                    if (CommentItems.Children.Count > 0)
                    {
                        var divider = new Border
                        {
                            Height = 1,
                            Background = ResourceBrush("DividerStrokeColorDefaultBrush"),
                            Opacity = 0.65
                        };
                        AutomationProperties.SetAccessibilityView(divider, AccessibilityView.Raw);
                        CommentItems.Children.Add(divider);
                    }
                    CommentItems.Children.Add(RenderComment(comment, isChild: false, token));
                }
            }
            _nextUrl = page.NextUrl;
            _isEnd = page.IsEnd || _nextUrl is null || page.Items.Count == 0;
            _totalCount = Math.Max(_totalCount, page.TotalCount ?? _ids.Count);
            UpdateCountLabel();
            CommentsEndCaption.Visibility = _isEnd && _ids.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyText.Visibility = _ids.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (initial)
            {
                AccessibilityAnnouncer.Announce(
                    this,
                    _ids.Count == 0 ? EmptyText.Text : $"已加载 {_ids.Count} 条评论",
                    "ZhihuFluent.CommentsLoaded");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                _loadFailed = true;
                RetryButton.Visibility = Visibility.Visible;
                ShowError("评论加载失败", ex.Message);
            }
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                _busy = false;
                Busy.IsActive = false;
                Busy.Visibility = Visibility.Collapsed;
                MoreBusy.IsActive = false;
                MoreBusy.Visibility = Visibility.Collapsed;
            }
        }
    }

    private UIElement RenderComment(ZhihuComment comment, bool isChild, CancellationToken token)
    {
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var avatarSize = isChild ? 24 : 28;
        var avatar = new PersonPicture
        {
            Width = avatarSize,
            Height = avatarSize,
            DisplayName = comment.Author.Name,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0)
        };
        AutomationProperties.SetAccessibilityView(avatar, AccessibilityView.Raw);
        _ = LoadAvatarAsync(avatar, comment.Author.AvatarUrl, token);
        row.Children.Add(avatar);

        var body = new StackPanel { Spacing = 6 };

        var header = new RichTextBlock
        {
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        var names = new Paragraph();
        var authorName = new Run { Text = comment.Author.Name };
        if (string.IsNullOrWhiteSpace(comment.Author.UrlToken))
            names.Inlines.Add(authorName);
        else
        {
            var authorUrl = $"https://www.zhihu.com/people/{Uri.EscapeDataString(comment.Author.UrlToken)}";
            var authorLink = new Hyperlink
            {
                Foreground = ResourceBrush("TextFillColorPrimaryBrush"),
                UnderlineStyle = UnderlineStyle.None
            };
            authorLink.Inlines.Add(authorName);
            authorLink.Click += (_, _) => _ = ZhihuLinkRouter.OpenUrlAsync(authorUrl);
            names.Inlines.Add(authorLink);
        }
        if (!string.IsNullOrWhiteSpace(comment.ReplyToAuthor))
        {
            var chevron = new FluentSymbolIcon
            {
                Symbol = FluentSymbol.ChevronRight,
                FontSize = 11,
                Foreground = ResourceBrush("TextFillColorTertiaryBrush"),
                Margin = new Thickness(6, 0, 6, 0)
            };
            AutomationProperties.SetAccessibilityView(chevron, AccessibilityView.Raw);
            names.Inlines.Add(new InlineUIContainer { Child = chevron });
            names.Inlines.Add(new Run
            {
                Text = comment.ReplyToAuthor,
                Foreground = ResourceBrush("TextFillColorSecondaryBrush")
            });
        }
        header.Blocks.Add(names);
        body.Children.Add(header);

        // Rich comment content (inline images, links, bold text, breaks)
        var raw = !string.IsNullOrWhiteSpace(comment.RawHtml) ? comment.RawHtml : comment.Content;
        var parsed = _parser.Parse(raw);
        if (parsed.Blocks.Count > 0)
        {
            var commentContent = new Border { Child = _renderer.RenderCompact(parsed, fontSize: 14) };
            body.Children.Add(commentContent);
            if (raw.Contains('[') && _stickerWarmup is { IsCompleted: false } warmup)
                _ = RefreshCommentStickersAsync(commentContent, parsed, warmup, token);
        }
        else if (!string.IsNullOrWhiteSpace(comment.Content))
        {
            body.Children.Add(new TextBlock
            {
                Text = comment.Content,
                FontSize = 14,
                LineHeight = 22,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            });
        }

        // Metadata row: timestamp + IP location + like icon & count
        var meta = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
        var timeText = FormatTime(comment.CreatedTime);
        var ipText = string.IsNullOrWhiteSpace(comment.IpLocation) ? "" : comment.IpLocation.Trim();
        var timeAndIp = (string.IsNullOrEmpty(timeText), string.IsNullOrEmpty(ipText)) switch
        {
            (false, false) => $"{timeText} · {ipText}",
            (false, true) => timeText,
            (true, false) => ipText,
            _ => ""
        };
        if (!string.IsNullOrEmpty(timeAndIp))
        {
            meta.Children.Add(new TextBlock
            {
                Text = timeAndIp,
                FontSize = 12,
                Foreground = ResourceBrush("TextFillColorTertiaryBrush"),
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        var likeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        var likeIcon = new FluentSymbolIcon
        {
            Symbol = FluentSymbol.ThumbLike,
            FontSize = 13,
            Foreground = ResourceBrush("TextFillColorTertiaryBrush"),
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetAccessibilityView(likeIcon, AccessibilityView.Raw);
        likeRow.Children.Add(likeIcon);
        var likeText = new TextBlock
        {
            Text = FormatCount(comment.LikeCount),
            FontSize = 12,
            Foreground = ResourceBrush("TextFillColorTertiaryBrush"),
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(likeText, $"{FormatCount(comment.LikeCount)} 赞");
        likeRow.Children.Add(likeText);
        meta.Children.Add(likeRow);
        body.Children.Add(meta);

        // Child replies container (root comments only)
        if (!isChild)
        {
            var childCount = comment.ChildCommentCount;
            var initialChildren = comment.ChildComments ?? [];
            if (initialChildren.Count > 0 || childCount > 0)
            {
                var childIds = new HashSet<string>(StringComparer.Ordinal);
                var repliesStack = new StackPanel { Spacing = 12 };
                foreach (var child in initialChildren)
                {
                    if (childIds.Add(child.Id))
                        repliesStack.Children.Add(RenderComment(child, isChild: true, token));
                }

                if (childCount > initialChildren.Count)
                {
                    var expandHost = new StackPanel { Spacing = 6 };
                    var expandButton = new Button
                    {
                        Style = ResourceStyle("FluentSubtleButtonStyle"),
                        Foreground = ResourceBrush("AccentTextFillColorPrimaryBrush"),
                        CornerRadius = new CornerRadius(4),
                        Padding = new Thickness(6, 4, 6, 4),
                        HorizontalAlignment = HorizontalAlignment.Left,
                        FontSize = 12
                    };
                    var expandLabel = new TextBlock
                    {
                        Text = $"展开全部 {childCount:N0} 条回复",
                        FontSize = 12,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    var expandRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
                    expandRow.Children.Add(expandLabel);
                    var expandChevron = new FluentSymbolIcon { Symbol = FluentSymbol.ChevronDown, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
                    AutomationProperties.SetAccessibilityView(expandChevron, AccessibilityView.Raw);
                    expandRow.Children.Add(expandChevron);
                    expandButton.Content = expandRow;
                    AutomationProperties.SetName(expandButton, $"展开 {comment.Author.Name} 的全部 {childCount:N0} 条回复");

                    string? childNextUrl = null;
                    var childLoading = false;
                    expandButton.Click += async (_, _) =>
                    {
                        if (childLoading || token.IsCancellationRequested) return;
                        childLoading = true;
                        expandButton.IsEnabled = false;
                        expandLabel.Text = "正在加载回复…";
                        AutomationProperties.SetName(expandButton, "正在加载回复");
                        try
                        {
                            var childPage = await _comments.GetChildCommentsAsync(comment.Id, childNextUrl, limit: 20, cancellationToken: token);
                            token.ThrowIfCancellationRequested();
                            var insertIndex = repliesStack.Children.IndexOf(expandHost);
                            if (insertIndex < 0) insertIndex = repliesStack.Children.Count;
                            var addedCount = 0;
                            foreach (var child in childPage.Items)
                            {
                                if (childIds.Add(child.Id))
                                {
                                    repliesStack.Children.Insert(insertIndex++, RenderComment(child, isChild: true, token));
                                    addedCount++;
                                }
                            }
                            childNextUrl = childPage.NextUrl;
                            var remaining = Math.Max(0, (childPage.TotalCount ?? childCount) - childIds.Count);
                            if (childPage.IsEnd || string.IsNullOrEmpty(childNextUrl) || childPage.Items.Count == 0)
                            {
                                repliesStack.Children.Remove(expandHost);
                                AccessibilityAnnouncer.Announce(this, $"已展开全部回复，新增 {addedCount} 条", "ZhihuFluent.RepliesLoaded");
                            }
                            else
                            {
                                var nextLabel = remaining > 0 ? $"继续展开剩余 {remaining:N0} 条回复" : "加载更多回复";
                                expandLabel.Text = nextLabel;
                                AutomationProperties.SetName(expandButton, nextLabel);
                                expandButton.IsEnabled = true;
                                AccessibilityAnnouncer.Announce(this, $"已加载 {addedCount} 条回复", "ZhihuFluent.RepliesLoaded");
                            }
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                        catch (Exception ex)
                        {
                            if (!token.IsCancellationRequested)
                            {
                                expandLabel.Text = "加载回复失败，点击重试";
                                AutomationProperties.SetName(expandButton, "加载回复失败，点击重试");
                                expandButton.IsEnabled = true;
                                ShowError("回复加载失败", ex.Message);
                            }
                        }
                        finally { childLoading = false; }
                    };

                    expandHost.Children.Add(expandButton);
                    repliesStack.Children.Add(expandHost);
                }

                body.Children.Add(new Border
                {
                    Background = ResourceBrush("CardBackgroundFillColorDefaultBrush"),
                    BorderBrush = ResourceBrush("CardStrokeColorDefaultBrush"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(12, 10, 12, 10),
                    Margin = new Thickness(0, 4, 0, 0),
                    Child = repliesStack
                });
            }
        }

        Grid.SetColumn(body, 1);
        row.Children.Add(body);
        return row;
    }

    private async Task RefreshCommentStickersAsync(Border host, ZhihuDocument document, Task warmup, CancellationToken token)
    {
        try
        {
            await warmup;
            if (!token.IsCancellationRequested && App.Services.GetRequiredService<ZhihuStickerService>().HasLoaded)
                host.Child = _renderer.RenderCompact(document, fontSize: 14);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void UpdateCountLabel()
    {
        if (_totalCount > 0)
        {
            CommentCountText.Text = FormatCount(_totalCount);
            AutomationProperties.SetName(CommentCountText, $"共 {_totalCount:N0} 条评论");
            CommentCountText.Visibility = Visibility.Visible;
        }
        else
        {
            CommentCountText.Text = "";
            AutomationProperties.SetName(CommentCountText, "");
            CommentCountText.Visibility = Visibility.Collapsed;
        }
    }

    private static string FormatTime(DateTimeOffset time)
    {
        if (time <= DateTimeOffset.UnixEpoch) return "";
        var local = time.ToLocalTime();
        return local.Year == DateTimeOffset.Now.Year
            ? $"{local:MM-dd HH:mm}"
            : $"{local:yyyy-MM-dd}";
    }

    private static string FormatCount(int count) => count >= 10000 ? $"{count / 10000d:0.#}万" : Math.Max(0, count).ToString("N0");
    private static Style ResourceStyle(string key) => (Style)Application.Current.Resources[key];
    private static Brush ResourceBrush(string key) => (Brush)Application.Current.Resources[key];

    private static async Task LoadAvatarAsync(PersonPicture avatar, string? url, CancellationToken token)
    {
        try
        {
            var image = await ZhihuImageLoader.LoadAsync(url, 64, token);
            if (!token.IsCancellationRequested) avatar.ProfilePicture = image;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { /* Initials remain visible when avatar download fails. */ }
    }

    private async void SortBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_suppressSortChange || sender.SelectedItem?.Tag is not string order || order == _orderBy) return;
        _orderBy = order;
        await ReloadAsync();
    }

    private async void Retry_Click(object sender, RoutedEventArgs args)
    {
        if (!_busy && _request is not null) await LoadMoreAsync(_request.Token);
    }

    private async void CommentsScroll_ViewChanged(object sender, ScrollViewerViewChangedEventArgs args)
    {
        if (CommentsScroll.ScrollableHeight > 0 &&
            CommentsScroll.VerticalOffset >= CommentsScroll.ScrollableHeight - 280 &&
            !_busy && !_isEnd && !_loadFailed && _request is not null)
        {
            await LoadMoreAsync(_request.Token);
        }
    }

    private async void BackToAllComments_Click(object sender, RoutedEventArgs args)
    {
        var callback = _onBackToAll;
        _segmentId = null;
        _onBackToAll = null;
        SegmentQuoteText.Text = "";
        SegmentQuoteBanner.Visibility = Visibility.Collapsed;
        EmptyText.Text = "暂无评论";
        if (callback is not null)
        {
            callback();
        }
        else if (!string.IsNullOrWhiteSpace(_targetId))
        {
            _totalCount = 0;
            await ReloadAsync();
        }
    }

    private void Close_Click(object sender, RoutedEventArgs args) => CloseRequested?.Invoke(this, EventArgs.Empty);

    private void CommentNotice_Closed(InfoBar sender, InfoBarClosedEventArgs args) =>
        CommentNoticeHost.Visibility = Visibility.Collapsed;

    private void ShowError(string title, string message)
    {
        CommentNotice.Title = title;
        CommentNotice.Message = message;
        CommentNotice.IsOpen = true;
        CommentNoticeHost.Visibility = Visibility.Visible;
        AccessibilityAnnouncer.Announce(CommentNotice, $"{title}：{message}", "ZhihuFluent.CommentsError");
    }

    private void HideNotice()
    {
        CommentNotice.IsOpen = false;
        CommentNoticeHost.Visibility = Visibility.Collapsed;
    }
}
