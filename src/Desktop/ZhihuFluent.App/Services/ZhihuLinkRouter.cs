using Microsoft.UI.Xaml;
using Windows.System;
using ZhihuFluent.App.Pages;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Core.Parsing;

namespace ZhihuFluent.App.Services;

public static class ZhihuLinkRouter
{
    public static bool IsInternalZhihuUrl(string? rawUrl) =>
        ZhihuLinkParser.Parse(rawUrl).Kind != ZhihuLinkTargetKind.External;

    public static string GetLinkToolTip(string? rawUrl)
    {
        var target = ZhihuLinkParser.Parse(rawUrl);
        if (target.Kind != ZhihuLinkTargetKind.External)
            return "在应用内打开知乎内容";

        var displayUrl = !string.IsNullOrWhiteSpace(target.NormalizedUrl)
            ? target.NormalizedUrl
            : target.IdOrQuery;
        return string.IsNullOrWhiteSpace(displayUrl)
            ? "在浏览器中打开"
            : $"在浏览器中打开：{displayUrl}";
    }

    public static async Task<bool> OpenUrlAsync(string? rawUrl)
    {
        var target = ZhihuLinkParser.Parse(rawUrl);
        if (string.IsNullOrWhiteSpace(target.IdOrQuery))
            return false;

        var window = Application.Current is App app ? app.MainWindow : null;
        if (target.Kind != ZhihuLinkTargetKind.External && window is not null)
        {
            if (DispatchToWindow(window, main => TryNavigateInternal(main, target)))
                return true;
        }

        return await OpenExternalBrowserAsync(target.NormalizedUrl);
    }

    public static async Task<bool> OpenExternalBrowserAsync(string? rawUrl)
    {
        var target = ZhihuLinkParser.Parse(rawUrl);
        var resolvedUrl = !string.IsNullOrWhiteSpace(target.NormalizedUrl)
            ? target.NormalizedUrl
            : target.IdOrQuery;

        if (!Uri.TryCreate(resolvedUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https"))
        {
            return false;
        }

        try
        {
            return await Launcher.LaunchUriAsync(uri);
        }
        catch (Exception ex)
        {
            if (Application.Current is App app)
                app.MainWindow?.ShowNotice("链接无法打开", ex.Message);
            return false;
        }
    }

    private static bool DispatchToWindow(MainWindow window, Func<MainWindow, bool> action)
    {
        if (window.DispatcherQueue is { HasThreadAccess: false } dispatcher)
            return dispatcher.TryEnqueue(() => _ = action(window));

        return action(window);
    }

    private static bool TryNavigateInternal(MainWindow window, ZhihuLinkTarget target)
    {
        switch (target.Kind)
        {
            case ZhihuLinkTargetKind.Answer:
                window.NavigateToReader(new ReaderNavigationRequest(
                    ZhihuContentKind.Answer,
                    target.IdOrQuery,
                    target.SecondaryId,
                    null));
                return true;

            case ZhihuLinkTargetKind.Question:
                window.NavigateToQuestion(new QuestionNavigationRequest(target.IdOrQuery, null));
                return true;

            case ZhihuLinkTargetKind.Article:
                window.NavigateToReader(new ReaderNavigationRequest(
                    ZhihuContentKind.Article,
                    target.IdOrQuery,
                    null,
                    null));
                return true;

            case ZhihuLinkTargetKind.Search:
                window.OpenSearch(target.IdOrQuery);
                return true;

            default:
                return false;
        }
    }
}
