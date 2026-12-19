using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using ZhihuFluent.App.Rendering;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;
using FontWeights = Microsoft.UI.Text.FontWeights;

namespace ZhihuFluent.App.Controls;

public sealed partial class CommentsPaneControl : UserControl
{
    private readonly IZhihuCommentService _comments;
    private readonly IZhihuAuthService _auth;
    private CancellationTokenSource? _request;
    private ZhihuContentKind _kind;
    private string _targetId = "";
    private string? _nextUrl;
    private string? _replyId;
    private bool _busy;
    private bool _posting;
    private bool _isEnd;
    private bool _loadFailed;
    private int _totalCount;
    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);
    private readonly Dictionary<string, StackPanel> _replyHosts = new(StringComparer.Ordinal);
    public event EventHandler? CloseRequested;

    public CommentsPaneControl()
    {
        InitializeComponent();
        _comments = App.Services.GetRequiredService<IZhihuCommentService>();
        _auth = App.Services.GetRequiredService<IZhihuAuthService>();
        Loaded += (_, _) => { _auth.AuthStateChanged += OnAuthChanged; UpdateAuth(); };
        Unloaded += (_, _) => { _auth.AuthStateChanged -= OnAuthChanged; Cancel(); };
    }

    public void SetSheetMode(bool isBottomSheet) =>
        DragHandle.Visibility = isBottomSheet ? Visibility.Visible : Visibility.Collapsed;

    public void FocusCloseButton() => CloseButton.Focus(FocusState.Programmatic);

    public async Task LoadAsync(ZhihuContentKind kind, string targetId, int totalCount = 0)
    {
        Cancel();
        _request = new CancellationTokenSource();
        _kind = kind;
        _targetId = targetId;
        _nextUrl = null;
        _totalCount = Math.Max(0, totalCount);
        CommentHeader.Text = $"评论 ({_totalCount:N0})";
        _isEnd = false;
        _loadFailed = false;
        _ids.Clear();
        _replyHosts.Clear();
        CommentItems.Children.Clear();
        CommentNotice.IsOpen = false;
        EmptyText.Visibility = Visibility.Collapsed;
        CommentsEndCaption.Visibility = Visibility.Collapsed;
        RetryButton.Visibility = Visibility.Collapsed;
        CommentText.Text = "";
        ClearReply();
        CommentsScroll.ChangeView(null, 0, null, disableAnimation: true);
        await LoadMoreAsync(_request.Token);
    }

    public void Cancel()
    {
        _request?.Cancel();
        _request?.Dispose();
        _request = null;
        _busy = false;
        _posting = false;
        Busy.IsActive = false;
        Busy.Visibility = Visibility.Collapsed;
        MoreBusy.IsActive = false;
        MoreBusy.Visibility = Visibility.Collapsed;
        UpdateAuth();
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
        UpdateAuth();
        try
        {
            var page = await _comments.GetCommentsAsync(_kind, _targetId, _nextUrl, cancellationToken: token);
            token.ThrowIfCancellationRequested();
            foreach (var comment in page.Items)
                if (_ids.Add(comment.Id)) CommentItems.Children.Add(RenderComment(comment));
            _nextUrl = page.NextUrl;
            _isEnd = page.IsEnd || _nextUrl is null || page.Items.Count == 0;
            _totalCount = Math.Max(_totalCount, page.TotalCount ?? _ids.Count);
            CommentHeader.Text = $"评论 ({_totalCount:N0})";
            CommentsEndCaption.Visibility = _isEnd && _ids.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyText.Visibility = _ids.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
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
                UpdateAuth();
            }
        }
    }

    private UIElement RenderComment(ZhihuComment comment)
    {
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var avatar = new PersonPicture { Width = 28, Height = 28, DisplayName = comment.Author.Name, VerticalAlignment = VerticalAlignment.Top };
        _ = LoadAvatarAsync(avatar, comment.Author.AvatarUrl, _request?.Token ?? default);
        row.Children.Add(avatar);
        var body = new StackPanel { Spacing = 6 };
        body.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(comment.ReplyToAuthor) ? comment.Author.Name : $"{comment.Author.Name} 回复 {comment.ReplyToAuthor}",
            FontSize = 13, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap
        });
        body.Children.Add(new TextBlock
        {
            Text = comment.Content, FontSize = 14, LineHeight = 22, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
        });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(new TextBlock
        {
            Text = $"{comment.CreatedTime.ToLocalTime():MM-dd HH:mm} · 赞 {comment.LikeCount:N0}",
            FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"]
        });
        var reply = new Button
        {
            Content = "回复", Padding = new Thickness(4, 0, 4, 0),
            Style = (Style)Application.Current.Resources["FluentSubtleButtonStyle"], FontSize = 12
        };
        reply.Click += (_, _) =>
        {
            _replyId = comment.Id;
            ReplyLabel.Text = $"回复 {comment.Author.Name}";
            ReplyLabel.Visibility = Visibility.Visible;
            CancelReplyButton.Visibility = Visibility.Visible;
            CommentText.Focus(FocusState.Programmatic);
        };
        actions.Children.Add(reply);
        body.Children.Add(actions);
        var replies = new StackPanel { Spacing = 12 };
        _replyHosts[comment.Id] = replies;
        if (comment.ChildComments is { Count: > 0 })
            foreach (var nested in comment.ChildComments) replies.Children.Add(RenderComment(nested));
        if (comment.ChildCommentCount > (comment.ChildComments?.Count ?? 0))
            replies.Children.Add(new TextBlock
            {
                Text = $"共 {comment.ChildCommentCount} 条回复（当前接口返回部分回复）", FontSize = 12, TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"]
            });
        var repliesContainer = new Border
        {
            Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"], CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 10, 12, 10), Child = replies,
            Visibility = replies.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed
        };
        body.Children.Add(repliesContainer);
        Grid.SetColumn(body, 1);
        row.Children.Add(body);
        return row;
    }

    private static async Task LoadAvatarAsync(PersonPicture avatar, string? url, CancellationToken token)
    {
        try
        {
            var image = await ZhihuImageLoader.LoadAsync(url, 64, token);
            if (!token.IsCancellationRequested) avatar.ProfilePicture = image;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { /* Keep initials visible when an avatar is unavailable. */ }
    }

    private void OnAuthChanged(object? sender, ZhihuUser? user) => DispatcherQueue.TryEnqueue(UpdateAuth);
    private void UpdateAuth()
    {
        CommentText.IsEnabled = _auth.IsAuthenticated;
        PostButton.IsEnabled = _auth.IsAuthenticated && !_posting && _request is not null;
    }

    private async void Retry_Click(object sender, RoutedEventArgs args)
    {
        if (!_busy && _request is not null) await LoadMoreAsync(_request.Token);
    }

    private async void CommentsScroll_ViewChanged(object sender, ScrollViewerViewChangedEventArgs args)
    {
        if (CommentsScroll.ScrollableHeight > 0 && CommentsScroll.VerticalOffset >= CommentsScroll.ScrollableHeight - 240 &&
            !_busy && !_isEnd && !_loadFailed && _request is not null)
            await LoadMoreAsync(_request.Token);
    }

    private async void Post_Click(object sender, RoutedEventArgs args)
    {
        if (_posting || !_auth.IsAuthenticated || _request is null || string.IsNullOrWhiteSpace(CommentText.Text)) return;
        var token = _request.Token;
        var replyId = _replyId;
        _posting = true;
        PostButton.IsEnabled = false;
        try
        {
            var comment = await _comments.PostCommentAsync(_kind, _targetId, CommentText.Text.Trim(), replyId, token);
            token.ThrowIfCancellationRequested();
            if (_ids.Add(comment.Id))
            {
                if (replyId is not null && _replyHosts.TryGetValue(replyId, out var replies))
                {
                    replies.Children.Add(RenderComment(comment));
                    if (replies.Parent is Border container) container.Visibility = Visibility.Visible;
                }
                else CommentItems.Children.Insert(0, RenderComment(comment));
                _totalCount++;
                CommentHeader.Text = $"评论 ({_totalCount:N0})";
            }
            CommentText.Text = "";
            EmptyText.Visibility = Visibility.Collapsed;
            ClearReply();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) ShowError("评论发送失败", ex.Message); }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                _posting = false;
                UpdateAuth();
            }
        }
    }

    private void Close_Click(object sender, RoutedEventArgs args) => CloseRequested?.Invoke(this, EventArgs.Empty);
    private void CancelReply_Click(object sender, RoutedEventArgs args) => ClearReply();
    private void ClearReply()
    {
        _replyId = null;
        ReplyLabel.Visibility = Visibility.Collapsed;
        CancelReplyButton.Visibility = Visibility.Collapsed;
    }
    private void ShowError(string title, string message)
    {
        CommentNotice.Title = title;
        CommentNotice.Message = message;
        CommentNotice.IsOpen = true;
    }
}
