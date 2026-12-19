using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using WinRT;
using WinRT.Interop;

namespace ZhihuFluent.App.Services;

/// <summary>Opens the native Windows 11 Share Sheet for a WinUI 3 desktop window.</summary>
public static class WindowsShareService
{
    private static readonly Guid DataTransferManagerInteropIid = new("3A3DCD6C-3EAB-43DC-BCDE-45671CE800C8");
    private static readonly Guid DataTransferManagerIid = new("a5caee9b-8708-49d1-8d36-67d25a8da00c");

    private static DataTransferManager? _activeManager;
    private static TypedEventHandler<DataTransferManager, DataRequestedEventArgs>? _activeHandler;

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("3A3DCD6C-3EAB-43DC-BCDE-45671CE800C8")]
    private interface IDataTransferManagerInterop
    {
        IntPtr GetForWindow([In] IntPtr appWindow, [In] ref Guid riid);
        void ShowShareUIForWindow(IntPtr appWindow);
    }

    public static bool TryShare(Window? window, string title, string url, string? description = null)
    {
        if (window is null || string.IsNullOrWhiteSpace(url))
            return false;

        IntPtr interopAbi = IntPtr.Zero;
        IntPtr managerAbi = IntPtr.Zero;
        DataTransferManager? manager = null;
        TypedEventHandler<DataTransferManager, DataRequestedEventArgs>? handler = null;

        try
        {
            var hwnd = WindowNative.GetWindowHandle(window);
            if (hwnd == IntPtr.Zero)
                return false;

            using var factory = ActivationFactory.Get("Windows.ApplicationModel.DataTransfer.DataTransferManager");
            var hr = factory.TryAs(DataTransferManagerInteropIid, out interopAbi);
            if (hr < 0 || interopAbi == IntPtr.Zero)
                return false;

            var interop = (IDataTransferManagerInterop)Marshal.GetObjectForIUnknown(interopAbi);
            var iid = DataTransferManagerIid;
            managerAbi = interop.GetForWindow(hwnd, ref iid);
            if (managerAbi == IntPtr.Zero)
                return false;

            manager = MarshalInterface<DataTransferManager>.FromAbi(managerAbi);
            if (manager is null)
                return false;

            // Detach any stale pending handler before attaching the new one-shot handler.
            DetachActiveHandler();

            var cleanTitle = string.IsNullOrWhiteSpace(title) ? "知乎" : title.Trim();
            var cleanUrl = url.Trim();
            var cleanDescription = string.IsNullOrWhiteSpace(description) ? null : description.Trim();

            handler = (_, args) =>
            {
                try
                {
                    DetachActiveHandler();
                    var data = args.Request.Data;
                    data.Properties.Title = cleanTitle;
                    if (!string.IsNullOrWhiteSpace(cleanDescription))
                        data.Properties.Description = cleanDescription;

                    if (Uri.TryCreate(cleanUrl, UriKind.Absolute, out var uri) &&
                        uri.Scheme is "http" or "https")
                    {
                        data.SetWebLink(uri);
                    }

                    data.SetText(string.IsNullOrWhiteSpace(title)
                        ? cleanUrl
                        : $"{cleanTitle}\n{cleanUrl}");
                }
                catch
                {
                    // Never allow an unhandled exception to cross back into WinRT Share UI.
                }
            };

            _activeManager = manager;
            _activeHandler = handler;
            manager.DataRequested += handler;

            interop.ShowShareUIForWindow(hwnd);
            return true;
        }
        catch
        {
            if (manager is not null && handler is not null)
            {
                try { manager.DataRequested -= handler; } catch { }
                if (ReferenceEquals(_activeManager, manager) && ReferenceEquals(_activeHandler, handler))
                {
                    _activeManager = null;
                    _activeHandler = null;
                }
            }
            return false;
        }
        finally
        {
            if (managerAbi != IntPtr.Zero)
                Marshal.Release(managerAbi);
            if (interopAbi != IntPtr.Zero)
                Marshal.Release(interopAbi);
        }
    }

    private static void DetachActiveHandler()
    {
        var previousManager = _activeManager;
        var previousHandler = _activeHandler;
        _activeManager = null;
        _activeHandler = null;
        if (previousManager is not null && previousHandler is not null)
        {
            try { previousManager.DataRequested -= previousHandler; } catch { }
        }
    }
}
