using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;

namespace ZhihuFluent.App.Services;

public static class AccessibilityAnnouncer
{
    public static void Announce(
        UIElement? element,
        string? message,
        string activityId = "ZhihuFluent.Status",
        AutomationNotificationKind kind = AutomationNotificationKind.ActionCompleted,
        AutomationNotificationProcessing processing = AutomationNotificationProcessing.ImportantMostRecent)
    {
        if (element is null || string.IsNullOrWhiteSpace(message))
            return;

        if (element is FrameworkElement fe && !fe.IsLoaded)
            return;

        try
        {
            var peer = FrameworkElementAutomationPeer.FromElement(element)
                ?? FrameworkElementAutomationPeer.CreatePeerForElement(element);
            peer?.RaiseNotificationEvent(kind, processing, message.Trim(), activityId);
        }
        catch
        {
            // Headless or detached elements may not have an active UIA peer.
        }
    }
}
