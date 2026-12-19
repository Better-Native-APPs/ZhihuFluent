using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using ZhihuFluent.App.Services;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;

namespace ZhihuFluent.App.Pages;

public sealed partial class SettingsPage : Page
{
    private const byte DefaultCharSet = 1;

    private static readonly string[] PreferredReadingFonts =
    [
        "Microsoft YaHei", "微软雅黑",
        "Microsoft YaHei UI", "微软雅黑 UI",
        "Noto Sans SC", "Noto Sans CJK SC",
        "Source Han Sans SC", "思源黑体", "思源黑体 CN",
        "Source Han Serif SC", "思源宋体", "思源宋体 CN",
        "LXGW WenKai", "LXGW WenKai Screen", "霞鹜文楷", "霞鹜文楷 屏幕阅读版",
        "PingFang SC", "苹方-简",
        "HarmonyOS Sans SC",
        "MiSans",
        "Sarasa Gothic SC", "更纱黑体 SC",
        "DengXian", "等线",
        "SimSun", "宋体",
        "NSimSun", "新宋体",
        "KaiTi", "楷体",
        "FangSong", "仿宋",
        "STSong", "华文宋体",
        "STKaiti", "华文楷体",
        "SimHei", "黑体",
        "Segoe UI Variable Text", "Segoe UI",
        "Georgia"
    ];

    private static readonly Dictionary<string, string> FontAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SimSun"] = "宋体",
        ["宋体"] = "SimSun",
        ["NSimSun"] = "新宋体",
        ["新宋体"] = "NSimSun",
        ["Microsoft YaHei"] = "微软雅黑",
        ["微软雅黑"] = "Microsoft YaHei",
        ["Microsoft YaHei UI"] = "微软雅黑 UI",
        ["微软雅黑 UI"] = "Microsoft YaHei UI",
        ["KaiTi"] = "楷体",
        ["楷体"] = "KaiTi",
        ["FangSong"] = "仿宋",
        ["仿宋"] = "FangSong",
        ["DengXian"] = "等线",
        ["等线"] = "DengXian",
        ["SimHei"] = "黑体",
        ["黑体"] = "SimHei"
    };

    private readonly AppSettingsService _settings;
    private readonly IZhihuAuthService _auth;
    private bool _loading = true;
    private bool _fontsPopulated;

    public SettingsPage()
    {
        InitializeComponent();
        _settings = App.Services.GetRequiredService<AppSettingsService>();
        _auth = App.Services.GetRequiredService<IZhihuAuthService>();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        _settings.Changed += OnSettingsChanged;
        _auth.AuthStateChanged += OnAuthChanged;
        EnsureFontFamilyItems();
        ReadSettings();
        UpdateAccount();
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        _settings.Changed -= OnSettingsChanged;
        _auth.AuthStateChanged -= OnAuthChanged;
    }

    private void OnSettingsChanged(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(ReadSettings);
    private void OnAuthChanged(object? sender, ZhihuUser? user) => DispatcherQueue.TryEnqueue(UpdateAccount);

    private void EnsureFontFamilyItems()
    {
        if (_fontsPopulated) return;
        _fontsPopulated = true;

        var installed = EnumerateInstalledFontFamilies();
        var installedLookup = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in installed)
            installedLookup.TryAdd(name, name);

        FontFamilyCombo.Items.Clear();
        FontFamilyCombo.Items.Add(new ComboBoxItem
        {
            Content = "跟随系统（默认）",
            Tag = "",
            FontFamily = new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI")
        });

        var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var curated = new List<string>();
        foreach (var preferred in PreferredReadingFonts)
        {
            if (installedLookup.TryGetValue(preferred, out var exactName) && added.Add(exactName))
                curated.Add(exactName);
        }

        foreach (var fontName in curated)
            FontFamilyCombo.Items.Add(CreateFontComboItem(fontName));

        var remaining = installed
            .Where(name => added.Add(name))
            .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();

        if (curated.Count > 0 && remaining.Length > 0)
        {
            FontFamilyCombo.Items.Add(new ComboBoxItem
            {
                Content = "── 其他已安装字体 ──",
                Tag = null,
                IsEnabled = false,
                IsHitTestVisible = false,
                FontSize = 11,
                Opacity = 0.6
            });
        }

        foreach (var fontName in remaining)
            FontFamilyCombo.Items.Add(CreateFontComboItem(fontName));
    }

    private static ComboBoxItem CreateFontComboItem(string fontName) => new()
    {
        Content = fontName,
        Tag = fontName,
        FontFamily = new FontFamily(fontName)
    };

    private void SelectFontFamilyItem(string fontFamily)
    {
        var target = (fontFamily ?? "").Trim();
        ComboBoxItem? match = null;

        foreach (var item in FontFamilyCombo.Items)
        {
            if (item is ComboBoxItem { Tag: string tag } comboItem &&
                string.Equals(tag, target, StringComparison.OrdinalIgnoreCase))
            {
                match = comboItem;
                break;
            }
        }

        if (match is null && !string.IsNullOrEmpty(target) && FontAliases.TryGetValue(target, out var alias))
        {
            foreach (var item in FontFamilyCombo.Items)
            {
                if (item is ComboBoxItem { Tag: string tag } comboItem &&
                    string.Equals(tag, alias, StringComparison.OrdinalIgnoreCase))
                {
                    match = comboItem;
                    break;
                }
            }
        }

        if (match is null && !string.IsNullOrEmpty(target))
        {
            match = CreateFontComboItem(target);
            FontFamilyCombo.Items.Insert(1, match);
        }

        FontFamilyCombo.SelectedItem = match ?? FontFamilyCombo.Items.FirstOrDefault();
    }

    private void UpdateTypographyPreview(AppSettings settings)
    {
        TypographyPreviewText.FontFamily = AppSettingsService.ResolveReadingFontFamily(settings);
        TypographyPreviewText.FontSize = settings.FontSize;
        TypographyPreviewText.LineHeight = settings.LineHeight;
    }

    private void ReadSettings()
    {
        _loading = true;
        EnsureFontFamilyItems();
        var settings = _settings.Current;
        ThemeCombo.SelectedIndex = (int)settings.ThemeMode;
        SelectFontFamilyItem(settings.FontFamily);
        FontSizeBox.Value = settings.FontSize;
        LineHeightBox.Value = settings.LineHeight;
        ReadingWidthBox.Value = settings.ReadingWidth;
        CollapseImagesSwitch.IsOn = settings.CollapseImagesByDefault;
        TraySwitch.IsOn = settings.MinimizeToTrayOnClose;
        ToastSwitch.IsOn = settings.EnableToastNotifications;
        PollIntervalBox.Value = settings.PollIntervalMinutes;
        UpdateTypographyPreview(settings);
        _loading = false;
    }

    private void UpdateAccount()
    {
        var user = _auth.CurrentUser;
        AccountCard.Header = user?.Name ?? "我的账号";
        var status = _auth.IsAuthenticated ? "会话状态：已登录" : "会话状态：需要重新登录";
        AccountCard.Description = string.IsNullOrWhiteSpace(user?.Headline)
            ? status : $"{user.Headline}\n{status}";
    }

    private void SettingsControl_Changed(object sender, RoutedEventArgs args) => SaveSettings();
    private void NumberBox_Changed(NumberBox sender, NumberBoxValueChangedEventArgs args) => SaveSettings();

    private void SaveSettings()
    {
        if (_loading || ThemeCombo.SelectedIndex < 0 ||
            !double.IsFinite(FontSizeBox.Value) || !double.IsFinite(LineHeightBox.Value) ||
            !double.IsFinite(ReadingWidthBox.Value) || !double.IsFinite(PollIntervalBox.Value)) return;

        var selectedFont = FontFamilyCombo.SelectedItem is ComboBoxItem { Tag: string tag }
            ? tag
            : _settings.Current.FontFamily;

        try
        {
            _settings.Update(_settings.Current with
            {
                ThemeMode = (ThemeMode)ThemeCombo.SelectedIndex,
                FontFamily = selectedFont,
                UseSerifFont = false,
                FontSize = FontSizeBox.Value,
                LineHeight = LineHeightBox.Value,
                ReadingWidth = ReadingWidthBox.Value,
                CollapseImagesByDefault = CollapseImagesSwitch.IsOn,
                MinimizeToTrayOnClose = TraySwitch.IsOn,
                EnableToastNotifications = ToastSwitch.IsOn,
                PollIntervalMinutes = (int)PollIntervalBox.Value
            });
            UpdateTypographyPreview(_settings.Current);
            CloseNotice();
        }
        catch (Exception ex) { ShowNotice("设置未保存", ex.Message, InfoBarSeverity.Error); }
    }

    private static IReadOnlyList<string> EnumerateInstalledFontFamilies()
    {
        var fonts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hdc = GetDC(IntPtr.Zero);
        if (hdc != IntPtr.Zero)
        {
            try
            {
                var logfont = new LOGFONTW
                {
                    lfCharSet = DefaultCharSet,
                    lfFaceName = ""
                };
                EnumFontFamExProc callback = (lpelfe, _, _, _) =>
                {
                    var lf = Marshal.PtrToStructure<LOGFONTW>(lpelfe);
                    if (!string.IsNullOrWhiteSpace(lf.lfFaceName) && !lf.lfFaceName.StartsWith('@'))
                        fonts.Add(lf.lfFaceName.Trim());
                    return 1;
                };
                EnumFontFamiliesExW(hdc, ref logfont, callback, IntPtr.Zero, 0);
                GC.KeepAlive(callback);
            }
            catch
            {
                // Fall back to an empty list if GDI enumeration fails on an unusual host.
            }
            finally
            {
                ReleaseDC(IntPtr.Zero, hdc);
            }
        }
        return fonts.ToArray();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct LOGFONTW
    {
        public int lfHeight;
        public int lfWidth;
        public int lfEscapement;
        public int lfOrientation;
        public int lfWeight;
        public byte lfItalic;
        public byte lfUnderline;
        public byte lfStrikeOut;
        public byte lfCharSet;
        public byte lfOutPrecision;
        public byte lfClipPrecision;
        public byte lfQuality;
        public byte lfPitchAndFamily;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string lfFaceName;
    }

    private delegate int EnumFontFamExProc(IntPtr lpelfe, IntPtr lpntme, uint fontType, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern int EnumFontFamiliesExW(
        IntPtr hdc,
        ref LOGFONTW lpLogfont,
        EnumFontFamExProc lpProc,
        IntPtr lParam,
        uint dwFlags);

    private async void RefreshSession_Click(object sender, RoutedEventArgs args)
    {
        RefreshSessionButton.IsEnabled = false;
        SignOutButton.IsEnabled = false;
        try
        {
            var refreshed = await _auth.RefreshSessionAsync();
            UpdateAccount();
            ShowNotice(
                "登录状态",
                refreshed ? "登录状态已刷新并安全保存" : "登录状态未能刷新，请重新登录。",
                refreshed ? InfoBarSeverity.Informational : InfoBarSeverity.Warning);
        }
        catch (Exception ex) { ShowNotice("登录状态刷新失败", ex.Message, InfoBarSeverity.Error); }
        finally
        {
            RefreshSessionButton.IsEnabled = true;
            SignOutButton.IsEnabled = true;
        }
    }

    private async void SignOut_Click(object sender, RoutedEventArgs args)
    {
        SignOutButton.IsEnabled = false;
        RefreshSessionButton.IsEnabled = false;
        try
        {
            await _auth.SignOutAsync();
            App.Current.SwitchToStartup(clearWebCookies: true);
        }
        catch (Exception ex) { ShowNotice("退出登录失败", ex.Message, InfoBarSeverity.Error); }
        finally
        {
            SignOutButton.IsEnabled = true;
            RefreshSessionButton.IsEnabled = true;
        }
    }

    private void TestNotification_Click(object sender, RoutedEventArgs args)
    {
        App.Services.GetRequiredService<WindowsNotificationService>().SendTestNotification();
        AccessibilityAnnouncer.Announce(this, "已发送测试通知", "ZhihuFluent.TestNotification");
    }

    private void SettingsNotice_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        SettingsNotice.Visibility = Visibility.Collapsed;
    }

    private void CloseNotice()
    {
        SettingsNotice.IsOpen = false;
        SettingsNotice.Visibility = Visibility.Collapsed;
    }

    private void ShowNotice(string title, string message, InfoBarSeverity severity)
    {
        SettingsNotice.Severity = severity;
        SettingsNotice.Title = title;
        SettingsNotice.Message = message;
        SettingsNotice.Visibility = Visibility.Visible;
        SettingsNotice.IsOpen = true;
        AccessibilityAnnouncer.Announce(SettingsNotice, $"{title}：{message}", "ZhihuFluent.SettingsNotice");
    }
}
