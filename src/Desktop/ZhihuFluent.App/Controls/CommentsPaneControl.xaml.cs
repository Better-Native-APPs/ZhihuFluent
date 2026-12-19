using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;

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
    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);
    public event EventHandler? CloseRequested;

    public CommentsPaneControl()
    {
        InitializeComponent();
        _comments = App.Services.GetRequiredService<IZhihuCommentService>();
        _auth = App.Services.GetRequiredService<IZhihuAuthService>();
        Loaded += (_, _) => { _auth.AuthStateChanged += OnAuthChanged; UpdateAuth(); };
        Unloaded += (_, _) => { _auth.AuthStateChanged -= OnAuthChanged; Cancel(); };
    }

    public async Task LoadAsync(ZhihuContentKind kind, string targetId)
    {
        Cancel();
        _request = new CancellationTokenSource();
        _kind = kind;
        _targetId = targetId;
        _nextUrl = null;
        _ids.Clear();
        CommentItems.Children.Clear();
        CommentNotice.IsOpen = false;
        EmptyText.Visibility = Visibility.Collapsed;
        ClearReply();
        await LoadMoreAsync(_request.Token);
    }

    public void Cancel()
    {
        _request?.Cancel();
        _request?.Dispose();
        _request = null;
        _busy = false;
        Busy.IsActive = false;
    }

    private async Task LoadMoreAsync(CancellationToken token)
    {
        _busy = true;
        Busy.IsActive = true;
        MoreButton.IsEnabled = false;
        UpdateAuth();
        try
        {
            var page = await _comments.GetCommentsAsync(_kind, _targetId, _nextUrl, cancellationToken: token);
            token.ThrowIfCancellationRequested();
            foreach (var comment in page.Items)
                if (_ids.Add(comment.Id)) CommentItems.Children.Add(RenderComment(comment, child: false));
            _nextUrl = page.NextUrl;
            MoreButton.Visibility = !page.IsEnd && _nextUrl is not null ? Visibility.Visible : Visibility.Collapsed;
            EmptyText.Visibility = _ids.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) ShowError("评论加载失败", ex.Message); }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                _busy = false;
                Busy.IsActive = false;
                MoreButton.IsEnabled = true;
                UpdateAuth();
            }
        }
    }

    private UIElement RenderComment(ZhihuComment comment, bool child)
    {
        var body = new StackPanel { Spacing = 6, Margin = new Thickness(child ? 16 : 0, 0, 0, 0) };
        body.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(comment.ReplyToAuthor) ? comment.Author.Name : $"{comment.Author.Name} 回复 {comment.ReplyToAuthor}",
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"], TextWrapping = TextWrapping.Wrap
        });
        body.Children.Add(new TextBlock { Text = comment.Content, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(new TextBlock { Text = $"{comment.CreatedTime.ToLocalTime():MM-dd HH:mm} · 赞 {comment.LikeCount}", FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        var reply = new HyperlinkButton { Content = "回复", Padding = new Thickness(4, 0, 4, 0) };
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
        if (comment.ChildComments is { Count: > 0 })
            foreach (var nested in comment.ChildComments) body.Children.Add(RenderComment(nested, child: true));
        if (comment.ChildCommentCount > (comment.ChildComments?.Count ?? 0))
            body.Children.Add(new TextBlock
            {
                Text = $"共 {comment.ChildCommentCount} 条回复（当前接口返回部分回复）", FontSize = 12, TextWrapping = TextWrapping.Wrap
            });
        return body;
    }

    private void OnAuthChanged(object? sender, ZhihuUser? user) => DispatcherQueue.TryEnqueue(UpdateAuth);
    private void UpdateAuth()
    {
        LoginButton.Visibility = _auth.IsAuthenticated ? Visibility.Collapsed : Visibility.Visible;
        PostButton.IsEnabled = _auth.IsAuthenticated && !_busy;
    }

    private async void More_Click(object sender, RoutedEventArgs args)
    {
        if (!_busy && _request is not null) await LoadMoreAsync(_request.Token);
    }

    private async void Post_Click(object sender, RoutedEventArgs args)
    {
        if (!_auth.IsAuthenticated || _request is null || string.IsNullOrWhiteSpace(CommentText.Text)) return;
        var token = _request.Token;
        PostButton.IsEnabled = false;
        try
        {
            var comment = await _comments.PostCommentAsync(_kind, _targetId, CommentText.Text.Trim(), _replyId, token);
            token.ThrowIfCancellationRequested();
            if (_ids.Add(comment.Id)) CommentItems.Children.Insert(0, RenderComment(comment, child: _replyId is not null));
            CommentText.Text = "";
            EmptyText.Visibility = Visibility.Collapsed;
            ClearReply();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) ShowError("评论发送失败", ex.Message); }
        finally { if (!token.IsCancellationRequested) UpdateAuth(); }
    }

    private async void Login_Click(object sender, RoutedEventArgs args)
    {
        try { if (App.Current.MainWindow is { } window) await window.ShowLoginAsync(); }
        catch (Exception ex) { ShowError("登录失败", ex.Message); }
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
