using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.UI;
using Windows.UI.Text;
using Windows.UI.ViewManagement;
using ZhihuFluent.App.Services;
using ZhihuKernel.Abstractions.Models;
using ZhihuKernel.Abstractions.Services;
using ZhihuKernel.Core.Parsing;
using FluentIconVariant = FluentIcons.Common.IconVariant;
using FluentSymbol = FluentIcons.Common.Symbol;
using FluentSymbolIcon = FluentIcons.WinUI.SymbolIcon;
using FontWeights = Microsoft.UI.Text.FontWeights;

namespace ZhihuFluent.App.Rendering;

public sealed class NativeZhihuDocumentRenderer(
    NativeMathSvgRasterizer math,
    AppSettingsService settings,
    ZhihuStickerService? stickers = null)
{
    private readonly record struct RenderOptions(double FontSize, double LineHeight, bool Compact, FontFamily ReadingFont);

    private sealed record SegmentRenderContext(
        IReadOnlyDictionary<string, ZhihuSegmentInfo> ByPid,
        Action<ZhihuSegmentInfo, ZhihuSegmentMark, string>? OnSegmentClick,
        Func<ZhihuSegmentInfo, ZhihuSegmentMark, string, bool, Task<bool>>? OnSegmentLike);

    private sealed class SegmentMarkState(ZhihuSegmentMark mark)
    {
        public bool IsLiked { get; set; } = mark.IsLiked;
        public int LikeCount { get; set; } = mark.LikeCount;
        public int CommentCount { get; } = mark.CommentCount;
        public bool LikeBusy { get; set; }
    }

    private sealed class ResolvedSegmentSpan(
        int start,
        int end,
        ZhihuSegmentInfo info,
        ZhihuSegmentMark mark,
        string snippet)
    {
        public int Start { get; } = start;
        public int End { get; } = end;
        public ZhihuSegmentInfo Info { get; } = info;
        public ZhihuSegmentMark Mark { get; } = mark;
        public string Snippet { get; } = snippet;
        public SegmentMarkState State { get; } = new(mark);
    }

    private readonly record struct HighlightedSegmentRun(Hyperlink Link, Run Run, ResolvedSegmentSpan Span);

    private readonly record struct VisualLineSegment(double Left, double Right, double Top, double Bottom);

    private sealed class HighlightCursor(
        IReadOnlyList<ResolvedSegmentSpan> spans,
        RichTextBlock hostText,
        SegmentRenderContext segments,
        Func<Point?> getLastPointer)
    {
        public int Offset { get; set; }
        public IReadOnlyList<ResolvedSegmentSpan> Spans { get; } = spans;
        public RichTextBlock HostText { get; } = hostText;
        public SegmentRenderContext Segments { get; } = segments;
        public Func<Point?> GetLastPointer { get; } = getLastPointer;
        public List<HighlightedSegmentRun> HighlightedRuns { get; } = [];
    }

    private static readonly FontFamily CodeFontFamily = new("Cascadia Code, Consolas, Courier New");
    private static bool _imageLightboxOpen;

    public StackPanel Render(ZhihuDocument document)
    {
        var readingFont = AppSettingsService.ResolveReadingFontFamily(settings.Current);
        var options = new RenderOptions(settings.Current.FontSize, settings.Current.LineHeight, Compact: false, readingFont);
        return RenderBlocks(document.Blocks, options);
    }

    public IReadOnlyList<UIElement> Render(
        ZhihuDocument document,
        IReadOnlyList<ZhihuSegmentInfo>? segmentInfos,
        Action<ZhihuSegmentInfo, ZhihuSegmentMark, string>? onSegmentClick = null,
        Func<ZhihuSegmentInfo, ZhihuSegmentMark, string, bool, Task<bool>>? onSegmentLike = null)
    {
        var readingFont = AppSettingsService.ResolveReadingFontFamily(settings.Current);
        var options = new RenderOptions(settings.Current.FontSize, settings.Current.LineHeight, Compact: false, readingFont);
        SegmentRenderContext? segmentContext = null;
        if (segmentInfos is { Count: > 0 })
        {
            var map = new Dictionary<string, ZhihuSegmentInfo>(StringComparer.Ordinal);
            foreach (var info in segmentInfos)
            {
                if (!string.IsNullOrEmpty(info.Pid) && !map.ContainsKey(info.Pid))
                    map[info.Pid] = info;
            }
            if (map.Count > 0)
                segmentContext = new SegmentRenderContext(map, onSegmentClick, onSegmentLike);
        }

        var elements = new List<UIElement>(document.Blocks.Count);
        foreach (var block in document.Blocks)
            elements.Add(RenderBlock(block, options, segmentContext));
        return elements;
    }

    public StackPanel RenderCompact(ZhihuDocument document, double fontSize = 14)
    {
        var readingFont = AppSettingsService.ResolveReadingFontFamily(settings.Current);
        var options = new RenderOptions(fontSize, Math.Round(fontSize * 1.55), Compact: true, readingFont);
        return RenderBlocks(document.Blocks, options);
    }

    private bool ResolveIsDark(FrameworkElement? element = null)
    {
        if (element is not null && element.ActualTheme != ElementTheme.Default)
            return element.ActualTheme == ElementTheme.Dark;
        return settings.Current.ThemeMode switch
        {
            ThemeMode.Dark => true,
            ThemeMode.Light => false,
            _ => Application.Current.RequestedTheme == ApplicationTheme.Dark
        };
    }

    private StackPanel RenderBlocks(IReadOnlyList<ZhihuBlock> blocks, RenderOptions options, SegmentRenderContext? segments = null)
    {
        var panel = new StackPanel
        {
            Spacing = options.Compact ? 6 : 14,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        foreach (var block in blocks)
            panel.Children.Add(RenderBlock(block, options, segments));
        return panel;
    }

    private UIElement RenderBlock(ZhihuBlock block, RenderOptions options, SegmentRenderContext? segments = null) => block switch
    {
        ParagraphBlock paragraph => RenderParagraph(paragraph, options, segments),
        HeadingBlock heading => RenderHeading(heading, options),
        QuoteBlock quote => RenderQuote(quote, options, segments),
        CalloutBlock callout => RenderCallout(callout, options, segments),
        CodeBlock code => RenderCode(code, options),
        ListBlock list => RenderList(list.Ordered, 1, list.Items, options, segments),
        OrderedListBlock orderedList => RenderList(true, orderedList.StartNumber, orderedList.Items, options, segments),
        TaskListBlock taskList => RenderTaskList(taskList, options, segments),
        ImageBlock image => RenderImage(image, options),
        VideoBlock video => RenderVideo(video, options),
        TableBlock table => RenderTable(table, options),
        RichTableBlock richTable => RenderRichTable(richTable, options),
        LinkCardBlock link => RenderLinkCard(link, options),
        DetailsBlock details => RenderDetails(details, options, segments),
        FootnotesBlock footnotes => RenderFootnotes(footnotes, options),
        MathBlock equation => RenderMathBlock(equation, options),
        DividerBlock => RenderDivider(options),
        _ => new TextBlock { Text = "暂不支持的内容块", FontFamily = options.ReadingFont, TextWrapping = TextWrapping.Wrap }
    };

    private UIElement RenderMathBlock(MathBlock equation, RenderOptions options)
    {
        var scroll = CreateHorizontalScrollViewer(RenderMath(equation.Tex, equation.EquationSvgUrl, options.FontSize));
        scroll.HorizontalAlignment = HorizontalAlignment.Center;
        AutomationProperties.SetName(scroll, $"数学公式：{equation.Tex}");
        return scroll;
    }

    private ScrollViewer? _wheelPassthroughHost;
    private double _wheelPassthroughTarget;
    private long _wheelPassthroughTimestamp;

    private ScrollViewer CreateHorizontalScrollViewer(UIElement content)
    {
        var scroll = new ScrollViewer
        {
            Content = content,
            HorizontalScrollMode = ScrollMode.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            IsVerticalRailEnabled = false,
            ZoomMode = ZoomMode.Disabled
        };

        // Prevent nested horizontal ScrollViewers (code blocks, tables, equations) from
        // intercepting the first vertical mouse-wheel notch when the cursor hovers over them.
        content.PointerWheelChanged += (sender, args) =>
        {
            if (sender is not UIElement element) return;
            var point = args.GetCurrentPoint(element);
            if (point.Properties.IsHorizontalMouseWheel ||
                args.KeyModifiers.HasFlag(Windows.System.VirtualKeyModifiers.Shift))
                return;

            var outer = FindOuterVerticalScrollViewer(scroll);
            if (outer is null || outer.ScrollableHeight <= 0) return;

            var delta = point.Properties.MouseWheelDelta;
            if (delta == 0) return;

            args.Handled = true;
            var now = Environment.TickCount64;
            var baseOffset = ReferenceEquals(outer, _wheelPassthroughHost) && now - _wheelPassthroughTimestamp < 250
                ? _wheelPassthroughTarget
                : outer.VerticalOffset;
            _wheelPassthroughTarget = Math.Clamp(baseOffset - delta, 0, outer.ScrollableHeight);
            _wheelPassthroughHost = outer;
            _wheelPassthroughTimestamp = now;
            outer.ChangeView(null, _wheelPassthroughTarget, null);
        };

        return scroll;
    }

    private static ScrollViewer? FindOuterVerticalScrollViewer(DependencyObject start)
    {
        var current = VisualTreeHelper.GetParent(start);
        while (current is not null)
        {
            if (current is ScrollViewer viewer && viewer.VerticalScrollMode != ScrollMode.Disabled)
                return viewer;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private UIElement RenderDivider(RenderOptions options)
    {
        var divider = new Rectangle
        {
            Style = Style("DocumentDividerStyle"),
            Margin = options.Compact ? new Thickness(0, 4, 0, 4) : new Thickness(0, 10, 0, 10)
        };
        AutomationProperties.SetAccessibilityView(divider, AccessibilityView.Raw);
        return divider;
    }

    private UIElement RenderHeading(HeadingBlock heading, RenderOptions options)
    {
        var level = Math.Clamp(heading.Level, 1, 6);
        var (fontSize, weight, topMargin, bottomMargin) = options.Compact
            ? level switch
            {
                1 => (options.FontSize + 3, FontWeights.Bold, 8.0, 2.0),
                2 => (options.FontSize + 2, FontWeights.SemiBold, 6.0, 2.0),
                3 => (options.FontSize + 1, FontWeights.SemiBold, 4.0, 1.0),
                _ => (options.FontSize, FontWeights.SemiBold, 4.0, 1.0)
            }
            : level switch
            {
                1 => (22.0, FontWeights.Bold, 18.0, 4.0),
                2 => (19.0, FontWeights.SemiBold, 16.0, 4.0),
                3 => (17.0, FontWeights.SemiBold, 14.0, 2.0),
                4 => (15.5, FontWeights.SemiBold, 12.0, 2.0),
                _ => (14.5, FontWeights.SemiBold, 10.0, 2.0)
            };

        var rich = new RichTextBlock
        {
            IsTextSelectionEnabled = !options.Compact,
            FontFamily = options.ReadingFont,
            FontSize = fontSize,
            LineHeight = Math.Round(fontSize * 1.38),
            FontWeight = weight,
            TextWrapping = TextWrapping.Wrap,
            Foreground = level >= 5
                ? (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
                : (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"]
        };
        var headingLevel = level switch
        {
            1 => AutomationHeadingLevel.Level1,
            2 => AutomationHeadingLevel.Level2,
            3 => AutomationHeadingLevel.Level3,
            4 => AutomationHeadingLevel.Level4,
            5 => AutomationHeadingLevel.Level5,
            _ => AutomationHeadingLevel.Level6
        };
        AutomationProperties.SetHeadingLevel(rich, headingLevel);

        var paragraph = new Paragraph();
        AddInlines(paragraph.Inlines, heading.Inlines, options with { FontSize = fontSize });
        rich.Blocks.Add(paragraph);

        if (!options.Compact && level == 2)
        {
            var headingBorder = new Border
            {
                BorderBrush = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"],
                BorderThickness = new Thickness(3, 0, 0, 0),
                Padding = new Thickness(10, 1, 0, 1),
                Margin = new Thickness(0, topMargin, 0, bottomMargin),
                Child = rich
            };
            AutomationProperties.SetAccessibilityView(headingBorder, AccessibilityView.Raw);
            return headingBorder;
        }

        rich.Margin = new Thickness(0, topMargin, 0, bottomMargin);
        return rich;
    }

    private UIElement RenderQuote(QuoteBlock quote, RenderOptions options, SegmentRenderContext? segments = null)
    {
        var content = RenderBlocks(quote.Blocks, options with { FontSize = Math.Max(12, options.FontSize - 0.5) }, segments);
        content.Opacity = 0.9;
        var quoteBorder = new Border
        {
            Style = Style("QuoteBorderStyle"),
            Padding = options.Compact ? new Thickness(12, 8, 12, 8) : new Thickness(16, 12, 16, 12),
            Child = content
        };
        AutomationProperties.SetAccessibilityView(quoteBorder, AccessibilityView.Raw);
        return quoteBorder;
    }

    private UIElement RenderCallout(CalloutBlock callout, RenderOptions options, SegmentRenderContext? segments = null)
    {
        var (symbol, defaultLabel) = callout.Kind switch
        {
            ZhihuCalloutKind.Tip => (FluentSymbol.Lightbulb, "技巧 · TIP"),
            ZhihuCalloutKind.Important => (FluentSymbol.Alert, "重要 · IMPORTANT"),
            ZhihuCalloutKind.Warning => (FluentSymbol.Warning, "注意 · WARNING"),
            ZhihuCalloutKind.Caution => (FluentSymbol.ErrorCircle, "警告 · CAUTION"),
            _ => (FluentSymbol.Info, "提示 · NOTE")
        };

        var titleText = string.IsNullOrWhiteSpace(callout.Title) ? defaultLabel : callout.Title;
        var icon = new FluentSymbolIcon { Symbol = symbol, FontSize = options.Compact ? 14 : 16, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        var titleBlock = new TextBlock
        {
            Text = titleText,
            FontFamily = options.ReadingFont,
            FontSize = options.Compact ? 12.5 : 13.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };

        var header = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 7
        };
        header.Children.Add(icon);
        header.Children.Add(titleBlock);

        var stack = new StackPanel { Spacing = options.Compact ? 4 : 8 };
        stack.Children.Add(header);
        if (callout.Blocks.Count > 0)
            stack.Children.Add(RenderBlocks(callout.Blocks, options with { FontSize = Math.Max(12, options.FontSize - 0.5) }, segments));

        var card = new Border
        {
            BorderThickness = new Thickness(3.5, 0, 0, 0),
            CornerRadius = new CornerRadius(0, 8, 8, 0),
            Padding = options.Compact ? new Thickness(12, 8, 12, 8) : new Thickness(16, 12, 16, 12),
            Child = stack
        };
        AutomationProperties.SetAccessibilityView(card, AccessibilityView.Raw);

        void ApplyCalloutPalette()
        {
            var isDark = ResolveIsDark(card);
            var (accent, background) = GetCalloutColors(callout.Kind, isDark);
            var accentBrush = new SolidColorBrush(accent);
            card.BorderBrush = accentBrush;
            card.Background = new SolidColorBrush(background);
            icon.Foreground = accentBrush;
            titleBlock.Foreground = accentBrush;
        }

        ApplyCalloutPalette();
        card.Loaded += (_, _) => ApplyCalloutPalette();
        card.ActualThemeChanged += (_, _) => ApplyCalloutPalette();
        return card;
    }

    private static (Color Accent, Color Background) GetCalloutColors(ZhihuCalloutKind kind, bool isDark) => (kind, isDark) switch
    {
        (ZhihuCalloutKind.Note, false) => (Color.FromArgb(255, 9, 105, 218), Color.FromArgb(22, 9, 105, 218)),
        (ZhihuCalloutKind.Note, true) => (Color.FromArgb(255, 88, 166, 255), Color.FromArgb(30, 88, 166, 255)),
        (ZhihuCalloutKind.Tip, false) => (Color.FromArgb(255, 26, 127, 55), Color.FromArgb(22, 26, 127, 55)),
        (ZhihuCalloutKind.Tip, true) => (Color.FromArgb(255, 63, 185, 80), Color.FromArgb(30, 63, 185, 80)),
        (ZhihuCalloutKind.Important, false) => (Color.FromArgb(255, 130, 80, 223), Color.FromArgb(22, 130, 80, 223)),
        (ZhihuCalloutKind.Important, true) => (Color.FromArgb(255, 163, 113, 247), Color.FromArgb(30, 163, 113, 247)),
        (ZhihuCalloutKind.Warning, false) => (Color.FromArgb(255, 154, 103, 0), Color.FromArgb(26, 210, 153, 34)),
        (ZhihuCalloutKind.Warning, true) => (Color.FromArgb(255, 210, 153, 34), Color.FromArgb(32, 210, 153, 34)),
        (ZhihuCalloutKind.Caution, false) => (Color.FromArgb(255, 207, 34, 46), Color.FromArgb(22, 207, 34, 46)),
        (ZhihuCalloutKind.Caution, true) => (Color.FromArgb(255, 248, 81, 73), Color.FromArgb(32, 248, 81, 73)),
        _ => (Color.FromArgb(255, 9, 105, 218), Color.FromArgb(22, 9, 105, 218))
    };

    private UIElement RenderParagraph(ParagraphBlock block, RenderOptions options, SegmentRenderContext? segments = null)
    {
        ZhihuSegmentInfo? segInfo = null;
        if (!options.Compact && segments is not null && !string.IsNullOrEmpty(block.ParagraphId) &&
            segments.ByPid.TryGetValue(block.ParagraphId, out var matched) && matched.Marks.Count > 0)
        {
            segInfo = matched;
        }

        var text = new RichTextBlock
        {
            IsTextSelectionEnabled = !options.Compact,
            FontSize = options.FontSize,
            LineHeight = options.LineHeight,
            FontFamily = options.ReadingFont,
            TextWrapping = TextWrapping.Wrap
        };
        var paragraph = new Paragraph();

        if (segInfo is null)
        {
            AddInlines(paragraph.Inlines, block.Inlines, options);
            text.Blocks.Add(paragraph);
            return text;
        }

        var paragraphPlain = PlainText(block.Inlines);
        var resolvedSpans = BuildResolvedSegmentSpans(segInfo, paragraphPlain);
        if (resolvedSpans.Count == 0)
        {
            AddInlines(paragraph.Inlines, block.Inlines, options);
            text.Blocks.Add(paragraph);
            return text;
        }

        Point? lastPointerPosition = null;
        text.AddHandler(
            UIElement.PointerPressedEvent,
            new PointerEventHandler((_, args) => lastPointerPosition = args.GetCurrentPoint(text).Position),
            handledEventsToo: true);

        var highlightCursor = new HighlightCursor(resolvedSpans, text, segments!, () => lastPointerPosition);
        AddInlines(paragraph.Inlines, block.Inlines, options, highlightCursor);
        text.Blocks.Add(paragraph);

        if (highlightCursor.HighlightedRuns.Count == 0)
            return text;

        var overlayCanvas = new Canvas { IsHitTestVisible = false };
        AutomationProperties.SetAccessibilityView(overlayCanvas, AccessibilityView.Raw);
        var container = new Grid();
        container.Children.Add(text);
        container.Children.Add(overlayCanvas);

        double lastWidth = -1;
        double lastHeight = -1;
        var lastTheme = ElementTheme.Default;
        var hasDrawn = false;

        void ApplySegmentHighlightTheme()
        {
            var primaryBrush = ResourceBrush("TextFillColorPrimaryBrush");
            foreach (var entry in highlightCursor.HighlightedRuns)
            {
                entry.Link.Foreground = primaryBrush;
                entry.Run.Foreground = primaryBrush;
            }
        }

        var redrawQueued = false;

        void ScheduleRedrawDashedUnderlines(bool force = false)
        {
            if (force)
                hasDrawn = false;
            if (redrawQueued)
                return;
            redrawQueued = true;
            var dq = text.DispatcherQueue;
            if (dq is null)
            {
                redrawQueued = false;
                return;
            }
            dq.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                redrawQueued = false;
                try
                {
                    RedrawDashedUnderlines(force);
                }
                catch
                {
                    // Ignore transient detach/layout races during rapid window resize.
                }
            });
        }

        void RedrawDashedUnderlines(bool force = false)
        {
            if (!text.IsLoaded || text.ActualWidth <= 0 || text.ActualHeight <= 0)
                return;

            var width = Math.Round(text.ActualWidth, 1);
            var height = Math.Round(text.ActualHeight, 1);
            var theme = text.ActualTheme;
            if (!force && hasDrawn && Math.Abs(width - lastWidth) < 1.0 && Math.Abs(height - lastHeight) < 1.0 && theme == lastTheme)
                return;

            lastWidth = width;
            lastHeight = height;
            lastTheme = theme;
            hasDrawn = true;

            overlayCanvas.Children.Clear();
            var strokeBrush = ResourceBrush("TextFillColorSecondaryBrush");
            foreach (var entry in highlightCursor.HighlightedRuns)
            {
                var lineSegments = CollectRunLineSegments(entry.Run);
                foreach (var seg in lineSegments)
                {
                    if (!double.IsFinite(seg.Left) || !double.IsFinite(seg.Right) ||
                        !double.IsFinite(seg.Top) || !double.IsFinite(seg.Bottom) ||
                        seg.Right <= seg.Left + 0.5)
                        continue;

                    var glyphBottom = Math.Min(seg.Bottom - 0.5, seg.Top + options.FontSize * 1.32);
                    var y = Math.Round(glyphBottom, 1);
                    if (!double.IsFinite(y) || y < 0)
                        continue;
                    var line = new Line
                    {
                        X1 = seg.Left,
                        X2 = seg.Right,
                        Y1 = y,
                        Y2 = y,
                        Stroke = strokeBrush,
                        StrokeThickness = 1.4,
                        StrokeDashArray = new DoubleCollection { 2.5, 2.0 },
                        Opacity = 0.85,
                        IsHitTestVisible = false
                    };
                    AutomationProperties.SetAccessibilityView(line, AccessibilityView.Raw);
                    overlayCanvas.Children.Add(line);
                }
            }
        }

        ApplySegmentHighlightTheme();
        text.Loaded += (_, _) =>
        {
            ApplySegmentHighlightTheme();
            ScheduleRedrawDashedUnderlines(force: true);
        };
        text.SizeChanged += (_, _) => ScheduleRedrawDashedUnderlines();
        text.ActualThemeChanged += (_, _) =>
        {
            ApplySegmentHighlightTheme();
            ScheduleRedrawDashedUnderlines(force: true);
        };
        text.Unloaded += (_, _) =>
        {
            hasDrawn = false;
            redrawQueued = false;
        };

        return container;
    }

    private static List<VisualLineSegment> CollectRunLineSegments(Run run)
    {
        var result = new List<VisualLineSegment>();
        var runText = run.Text;
        if (string.IsNullOrEmpty(runText))
            return result;

        try
        {
            var startPtr = run.ContentStart;
            var endPtr = run.ContentEnd;
            if (startPtr is null || endPtr is null)
                return result;

            var length = endPtr.Offset - startPtr.Offset;
            if (length <= 0)
                return result;

            var finalEndRect = endPtr.GetCharacterRect(LogicalDirection.Backward);
            var lo = 0;
            var safety = 0;
            while (lo < length && safety++ < 256)
            {
                var lineStartPtr = lo == 0 ? startPtr : startPtr.GetPositionAtOffset(lo, LogicalDirection.Forward);
                if (lineStartPtr is null)
                    break;

                var lineStartRect = lineStartPtr.GetCharacterRect(LogicalDirection.Forward);
                var lineTop = lineStartRect.Top;

                if (Math.Abs(finalEndRect.Top - lineTop) <= 4)
                {
                    if (finalEndRect.Right > lineStartRect.Left + 0.5)
                    {
                        result.Add(new VisualLineSegment(
                            lineStartRect.Left,
                            finalEndRect.Right,
                            Math.Min(lineStartRect.Top, finalEndRect.Top),
                            Math.Max(lineStartRect.Bottom, finalEndRect.Bottom)));
                    }
                    break;
                }

                // Binary search for the first offset on a subsequent visual line.
                var low = lo + 1;
                var high = length - 1;
                while (low < high)
                {
                    var mid = low + ((high - low) / 2);
                    var midPtr = startPtr.GetPositionAtOffset(mid, LogicalDirection.Forward);
                    if (midPtr is null)
                    {
                        high = mid;
                        break;
                    }

                    var midRect = midPtr.GetCharacterRect(LogicalDirection.Forward);
                    if (midRect.Top > lineTop + 4)
                        high = mid;
                    else
                        low = mid + 1;
                }

                var split = low;
                var splitBackPtr = startPtr.GetPositionAtOffset(split, LogicalDirection.Backward);
                if (splitBackPtr is not null)
                {
                    var lineEndRect = splitBackPtr.GetCharacterRect(LogicalDirection.Backward);
                    if (Math.Abs(lineEndRect.Top - lineTop) <= 4 && lineEndRect.Right > lineStartRect.Left + 0.5)
                    {
                        result.Add(new VisualLineSegment(
                            lineStartRect.Left,
                            lineEndRect.Right,
                            Math.Min(lineStartRect.Top, lineEndRect.Top),
                            Math.Max(lineStartRect.Bottom, lineEndRect.Bottom)));
                    }
                }

                lo = split;
            }
        }
        catch
        {
            // Ignore transient TextPointer layout exceptions while text is detaching or re-measuring.
        }

        return result;
    }

    private static Point ResolveRunAnchorPoint(Run clickedRun, Point? pointerPosition, RichTextBlock hostText)
    {
        var segments = CollectRunLineSegments(clickedRun);
        if (segments.Count > 0)
        {
            var chosen = segments[0];
            if (pointerPosition is Point pt)
            {
                foreach (var seg in segments)
                {
                    if (pt.Y >= seg.Top - 6 && pt.Y <= seg.Bottom + 6)
                    {
                        chosen = seg;
                        break;
                    }
                }
            }

            var centerX = (chosen.Left + chosen.Right) / 2.0;
            var topY = Math.Max(0, chosen.Top - 4);
            return new Point(centerX, topY);
        }

        try
        {
            var startRect = clickedRun.ContentStart.GetCharacterRect(LogicalDirection.Forward);
            if (startRect.Height > 0)
                return new Point(startRect.Left + (startRect.Width / 2.0), Math.Max(0, startRect.Top - 4));
        }
        catch
        {
            // Fallback below.
        }

        if (pointerPosition is Point fallbackPt)
            return new Point(fallbackPt.X, Math.Max(0, fallbackPt.Y - 8));

        return new Point(Math.Max(0, hostText.ActualWidth / 2.0), 0);
    }

    private void ShowSegmentFlyout(
        RichTextBlock hostText,
        Run clickedRun,
        ResolvedSegmentSpan span,
        SegmentRenderContext segments,
        Point? pointerPosition)
    {
        var state = span.State;
        var flyout = new Flyout
        {
            Placement = FlyoutPlacementMode.Top
        };

        var bar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            Margin = new Thickness(-8, -8, -8, -8)
        };
        AutomationProperties.SetName(bar, "划线操作栏");

        Button MakeBarButton(FluentSymbolIcon icon, TextBlock labelBlock, bool enabled)
        {
            AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center
            };
            row.Children.Add(icon);
            row.Children.Add(labelBlock);
            return new Button
            {
                Style = Application.Current.Resources.TryGetValue("FluentSubtleButtonStyle", out var st) ? st as Style : null,
                Padding = new Thickness(10, 6, 10, 6),
                CornerRadius = new CornerRadius(4),
                IsEnabled = enabled,
                Content = row
            };
        }

        Border MakeBarDivider()
        {
            var sep = new Border
            {
                Width = 1,
                Height = 16,
                Margin = new Thickness(2, 0, 2, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Background = ResourceBrush("DividerStrokeColorDefaultBrush")
            };
            AutomationProperties.SetAccessibilityView(sep, AccessibilityView.Raw);
            return sep;
        }

        // 1. Like highlight
        var likeIcon = new FluentSymbolIcon
        {
            Symbol = FluentSymbol.ThumbLike,
            FontSize = 15,
            VerticalAlignment = VerticalAlignment.Center,
            IconVariant = state.IsLiked ? FluentIconVariant.Filled : FluentIconVariant.Regular
        };
        var likeText = new TextBlock { FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
        var likeButton = MakeBarButton(likeIcon, likeText, segments.OnSegmentLike is not null && !state.LikeBusy);
        void SyncLikeButton()
        {
            likeText.Text = state.IsLiked
                ? (state.LikeCount > 0 ? $"已赞同 {FormatSegmentCount(state.LikeCount)}" : "已赞同")
                : (state.LikeCount > 0 ? $"赞同 {FormatSegmentCount(state.LikeCount)}" : "赞同");
            likeIcon.IconVariant = state.IsLiked ? FluentIconVariant.Filled : FluentIconVariant.Regular;
            likeButton.Foreground = state.IsLiked
                ? ResourceBrush("AccentTextFillColorPrimaryBrush")
                : ResourceBrush("TextFillColorPrimaryBrush");
            AutomationProperties.SetName(likeButton, likeText.Text);
        }
        SyncLikeButton();
        likeButton.Click += async (_, _) =>
        {
            if (state.LikeBusy || segments.OnSegmentLike is null)
                return;
            state.LikeBusy = true;
            likeButton.IsEnabled = false;
            var prevLiked = state.IsLiked;
            var prevCount = state.LikeCount;
            var nextLiked = !prevLiked;
            state.IsLiked = nextLiked;
            state.LikeCount = Math.Max(0, prevCount + (nextLiked ? 1 : -1));
            SyncLikeButton();
            try
            {
                var ok = await segments.OnSegmentLike(span.Info, span.Mark, span.Snippet, nextLiked);
                if (!ok)
                {
                    state.IsLiked = prevLiked;
                    state.LikeCount = prevCount;
                    SyncLikeButton();
                }
            }
            catch (Exception)
            {
                state.IsLiked = prevLiked;
                state.LikeCount = prevCount;
                SyncLikeButton();
            }
            finally
            {
                state.LikeBusy = false;
                likeButton.IsEnabled = true;
            }
        };
        bar.Children.Add(likeButton);
        bar.Children.Add(MakeBarDivider());

        // 2. View highlight comments
        var commentLabel = state.CommentCount > 0
            ? $"评论 {FormatSegmentCount(state.CommentCount)}"
            : "查看评论";
        var commentButton = MakeBarButton(
            new FluentSymbolIcon { Symbol = FluentSymbol.Comment, FontSize = 15, VerticalAlignment = VerticalAlignment.Center },
            new TextBlock { Text = commentLabel, FontSize = 13, VerticalAlignment = VerticalAlignment.Center },
            segments.OnSegmentClick is not null && span.Mark.SegmentIds.Count > 0);
        AutomationProperties.SetName(commentButton, commentLabel);
        commentButton.Click += (_, _) =>
        {
            flyout.Hide();
            segments.OnSegmentClick?.Invoke(span.Info, span.Mark, span.Snippet);
        };
        bar.Children.Add(commentButton);
        bar.Children.Add(MakeBarDivider());

        // 3. Copy highlight snippet
        var copyButton = MakeBarButton(
            new FluentSymbolIcon { Symbol = FluentSymbol.Copy, FontSize = 15, VerticalAlignment = VerticalAlignment.Center },
            new TextBlock { Text = "复制", FontSize = 13, VerticalAlignment = VerticalAlignment.Center },
            enabled: true);
        AutomationProperties.SetName(copyButton, "复制划线内容");
        copyButton.Click += (_, _) =>
        {
            var quoteText = string.IsNullOrWhiteSpace(span.Snippet) ? span.Info.Text : span.Snippet;
            CopyToClipboard(quoteText);
            flyout.Hide();
        };
        bar.Children.Add(copyButton);

        flyout.Content = bar;

        try
        {
            var anchor = ResolveRunAnchorPoint(clickedRun, pointerPosition, hostText);
            var options = new FlyoutShowOptions
            {
                Placement = FlyoutPlacementMode.Top,
                ShowMode = FlyoutShowMode.Auto
            };
            if (double.IsFinite(anchor.X) && double.IsFinite(anchor.Y) &&
                hostText.ActualWidth > 0 && hostText.ActualHeight > 0)
            {
                options.Position = new Point(
                    Math.Clamp(anchor.X, 0, hostText.ActualWidth),
                    Math.Clamp(anchor.Y, 0, hostText.ActualHeight));
            }
            flyout.ShowAt(hostText, options);
        }
        catch
        {
            // Ignore detached element show races.
        }
    }

    private static List<ResolvedSegmentSpan> BuildResolvedSegmentSpans(ZhihuSegmentInfo segInfo, string paragraphPlain)
    {
        var candidates = new List<ResolvedSegmentSpan>();
        if (paragraphPlain.Length == 0)
            return candidates;

        foreach (var mark in segInfo.Marks)
        {
            if (mark.EndIndex <= mark.StartIndex)
                continue;
            if (mark.SegmentIds.Count == 0 && mark.CommentCount == 0 && mark.LikeCount == 0)
                continue;

            var snippet = ExtractMarkSnippet(segInfo.Text, paragraphPlain, mark.StartIndex, mark.EndIndex);
            int start;
            int end;

            var clampedStart = SafeUtf16Boundary(paragraphPlain, mark.StartIndex, moveBackward: true);
            var clampedEnd = SafeUtf16Boundary(paragraphPlain, mark.EndIndex, moveBackward: false);
            if (!string.IsNullOrEmpty(snippet) &&
                (clampedEnd <= clampedStart ||
                 !string.Equals(paragraphPlain[clampedStart..clampedEnd], snippet, StringComparison.Ordinal)))
            {
                var found = paragraphPlain.IndexOf(snippet, StringComparison.Ordinal);
                if (found >= 0)
                {
                    start = SafeUtf16Boundary(paragraphPlain, found, moveBackward: true);
                    end = SafeUtf16Boundary(paragraphPlain, found + snippet.Length, moveBackward: false);
                }
                else
                {
                    start = clampedStart;
                    end = clampedEnd;
                }
            }
            else
            {
                start = clampedStart;
                end = clampedEnd;
            }

            if (end > start)
                candidates.Add(new ResolvedSegmentSpan(start, end, segInfo, mark, snippet));
        }

        if (candidates.Count <= 1)
            return candidates;

        candidates.Sort((a, b) =>
        {
            var startCmp = a.Start.CompareTo(b.Start);
            if (startCmp != 0) return startCmp;
            var engA = a.Mark.CommentCount * 2 + a.Mark.LikeCount;
            var engB = b.Mark.CommentCount * 2 + b.Mark.LikeCount;
            var engCmp = engB.CompareTo(engA);
            return engCmp != 0 ? engCmp : b.End.CompareTo(a.End);
        });

        var resolved = new List<ResolvedSegmentSpan>(candidates.Count);
        foreach (var candidate in candidates)
        {
            if (resolved.Count == 0 || candidate.Start >= resolved[^1].End)
            {
                resolved.Add(candidate);
                continue;
            }

            // Overlapping mark: keep the one with higher engagement so spans remain cleanly clickable.
            var last = resolved[^1];
            var candidateScore = candidate.Mark.CommentCount * 2 + candidate.Mark.LikeCount;
            var lastScore = last.Mark.CommentCount * 2 + last.Mark.LikeCount;
            if (candidateScore > lastScore && (resolved.Count < 2 || candidate.Start >= resolved[^2].End))
                resolved[^1] = candidate;
        }

        return resolved;
    }

    private static string ExtractMarkSnippet(string segText, string paragraphPlain, int startIndex, int endIndex)
    {
        var source = !string.IsNullOrEmpty(segText) ? segText : paragraphPlain;
        if (string.IsNullOrEmpty(source) || endIndex <= startIndex)
            return source.Trim();

        var start = SafeUtf16Boundary(source, startIndex, moveBackward: true);
        var end = SafeUtf16Boundary(source, endIndex, moveBackward: false);
        if (end <= start)
        {
            source = paragraphPlain;
            start = SafeUtf16Boundary(source, startIndex, moveBackward: true);
            end = SafeUtf16Boundary(source, endIndex, moveBackward: false);
        }
        return end > start ? source[start..end].Trim() : source.Trim();
    }

    private static int SafeUtf16Boundary(string text, int index, bool moveBackward)
    {
        index = Math.Clamp(index, 0, text.Length);
        if (index > 0 && index < text.Length &&
            char.IsHighSurrogate(text[index - 1]) && char.IsLowSurrogate(text[index]))
        {
            return moveBackward ? index - 1 : index + 1;
        }
        return index;
    }

    private static string FormatSegmentCount(int count) =>
        count >= 10000 ? $"{count / 10000d:0.#}万" : Math.Max(0, count).ToString("N0");

    private void AddInlines(
        InlineCollection target,
        IReadOnlyList<ZhihuInline> inlines,
        RenderOptions options,
        HighlightCursor? highlightCursor = null,
        bool inHyperlink = false)
    {
        foreach (var inline in inlines)
        {
            switch (inline)
            {
                case TextInline text:
                    AddTextInline(target, text.Text, highlightCursor, allowUiContainers: !inHyperlink, options.FontSize);
                    break;
                case BoldInline bold:
                    var boldSpan = new Bold();
                    AddInlines(boldSpan.Inlines, bold.Children, options, highlightCursor, inHyperlink);
                    target.Add(boldSpan);
                    break;
                case ItalicInline italic:
                    var italicSpan = new Italic();
                    AddInlines(italicSpan.Inlines, italic.Children, options, highlightCursor, inHyperlink);
                    target.Add(italicSpan);
                    break;
                case UnderlineInline underline:
                    var underlineSpan = new Underline();
                    AddInlines(underlineSpan.Inlines, underline.Children, options, highlightCursor, inHyperlink);
                    target.Add(underlineSpan);
                    break;
                case StrikethroughInline strike:
                    var strikeSpan = new Span { TextDecorations = TextDecorations.Strikethrough };
                    AddInlines(strikeSpan.Inlines, strike.Children, options, highlightCursor, inHyperlink);
                    target.Add(strikeSpan);
                    break;
                case HighlightInline highlight:
                    if (highlightCursor is not null)
                        highlightCursor.Offset += PlainText(highlight.Children).Length;
                    if (inHyperlink)
                        target.Add(new Run { Text = PlainText(highlight.Children) });
                    else
                        target.Add(new InlineUIContainer { Child = RenderHighlightChip(highlight.Children, options) });
                    break;
                case SuperscriptInline sup:
                    var supSpan = new Span { FontSize = Math.Max(10, Math.Round(options.FontSize * 0.78)) };
                    Typography.SetVariants(supSpan, FontVariants.Superscript);
                    AddInlines(supSpan.Inlines, sup.Children, options with { FontSize = Math.Max(10, Math.Round(options.FontSize * 0.78)) }, highlightCursor, inHyperlink);
                    target.Add(supSpan);
                    break;
                case SubscriptInline sub:
                    var subSpan = new Span { FontSize = Math.Max(10, Math.Round(options.FontSize * 0.78)) };
                    Typography.SetVariants(subSpan, FontVariants.Subscript);
                    AddInlines(subSpan.Inlines, sub.Children, options with { FontSize = Math.Max(10, Math.Round(options.FontSize * 0.78)) }, highlightCursor, inHyperlink);
                    target.Add(subSpan);
                    break;
                case KeyboardInline kbd:
                    if (highlightCursor is not null)
                        highlightCursor.Offset += kbd.Key.Length;
                    if (inHyperlink)
                        target.Add(new Run { Text = kbd.Key });
                    else
                        target.Add(new InlineUIContainer { Child = RenderKeyboardChip(kbd.Key, options) });
                    break;
                case FootnoteRefInline footnoteRef:
                    if (highlightCursor is not null)
                        highlightCursor.Offset += footnoteRef.Label.Length + 2;
                    if (inHyperlink)
                        target.Add(new Run { Text = $"[{footnoteRef.Label}]" });
                    else
                        target.Add(new InlineUIContainer { Child = RenderFootnoteRefBadge(footnoteRef, options) });
                    break;
                case CodeInline code:
                    if (highlightCursor is not null)
                        highlightCursor.Offset += code.Code.Length;
                    target.Add(new Run
                    {
                        Text = code.Code,
                        FontFamily = CodeFontFamily,
                        FontSize = Math.Max(11, options.FontSize - 1.5),
                        Foreground = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"]
                    });
                    break;
                case LinkInline link:
                    var resolvedUrl = UnwrapZhihuLink(link.Url);
                    var hyperlink = new Hyperlink();
                    AddInlines(hyperlink.Inlines, link.Children, options, highlightCursor, inHyperlink: true);
                    hyperlink.Click += (_, _) => _ = ZhihuLinkRouter.OpenUrlAsync(resolvedUrl);
                    target.Add(hyperlink);
                    break;
                case MentionInline mention:
                    if (highlightCursor is not null)
                        highlightCursor.Offset += mention.DisplayText.Length;
                    target.Add(RenderMention(mention, inHyperlink));
                    break;
                case InlineImageInline inlineImage:
                    if (highlightCursor is not null)
                        highlightCursor.Offset += (inlineImage.AltText ?? "").Length;
                    if (inHyperlink)
                        target.Add(new Run { Text = inlineImage.AltText ?? "" });
                    else
                        target.Add(new InlineUIContainer
                        {
                            Child = inlineImage.IsSticker
                                ? CreateInlineStickerImage(inlineImage.AltText ?? "表情", inlineImage.Url, options.FontSize, inlineImage.Width)
                                : RenderCommentImage(inlineImage)
                        });
                    break;
                case MathInline equation:
                    if (highlightCursor is not null)
                        highlightCursor.Offset += equation.Tex.Length;
                    if (inHyperlink)
                        target.Add(new Run { Text = equation.Tex });
                    else
                        target.Add(new InlineUIContainer { Child = RenderMath(equation.Tex, equation.EquationSvgUrl, options.FontSize) });
                    break;
                case ImageInline imageInline:
                    if (highlightCursor is not null)
                        highlightCursor.Offset += (imageInline.Alt ?? "").Length;
                    if (inHyperlink)
                        target.Add(new Run { Text = imageInline.Alt ?? "" });
                    else
                        target.Add(new InlineUIContainer
                        {
                            Child = RenderImage(new ImageBlock(imageInline.Url, imageInline.Alt), options with { Compact = true })
                        });
                    break;
                case LineBreakInline:
                    if (highlightCursor is not null)
                        highlightCursor.Offset += 1;
                    target.Add(new LineBreak());
                    break;
            }
        }
    }

    private void AddTextInline(
        InlineCollection target,
        string text,
        HighlightCursor? cursor,
        bool allowUiContainers,
        double fontSize)
    {
        if (string.IsNullOrEmpty(text))
            return;

        if (cursor is null || cursor.Spans.Count == 0)
        {
            AddTextWithStickers(target, text, allowUiContainers, fontSize);
            return;
        }

        var spanStart = cursor.Offset;
        var spanEnd = spanStart + text.Length;
        cursor.Offset = spanEnd;

        var localPos = 0;
        foreach (var segSpan in cursor.Spans)
        {
            if (segSpan.End <= spanStart)
                continue;
            if (segSpan.Start >= spanEnd)
                break;

            var hlStart = SafeUtf16Boundary(text, Math.Max(segSpan.Start - spanStart, localPos), moveBackward: true);
            if (hlStart < localPos)
                hlStart = localPos;
            var hlEnd = SafeUtf16Boundary(text, Math.Min(segSpan.End - spanStart, text.Length), moveBackward: false);

            if (hlStart > localPos)
                AddTextWithStickers(target, text[localPos..hlStart], allowUiContainers, fontSize);

            if (hlEnd > hlStart)
            {
                var segmentText = text[hlStart..hlEnd];
                if (!allowUiContainers)
                {
                    target.Add(new Run { Text = segmentText });
                }
                else
                {
                    var capturedSpan = segSpan;
                    var primaryBrush = ResourceBrush("TextFillColorPrimaryBrush");
                    var run = new Run
                    {
                        Text = segmentText,
                        Foreground = primaryBrush
                    };
                    var link = new Hyperlink
                    {
                        UnderlineStyle = UnderlineStyle.None,
                        Foreground = primaryBrush
                    };
                    link.Inlines.Add(run);
                    link.Click += (_, _) => ShowSegmentFlyout(
                        cursor.HostText,
                        run,
                        capturedSpan,
                        cursor.Segments,
                        cursor.GetLastPointer());
                    cursor.HighlightedRuns.Add(new HighlightedSegmentRun(link, run, capturedSpan));
                    target.Add(link);
                }
                localPos = hlEnd;
            }
        }

        if (localPos < text.Length)
            AddTextWithStickers(target, text[localPos..], allowUiContainers, fontSize);
    }

    private void AddTextWithStickers(InlineCollection target, string text, bool allowUiContainers, double fontSize)
    {
        if (string.IsNullOrEmpty(text))
            return;

        if (!allowUiContainers || stickers is null || text.IndexOf('[') < 0)
        {
            target.Add(new Run { Text = text });
            return;
        }

        var segmentStart = 0;
        var scanPos = 0;
        while (scanPos < text.Length)
        {
            var open = text.IndexOf('[', scanPos);
            if (open < 0 || open + 2 >= text.Length)
                break;

            var close = text.IndexOf(']', open + 1);
            if (close < 0)
                break;

            // Reject nested '[' or line breaks between '[' and ']'.
            var innerStart = open + 1;
            var innerLength = close - innerStart;
            var nestedOpen = text.IndexOf('[', innerStart, innerLength);
            if (nestedOpen >= 0)
            {
                scanPos = nestedOpen;
                continue;
            }

            if (innerLength is >= 1 and <= 8 &&
                text.IndexOfAny(['\r', '\n'], innerStart, innerLength) < 0)
            {
                var token = text[open..(close + 1)];
                if (stickers.TryGetStickerUrl(token, out var stickerUrl))
                {
                    if (open > segmentStart)
                        target.Add(new Run { Text = text[segmentStart..open] });

                    target.Add(new InlineUIContainer
                    {
                        Child = CreateInlineStickerImage(token, stickerUrl, fontSize)
                    });

                    segmentStart = close + 1;
                    scanPos = close + 1;
                    continue;
                }
            }

            scanPos = open + 1;
        }

        if (segmentStart < text.Length)
            target.Add(new Run { Text = text[segmentStart..] });
    }

    private static Inline RenderMention(MentionInline mention, bool inHyperlink)
    {
        var run = new Run { Text = mention.DisplayText };
        var accent = ResourceBrush("AccentTextFillColorPrimaryBrush");
        if (!inHyperlink && mention.Url is { Length: > 0 } url)
        {
            var link = new Hyperlink
            {
                Foreground = accent,
                UnderlineStyle = UnderlineStyle.None,
                FontWeight = FontWeights.SemiBold
            };
            link.Inlines.Add(run);
            link.Click += (_, _) => _ = ZhihuLinkRouter.OpenUrlAsync(url);
            return link;
        }

        var span = new Span { Foreground = accent, FontWeight = FontWeights.SemiBold };
        span.Inlines.Add(run);
        return span;
    }

    private Border CreateInlineStickerImage(string placeholder, string stickerUrl, double fontSize, int width = 0)
    {
        var stickerSize = width >= 80 ? 72 : Math.Clamp(Math.Round(fontSize * 1.45), 24, 48);
        var image = new Image
        {
            Width = stickerSize,
            Height = stickerSize,
            VerticalAlignment = VerticalAlignment.Center,
            Stretch = Stretch.Uniform,
            UseLayoutRounding = true
        };
        ToolTipService.SetToolTip(image, placeholder);
        AutomationProperties.SetName(image, placeholder);
        AttachImageLoad(image, token => HydrateStickerImageAsync(placeholder, stickerUrl, token));
        return new Border
        {
            CornerRadius = new CornerRadius(4),
            Margin = new Thickness(1, 0, 1, -2),
            Child = image
        };
    }

    private async Task<ImageSource?> HydrateStickerImageAsync(string placeholder, string stickerUrl, CancellationToken token)
    {
        try
        {
            if (stickers is not null && stickers.TryGetStickerUrl(placeholder, out var mappedUrl) &&
                mappedUrl == stickerUrl && stickers.TryGetStickerBytes(placeholder, out var cachedBytes))
                return await BitmapImageFactory.FromBytesAsync(cachedBytes);

            if (ZhihuStickerService.TryDecodeDataUri(stickerUrl, out var inlineBytes))
                return await BitmapImageFactory.FromBytesAsync(inlineBytes);

            return await ZhihuImageLoader.LoadAsync(stickerUrl, 192, token);
        }
        catch
        {
            return null;
        }
    }

    private static void AttachImageLoad(Image image, Func<CancellationToken, Task<ImageSource?>> load, Action? onLoaded = null)
    {
        CancellationTokenSource? pending = null;
        image.Loaded += async (_, _) =>
        {
            if (image.Source is not null || pending is not null)
                return;
            using var request = new CancellationTokenSource();
            pending = request;
            try
            {
                var source = await load(request.Token);
                if (!request.IsCancellationRequested && source is not null)
                {
                    image.Source = source;
                    onLoaded?.Invoke();
                }
            }
            finally
            {
                if (ReferenceEquals(pending, request))
                    pending = null;
            }
        };
        image.Unloaded += (_, _) =>
        {
            pending?.Cancel();
            pending = null;
        };
    }

    private static Button RenderCommentImage(InlineImageInline photo)
    {
        var caption = string.IsNullOrWhiteSpace(photo.AltText) ? "查看图片" : photo.AltText;
        var thumbnail = new Image { MaxWidth = 180, MaxHeight = 140, Stretch = Stretch.Uniform };
        AutomationProperties.SetAccessibilityView(thumbnail, AccessibilityView.Raw);
        var placeholder = new TextBlock
        {
            Text = caption,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(10, 6, 10, 6)
        };
        var button = new Button
        {
            MaxWidth = 180,
            MaxHeight = 140,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            Margin = new Thickness(2, 2, 2, 0),
            Content = new Grid { Children = { thumbnail, placeholder } },
            ContextFlyout = new MenuFlyout
            {
                Items =
                {
                    CreateContextItem("复制图片链接", FluentSymbol.Copy, () => { CopyToClipboard(photo.Url); return Task.CompletedTask; }),
                    CreateContextItem("在浏览器中打开", FluentSymbol.Open, () => OpenExternalAsync(photo.Url))
                }
            }
        };
        AutomationProperties.SetName(button, caption);
        AttachImageLoad(thumbnail, token => ZhihuImageLoader.LoadAsync(photo.Url, 360, token),
            () => placeholder.Visibility = Visibility.Collapsed);
        button.Click += async (_, _) => await ShowImageLightboxAsync(button, photo.Url, caption);
        return button;
    }

    private static async Task ShowImageLightboxAsync(Button anchor, string url, string caption)
    {
        if (_imageLightboxOpen || anchor.XamlRoot is not { } root)
            return;
        _imageLightboxOpen = true;
        anchor.IsEnabled = false;
        try
        {
            var image = new Image
            {
                MaxWidth = Math.Min(1000, Math.Max(180, root.Size.Width - 96)),
                MaxHeight = Math.Min(720, Math.Max(140, root.Size.Height - 160)),
                Stretch = Stretch.Uniform
            };
            AutomationProperties.SetName(image, caption);
            var loading = new ProgressRing { IsActive = true, Width = 28, Height = 28 };
            AutomationProperties.SetName(loading, "正在加载原图");
            var preview = new Border { MinHeight = 120, Child = loading };
            var lightbox = new ContentDialog { XamlRoot = root, Title = caption, CloseButtonText = "关闭", Content = preview };
            using var cancellation = new CancellationTokenSource();
            var token = cancellation.Token;
            lightbox.Closed += (_, _) => cancellation.Cancel();
            preview.Loaded += async (_, _) =>
            {
                var source = await ZhihuImageLoader.LoadAsync(url, 1600, token);
                if (token.IsCancellationRequested)
                    return;
                loading.IsActive = false;
                if (source is null)
                {
                    var open = new Button { Content = "图片加载失败 · 在浏览器中打开" };
                    open.Click += async (_, _) => await OpenExternalAsync(url);
                    preview.Child = open;
                }
                else
                {
                    image.Source = source;
                    preview.Child = image;
                }
            };
            void OnAnchorUnloaded(object sender, RoutedEventArgs args) => lightbox.Hide();
            anchor.Unloaded += OnAnchorUnloaded;
            try
            {
                await lightbox.ShowAsync();
            }
            finally
            {
                anchor.Unloaded -= OnAnchorUnloaded;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or COMException)
        {
            App.Current.MainWindow?.ShowNotice("无法打开图片", "请重试或从右键菜单在浏览器中打开。");
        }
        finally
        {
            anchor.IsEnabled = true;
            _imageLightboxOpen = false;
        }
    }

    private static MenuFlyoutItem CreateContextItem(string label, FluentSymbol symbol, Func<Task> action)
    {
        var icon = new FluentSymbolIcon { Symbol = symbol };
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        var item = new MenuFlyoutItem { Text = label, Icon = icon };
        item.Click += async (_, _) => await action();
        return item;
    }

    private UIElement RenderHighlightChip(IReadOnlyList<ZhihuInline> children, RenderOptions options)
    {
        var text = new TextBlock
        {
            Text = PlainText(children),
            FontFamily = options.ReadingFont,
            FontSize = options.FontSize,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        var chip = new Border
        {
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(4, 0, 4, 1),
            Margin = new Thickness(1, 0, 1, -3),
            VerticalAlignment = VerticalAlignment.Center,
            Child = text
        };

        void ApplyHighlightColors()
        {
            var isDark = ResolveIsDark(chip);
            chip.Background = new SolidColorBrush(isDark
                ? Color.FromArgb(95, 234, 179, 8)
                : Color.FromArgb(115, 253, 224, 71));
            text.Foreground = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];
        }

        ApplyHighlightColors();
        chip.Loaded += (_, _) => ApplyHighlightColors();
        chip.ActualThemeChanged += (_, _) => ApplyHighlightColors();
        return chip;
    }

    private UIElement RenderKeyboardChip(string key, RenderOptions options) => new Border
    {
        CornerRadius = new CornerRadius(4),
        Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"],
        BorderBrush = (Brush)Application.Current.Resources["ControlStrokeColorDefaultBrush"],
        BorderThickness = new Thickness(1, 1, 1, 2),
        Padding = new Thickness(5, 0, 5, 1),
        Margin = new Thickness(2, 0, 2, -3),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock
        {
            Text = key,
            FontFamily = CodeFontFamily,
            FontSize = Math.Max(11, options.FontSize - 2.5),
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"]
        }
    };

    private UIElement RenderFootnoteRefBadge(FootnoteRefInline footnoteRef, RenderOptions options)
    {
        var label = new TextBlock
        {
            Text = $"[{footnoteRef.Label}]",
            FontSize = Math.Max(10.5, options.FontSize - 3.5),
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"],
            VerticalAlignment = VerticalAlignment.Center
        };

        var tooltipText = BuildFootnoteTooltip(footnoteRef);
        var hasUrl = !string.IsNullOrWhiteSpace(footnoteRef.Url);

        if (hasUrl)
        {
            var url = UnwrapZhihuLink(footnoteRef.Url!);
            var isInternal = ZhihuLinkRouter.IsInternalZhihuUrl(url);
            var button = new Button
            {
                Content = label,
                Style = Style("FluentSubtleButtonStyle"),
                Padding = new Thickness(3, 0, 3, 1),
                MinWidth = 0,
                MinHeight = 0,
                CornerRadius = new CornerRadius(4),
                Margin = new Thickness(1, 0, 1, -2),
                VerticalAlignment = VerticalAlignment.Center
            };
            if (!string.IsNullOrWhiteSpace(tooltipText))
                ToolTipService.SetToolTip(button, tooltipText);
            button.Click += (_, _) => _ = ZhihuLinkRouter.OpenUrlAsync(url);
            AutomationProperties.SetName(
                button,
                isInternal ? $"注释 {footnoteRef.Label}，在应用内打开知乎内容" : $"注释 {footnoteRef.Label}");
            return button;
        }

        var badge = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(3, 0, 3, 1),
            Margin = new Thickness(1, 0, 1, -2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = label
        };
        if (!string.IsNullOrWhiteSpace(tooltipText))
            ToolTipService.SetToolTip(badge, tooltipText);
        return badge;
    }

    private static string? BuildFootnoteTooltip(FootnoteRefInline footnoteRef)
    {
        var hasText = !string.IsNullOrWhiteSpace(footnoteRef.CitationText);
        var hasUrl = !string.IsNullOrWhiteSpace(footnoteRef.Url);
        if (hasUrl)
        {
            var resolvedUrl = UnwrapZhihuLink(footnoteRef.Url!);
            var actionHint = ZhihuLinkRouter.GetLinkToolTip(resolvedUrl);
            if (hasText && !string.Equals(footnoteRef.CitationText, resolvedUrl, StringComparison.OrdinalIgnoreCase))
                return $"{footnoteRef.CitationText}\n{actionHint}";
            return actionHint;
        }
        if (hasText)
            return footnoteRef.CitationText;
        return null;
    }

    private UIElement RenderCode(CodeBlock code, RenderOptions options)
    {
        var normalizedCode = (code.Code ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n');
        var tokenizedLines = CodeSyntaxHighlighter.Tokenize(normalizedCode, code.Language);
        var languageDisplay = CodeSyntaxHighlighter.GetDisplayName(code.Language);
        var showLineNumbers = tokenizedLines.Count >= 2;
        var codeFontSize = Math.Max(12, options.FontSize - 2.5);
        var codeLineHeight = Math.Max(19, Math.Round(codeFontSize * 1.55));

        var container = new StackPanel { Spacing = 0 };

        // Header bar with language badge + line count + Copy button
        var headerGrid = new Grid
        {
            Padding = options.Compact ? new Thickness(10, 6, 8, 6) : new Thickness(14, 7, 10, 7)
        };

        var leftHeader = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };

        var langIcon = new FluentSymbolIcon
        {
            Symbol = FluentSymbol.Code,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"]
        };
        AutomationProperties.SetAccessibilityView(langIcon, AccessibilityView.Raw);
        var langPillContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        langPillContent.Children.Add(langIcon);
        langPillContent.Children.Add(new TextBlock
        {
            Text = languageDisplay,
            FontFamily = CodeFontFamily,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"]
        });

        var langPill = new Border
        {
            CornerRadius = new CornerRadius(5),
            Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"],
            Padding = new Thickness(8, 2, 8, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = langPillContent
        };
        leftHeader.Children.Add(langPill);

        if (showLineNumbers && !options.Compact)
        {
            leftHeader.Children.Add(new TextBlock
            {
                Text = $"{tokenizedLines.Count} 行",
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"]
            });
        }
        headerGrid.Children.Add(leftHeader);

        var copyIcon = new FluentSymbolIcon { Symbol = FluentSymbol.Copy, FontSize = 13 };
        AutomationProperties.SetAccessibilityView(copyIcon, AccessibilityView.Raw);
        var copyText = new TextBlock { Text = "复制", FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        var copyContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        copyContent.Children.Add(copyIcon);
        copyContent.Children.Add(copyText);

        var copyButtonName = $"复制 {languageDisplay} 代码";
        var copyButton = new Button
        {
            Content = copyContent,
            Style = Style("FluentSubtleButtonStyle"),
            Padding = new Thickness(8, 4, 8, 4),
            CornerRadius = new CornerRadius(4),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(copyButton, copyButtonName);
        copyButton.Click += async (_, _) =>
        {
            CopyToClipboard(normalizedCode);
            copyIcon.Symbol = FluentSymbol.Checkmark;
            copyText.Text = "已复制";
            AutomationProperties.SetName(copyButton, "已复制代码");
            await Task.Delay(1800);
            if (copyButton.IsLoaded)
            {
                copyIcon.Symbol = FluentSymbol.Copy;
                copyText.Text = "复制";
                AutomationProperties.SetName(copyButton, copyButtonName);
            }
        };
        headerGrid.Children.Add(copyButton);

        var headerBorder = new Border
        {
            BorderBrush = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(0, 0, 0, 1),
            CornerRadius = new CornerRadius(8, 8, 0, 0),
            Child = headerGrid
        };
        container.Children.Add(headerBorder);

        var codeSummary = $"{languageDisplay} 代码块，共 {tokenizedLines.Count} 行";
        var codeRich = new RichTextBlock
        {
            FontFamily = CodeFontFamily,
            FontSize = codeFontSize,
            LineHeight = codeLineHeight,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            IsTextSelectionEnabled = true,
            TextWrapping = TextWrapping.NoWrap,
            Padding = options.Compact ? new Thickness(12, 9, 14, 10) : new Thickness(14, 12, 16, 12)
        };
        AutomationProperties.SetName(codeRich, codeSummary);

        TextBlock? gutterText = null;
        UIElement scrollContent;
        if (showLineNumbers)
        {
            var bodyGrid = new Grid();
            bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            gutterText = new TextBlock
            {
                Text = string.Join('\n', Enumerable.Range(1, tokenizedLines.Count)),
                FontFamily = CodeFontFamily,
                FontSize = codeFontSize,
                LineHeight = codeLineHeight,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                TextAlignment = TextAlignment.Right,
                IsTextSelectionEnabled = false,
                Padding = options.Compact ? new Thickness(10, 9, 10, 10) : new Thickness(12, 12, 12, 12),
                MinWidth = tokenizedLines.Count >= 100 ? 46 : 36
            };
            AutomationProperties.SetAccessibilityView(gutterText, AccessibilityView.Raw);

            var gutterBorder = new Border
            {
                BorderBrush = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"],
                BorderThickness = new Thickness(0, 0, 1, 0),
                Child = gutterText
            };
            AutomationProperties.SetAccessibilityView(gutterBorder, AccessibilityView.Raw);

            bodyGrid.Children.Add(gutterBorder);
            Grid.SetColumn(codeRich, 1);
            bodyGrid.Children.Add(codeRich);
            scrollContent = bodyGrid;
        }
        else
        {
            scrollContent = codeRich;
        }

        var codeScroll = CreateHorizontalScrollViewer(scrollContent);
        AutomationProperties.SetName(codeScroll, codeSummary);
        container.Children.Add(codeScroll);

        var card = new Border
        {
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Child = container
        };
        AutomationProperties.SetName(card, codeSummary);

        void ApplySyntaxTheme()
        {
            var isDark = ResolveIsDark(card);
            card.Background = new SolidColorBrush(CodeSyntaxHighlighter.GetSurfaceColor(isDark));
            headerBorder.Background = new SolidColorBrush(CodeSyntaxHighlighter.GetHeaderSurfaceColor(isDark));
            if (gutterText is not null)
                gutterText.Foreground = new SolidColorBrush(CodeSyntaxHighlighter.GetGutterForegroundColor(isDark));

            var brushCache = new Dictionary<CodeTokenKind, SolidColorBrush>();
            SolidColorBrush BrushFor(CodeTokenKind kind)
            {
                if (!brushCache.TryGetValue(kind, out var brush))
                {
                    brush = new SolidColorBrush(CodeSyntaxHighlighter.GetColor(kind, isDark));
                    brushCache[kind] = brush;
                }
                return brush;
            }

            codeRich.Blocks.Clear();
            var paragraph = new Paragraph();
            for (var lineIdx = 0; lineIdx < tokenizedLines.Count; lineIdx++)
            {
                if (lineIdx > 0)
                    paragraph.Inlines.Add(new LineBreak());

                foreach (var token in tokenizedLines[lineIdx])
                {
                    var run = new Run
                    {
                        Text = token.Text,
                        Foreground = BrushFor(token.Kind)
                    };
                    if (token.Kind == CodeTokenKind.Comment)
                        run.FontStyle = FontStyle.Italic;
                    paragraph.Inlines.Add(run);
                }
            }
            codeRich.Blocks.Add(paragraph);
        }

        ApplySyntaxTheme();
        card.Loaded += (_, _) => ApplySyntaxTheme();
        card.ActualThemeChanged += (_, _) => ApplySyntaxTheme();

        return card;
    }

    private UIElement RenderList(bool ordered, int startNumber, IReadOnlyList<IReadOnlyList<ZhihuBlock>> items, RenderOptions options, SegmentRenderContext? segments = null)
    {
        var panel = new StackPanel
        {
            Spacing = options.Compact ? 4 : 8,
            Margin = new Thickness(options.Compact ? 8 : 14, 0, 0, 0)
        };
        for (var index = 0; index < items.Count; index++)
        {
            var row = new Grid { ColumnSpacing = options.Compact ? 6 : 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(new TextBlock
            {
                Text = ordered ? $"{startNumber + index}." : "•",
                MinWidth = options.Compact ? 16 : 22,
                FontFamily = options.ReadingFont,
                FontSize = options.FontSize,
                LineHeight = options.LineHeight,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            });
            var body = RenderBlocks(items[index], options, segments);
            Grid.SetColumn(body, 1);
            row.Children.Add(body);
            panel.Children.Add(row);
        }
        return panel;
    }

    private UIElement RenderTaskList(TaskListBlock taskList, RenderOptions options, SegmentRenderContext? segments = null)
    {
        var panel = new StackPanel
        {
            Spacing = options.Compact ? 4 : 8,
            Margin = new Thickness(options.Compact ? 6 : 10, 0, 0, 0)
        };

        foreach (var item in taskList.Items)
        {
            var row = new Grid
            {
                ColumnSpacing = options.Compact ? 6 : 10,
                Margin = new Thickness(item.IndentLevel * 16, 0, 0, 0)
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            UIElement marker;
            if (item.IsChecked.HasValue)
            {
                var checkedState = item.IsChecked.Value;
                marker = new FluentSymbolIcon
                {
                    Symbol = checkedState ? FluentSymbol.CheckboxChecked : FluentSymbol.CheckboxUnchecked,
                    FontSize = options.Compact ? 15 : 17,
                    Margin = new Thickness(0, Math.Max(2, (options.LineHeight - (options.Compact ? 15 : 17)) / 2 - 1), 0, 0),
                    VerticalAlignment = VerticalAlignment.Top,
                    Foreground = checkedState
                        ? (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"]
                        : (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
                };
            }
            else
            {
                marker = new TextBlock
                {
                    Text = "•",
                    MinWidth = options.Compact ? 16 : 20,
                    FontFamily = options.ReadingFont,
                    FontSize = options.FontSize,
                    LineHeight = options.LineHeight,
                    Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
                };
            }

            row.Children.Add(marker);
            var body = RenderBlocks(item.Blocks, options, segments);
            if (item.IsChecked == true)
                body.Opacity = 0.78;
            Grid.SetColumn(body, 1);
            row.Children.Add(body);
            panel.Children.Add(row);
        }

        return panel;
    }

    private UIElement RenderDetails(DetailsBlock details, RenderOptions options, SegmentRenderContext? segments = null)
    {
        var summaryBlock = new RichTextBlock
        {
            FontFamily = options.ReadingFont,
            FontSize = options.FontSize,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = false
        };
        var summaryParagraph = new Paragraph();
        AddInlines(summaryParagraph.Inlines, details.Summary, options);
        summaryBlock.Blocks.Add(summaryParagraph);

        return new Expander
        {
            Header = summaryBlock,
            IsExpanded = details.IsOpen,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = RenderBlocks(details.Blocks, options, segments)
        };
    }

    private UIElement RenderFootnotes(FootnotesBlock footnotes, RenderOptions options)
    {
        var cardContent = new StackPanel { Spacing = options.Compact ? 6 : 10 };

        var bookIcon = new FluentSymbolIcon
        {
            Symbol = FluentSymbol.Book,
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"]
        };
        AutomationProperties.SetAccessibilityView(bookIcon, AccessibilityView.Raw);
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        header.Children.Add(bookIcon);
        header.Children.Add(new TextBlock
        {
            Text = "参考资料 / 注释",
            FontSize = options.Compact ? 12.5 : 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        });
        cardContent.Children.Add(header);

        var entryFontSize = Math.Max(12, options.FontSize - 2.5);
        var entryLineHeight = Math.Round(entryFontSize * 1.5);
        var entryOptions = options with { FontSize = entryFontSize, LineHeight = entryLineHeight };

        foreach (var entry in footnotes.Entries)
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            row.Children.Add(new TextBlock
            {
                Text = $"[{entry.Label}]",
                FontFamily = CodeFontFamily,
                FontSize = Math.Max(11, entryFontSize - 0.5),
                FontWeight = FontWeights.SemiBold,
                LineHeight = entryLineHeight,
                Foreground = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"],
                MinWidth = 26
            });

            var rich = new RichTextBlock
            {
                FontFamily = options.ReadingFont,
                FontSize = entryFontSize,
                LineHeight = entryLineHeight,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = !options.Compact,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            };
            var paragraph = new Paragraph();
            if (entry.Inlines.Count > 0)
            {
                AddInlines(paragraph.Inlines, entry.Inlines, entryOptions);
            }
            else if (!string.IsNullOrWhiteSpace(entry.Url))
            {
                var target = UnwrapZhihuLink(entry.Url);
                var link = new Hyperlink();
                link.Inlines.Add(new Run { Text = target });
                link.Click += (_, _) => _ = ZhihuLinkRouter.OpenUrlAsync(target);
                paragraph.Inlines.Add(link);
            }
            rich.Blocks.Add(paragraph);

            Grid.SetColumn(rich, 1);
            row.Children.Add(rich);
            cardContent.Children.Add(row);
        }

        return new Border
        {
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"],
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = options.Compact ? new Thickness(12, 10, 12, 10) : new Thickness(16, 12, 16, 14),
            Margin = new Thickness(0, options.Compact ? 4 : 8, 0, 0),
            Child = cardContent
        };
    }

    private static UIElement RenderVideo(VideoBlock video, RenderOptions options)
    {
        var title = string.IsNullOrWhiteSpace(video.Title) ? "知乎视频" : video.Title;
        var sourceUrl = video.SourceUrl ?? video.DirectPlayUrl ??
            $"https://www.zhihu.com/video/{Uri.EscapeDataString(video.VideoId)}";
        var slate = new SolidColorBrush(Color.FromArgb(255, 26, 29, 36));
        var white = new SolidColorBrush(Colors.White);
        var card = new Border
        {
            MaxWidth = 720,
            MinHeight = 320,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Background = ResourceBrush("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = ResourceBrush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10)
        };

        var poster = new Image { Stretch = Stretch.UniformToFill };
        AutomationProperties.SetAccessibilityView(poster, AccessibilityView.Raw);
        if (!string.IsNullOrWhiteSpace(video.PosterUrl))
            AttachImageLoad(poster, token => ZhihuImageLoader.LoadAsync(video.PosterUrl, 1440, token));

        var playIcon = new FluentSymbolIcon { Symbol = FluentSymbol.Play, FontSize = 27, Foreground = white };
        AutomationProperties.SetAccessibilityView(playIcon, AccessibilityView.Raw);
        var playButton = new Button
        {
            Content = playIcon,
            Width = 64,
            Height = 64,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(32),
            Background = new SolidColorBrush(Color.FromArgb(154, 16, 19, 26)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(125, 255, 255, 255)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetAutomationId(playButton, "DocumentVideo_Play");
        AutomationProperties.SetName(playButton, "播放视频");
        ToolTipService.SetToolTip(playButton, "播放视频");

        var titleRow = new Grid { ColumnSpacing = 10 };
        titleRow.ColumnDefinitions.Add(new ColumnDefinition());
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleRow.Children.Add(new TextBlock
        {
            Text = title,
            FontFamily = options.ReadingFont,
            FontWeight = FontWeights.SemiBold,
            Foreground = white,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        });
        var badge = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(44, 255, 255, 255)),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 3, 7, 3),
            Child = new TextBlock { Text = "知乎视频", FontSize = 11, Foreground = white }
        };
        Grid.SetColumn(badge, 1);
        titleRow.Children.Add(badge);
        var overlay = new Border
        {
            VerticalAlignment = VerticalAlignment.Bottom,
            Padding = new Thickness(14, 16, 14, 10),
            Background = new LinearGradientBrush
            {
                StartPoint = new Point(0.5, 0),
                EndPoint = new Point(0.5, 1),
                GradientStops =
                {
                    new GradientStop { Color = Color.FromArgb(0, 16, 19, 26), Offset = 0 },
                    new GradientStop { Color = Color.FromArgb(222, 16, 19, 26), Offset = 1 }
                }
            },
            Child = titleRow
        };
        var previewSurface = new Grid
        {
            Height = 320,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { poster, overlay, playButton }
        };
        var preview = new Border { Background = slate, Child = previewSurface };
        card.Child = preview;
        card.SizeChanged += (_, e) => previewSurface.Height = Math.Max(0, e.NewSize.Width - 2) * 9 / 16;

        CancellationTokenSource? resolution = null;
        Action? releasePlayer = null;

        async Task PlayAsync()
        {
            if (!card.IsLoaded || resolution is not null)
                return;
            if (releasePlayer is not null && card.Child is MediaPlayerElement currentPlayer)
            {
                try { currentPlayer.MediaPlayer.Play(); }
                catch (COMException) { ShowError("视频播放失败，请重试或在浏览器中打开。"); }
                return;
            }

            using var request = new CancellationTokenSource();
            resolution = request;
            var token = request.Token;
            var loadingMessage = new TextBlock { Text = "正在解析视频流…", HorizontalAlignment = HorizontalAlignment.Center };
            AutomationProperties.SetLiveSetting(loadingMessage, AutomationLiveSetting.Polite);
            card.Child = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Spacing = 10,
                Children = { new ProgressRing { IsActive = true, Width = 24, Height = 24 }, loadingMessage }
            };

            try
            {
                var playUrl = video.DirectPlayUrl;
                if (string.IsNullOrWhiteSpace(playUrl))
                {
                    var content = App.Services.GetRequiredService<IZhihuContentService>();
                    playUrl = (await content.GetVideoStreamAsync(video.VideoId, token))?.PlayUrl;
                }
                token.ThrowIfCancellationRequested();
                if (!Uri.TryCreate(playUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                {
                    ShowError("没有找到可播放的视频流。");
                    return;
                }

                var playerElement = new MediaPlayerElement
                {
                    AreTransportControlsEnabled = true,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Height = 405,
                    Stretch = Stretch.Uniform,
                    PosterSource = poster.Source,
                    TransportControls = new MediaTransportControls { IsCompact = false, IsZoomButtonVisible = false }
                };
                AutomationProperties.SetName(playerElement, title);
                var player = new MediaPlayer { AutoPlay = true };
                MediaSource? mediaSource = null;
                var released = false;
                var dispatcher = card.DispatcherQueue;

                void OnMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args) =>
                    dispatcher.TryEnqueue(() =>
                    {
                        if (!released && card.IsLoaded)
                            ShowError("视频播放失败，请重试或在浏览器中打开。");
                    });

                void ReleasePlayer()
                {
                    if (released)
                        return;
                    released = true;
                    releasePlayer = null;
                    player.MediaFailed -= OnMediaFailed;
                    try
                    {
                        player.Pause();
                    }
                    catch (COMException)
                    {
                        // A failed media session may no longer accept playback commands.
                    }
                    finally
                    {
                        try
                        {
                            playerElement.SetMediaPlayer(null);
                        }
                        catch (COMException)
                        {
                            // Disposing the owned player still stops playback when its view is tearing down.
                        }
                        finally
                        {
                            player.Dispose();
                            mediaSource?.Dispose();
                        }
                    }
                }

                releasePlayer = ReleasePlayer;
                player.MediaFailed += OnMediaFailed;
                playerElement.Unloaded += (_, _) =>
                {
                    if (released)
                        return;
                    CancelResolution();
                    ReleasePlayer();
                };
                playerElement.SetMediaPlayer(player);
                playerElement.AutoPlay = true;
                mediaSource = MediaSource.CreateFromUri(uri);
                playerElement.Source = mediaSource;
                card.Child = playerElement;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception)
            {
                if (!token.IsCancellationRequested)
                    ShowError("无法加载视频，请重试或在浏览器中打开。");
            }
            finally
            {
                if (ReferenceEquals(resolution, request))
                    resolution = null;
            }
        }

        void CancelResolution()
        {
            resolution?.Cancel();
            resolution = null;
        }

        void ShowError(string message)
        {
            releasePlayer?.Invoke();
            var text = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center };
            AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Polite);
            var retry = new Button { Content = "重试" };
            retry.Click += async (_, _) => await PlayAsync();
            var browser = new Button { Content = "在浏览器中打开" };
            browser.Click += async (_, _) => await OpenExternalAsync(sourceUrl);
            card.Child = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12),
                Spacing = 10,
                Children =
                {
                    text,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Spacing = 8,
                        Children = { retry, browser }
                    }
                }
            };
        }

        var pin = CreateContextItem("固定视频到顶栏", FluentSymbol.Pin, () =>
        {
            if (PinnedItemsService.CreateFromUrl(sourceUrl, title) is { } item)
                App.Current.MainWindow?.PinItemWithFeedback(item);
            return Task.CompletedTask;
        });
        pin.IsEnabled = PinnedItemsService.CreateFromUrl(sourceUrl, title) is not null;
        card.ContextFlyout = new MenuFlyout
        {
            Items =
            {
                CreateContextItem("播放视频", FluentSymbol.Play, PlayAsync),
                CreateContextItem("在浏览器中打开", FluentSymbol.Open, () => OpenExternalAsync(sourceUrl)),
                pin,
                CreateContextItem("复制视频链接", FluentSymbol.Copy, () => { CopyToClipboard(sourceUrl); return Task.CompletedTask; })
            }
        };
        playButton.Click += async (_, _) => await PlayAsync();
        card.Unloaded += (_, _) =>
        {
            CancelResolution();
            releasePlayer?.Invoke();
        };
        card.Loaded += (_, _) =>
        {
            if (resolution is null && releasePlayer is null && card.Child != preview)
                card.Child = preview;
        };
        return card;
    }

    private UIElement RenderImage(ImageBlock block, RenderOptions options)
    {
        var resolvedUrl = UnwrapZhihuLink(block.Url);
        var imageAccessibleName = string.IsNullOrWhiteSpace(block.Caption) ? "正文配图" : block.Caption.Trim();
        var host = new Border { HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(host, imageAccessibleName);
        var load = new Button
        {
            Content = "点击加载配图",
            Style = Style("FluentSubtleButtonStyle"),
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            HorizontalAlignment = HorizontalAlignment.Center,
            Padding = new Thickness(12, 8, 12, 8)
        };
        AutomationProperties.SetName(
            load,
            string.IsNullOrWhiteSpace(block.Caption) ? "点击加载正文配图" : $"点击加载配图：{block.Caption.Trim()}");
        CancellationTokenSource? cancellation = null;
        var requested = !settings.Current.CollapseImagesByDefault;
        var imageLoaded = false;

        MenuFlyout BuildImageFlyout()
        {
            var flyout = new MenuFlyout();
            var openItem = new MenuFlyoutItem
            {
                Text = "在浏览器中打开原图",
                Icon = new FluentSymbolIcon { Symbol = FluentSymbol.Open }
            };
            openItem.Click += async (_, _) => await OpenExternalAsync(resolvedUrl);
            var copyItem = new MenuFlyoutItem
            {
                Text = "复制图片链接",
                Icon = new FluentSymbolIcon { Symbol = FluentSymbol.Copy }
            };
            copyItem.Click += (_, _) => CopyToClipboard(resolvedUrl);
            flyout.Items.Add(openItem);
            flyout.Items.Add(copyItem);
            return flyout;
        }

        async Task LoadImageAsync()
        {
            cancellation?.Cancel();
            cancellation?.Dispose();
            cancellation = new CancellationTokenSource();
            var token = cancellation.Token;
            var progress = new ProgressRing
            {
                IsActive = true,
                Width = options.Compact ? 20 : 24,
                Height = options.Compact ? 20 : 24,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetName(progress, "正在加载配图");
            host.Child = new Border
            {
                MinHeight = options.Compact ? 96 : 160,
                CornerRadius = new CornerRadius(8),
                Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"],
                Child = new Grid { Children = { progress } }
            };
            var source = await ZhihuImageLoader.LoadAsync(resolvedUrl, maxDecodeWidth: options.Compact ? 640 : 1200, cancellationToken: token);
            progress.IsActive = false;
            if (token.IsCancellationRequested) return;
            if (source is null)
            {
                load.Content = "图片加载失败 · 点击重试";
                host.Child = load;
                return;
            }
            var image = new Image
            {
                Source = source,
                MaxHeight = options.Compact ? 220 : 680,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = options.Compact ? HorizontalAlignment.Left : HorizontalAlignment.Center
            };
            if (block.Width > 0) image.MaxWidth = block.Width;
            AutomationProperties.SetName(image, imageAccessibleName);
            var imageBorder = new Border
            {
                CornerRadius = new CornerRadius(8),
                Child = image,
                ContextFlyout = BuildImageFlyout(),
                HorizontalAlignment = options.Compact ? HorizontalAlignment.Left : HorizontalAlignment.Center
            };
            var body = new StackPanel { Spacing = 6 };
            body.Children.Add(imageBorder);
            if (!string.IsNullOrWhiteSpace(block.Caption))
                body.Children.Add(new TextBlock
                {
                    Text = block.Caption,
                    FontFamily = options.ReadingFont,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                    Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                    TextAlignment = options.Compact ? TextAlignment.Left : TextAlignment.Center,
                    Margin = options.Compact ? new Thickness(0) : new Thickness(12, 0, 12, 0)
                });
            body.Loaded += (_, _) =>
            {
                var fade = new FadeInThemeAnimation();
                Storyboard.SetTarget(fade, body);
                var storyboard = new Storyboard();
                storyboard.Children.Add(fade);
                storyboard.Begin();
            };
            host.Child = body;
            imageLoaded = true;
        }

        load.Click += async (_, _) => { requested = true; await LoadImageAsync(); };
        host.Loaded += async (_, _) =>
        {
            if (requested && !imageLoaded && cancellation is null) await LoadImageAsync();
        };
        host.Unloaded += (_, _) =>
        {
            cancellation?.Cancel();
            cancellation?.Dispose();
            cancellation = null;
        };
        if (requested) _ = LoadImageAsync();
        else host.Child = load;
        return host;
    }

    private UIElement RenderTable(TableBlock table, RenderOptions options)
    {
        var richHeaders = table.Headers
            .Select(row => (IReadOnlyList<RichTableCell>)row.Select(cell => new RichTableCell([new TextInline(cell)], cell)).ToArray())
            .ToArray();
        var richRows = table.Rows
            .Select(row => (IReadOnlyList<RichTableCell>)row.Select(cell => new RichTableCell([new TextInline(cell)], cell)).ToArray())
            .ToArray();
        return RenderRichTable(new RichTableBlock(richHeaders, richRows, []), options);
    }

    private UIElement RenderRichTable(RichTableBlock table, RenderOptions options)
    {
        var rows = table.Headers.Concat(table.Rows).ToArray();
        var columns = rows.Length == 0 ? 0 : rows.Max(x => x.Count);
        var grid = new Grid();
        for (var column = 0; column < columns; column++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 96 });

        var zebraCells = new List<Border>();
        var cellFontSize = Math.Max(12, options.FontSize - 2);
        var cellLineHeight = Math.Round(cellFontSize * 1.48);
        var cellOptions = options with { FontSize = cellFontSize, LineHeight = cellLineHeight };

        for (var row = 0; row < rows.Length; row++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var isHeader = row < table.Headers.Count;
            var isLastRow = row == rows.Length - 1;
            var bodyRowIndex = row - table.Headers.Count;
            var isStriped = !isHeader && bodyRowIndex % 2 == 1;

            for (var column = 0; column < columns; column++)
            {
                var isLastCol = column == columns - 1;
                var align = column < table.Alignments.Count ? table.Alignments[column] : ZhihuTableAlignment.Default;
                var textAlign = align switch
                {
                    ZhihuTableAlignment.Center => TextAlignment.Center,
                    ZhihuTableAlignment.Right => TextAlignment.Right,
                    _ => TextAlignment.Left
                };

                var rich = new RichTextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = !options.Compact,
                    FontFamily = options.ReadingFont,
                    FontSize = cellFontSize,
                    LineHeight = cellLineHeight,
                    FontWeight = isHeader ? FontWeights.SemiBold : FontWeights.Normal,
                    TextAlignment = textAlign
                };
                var paragraph = new Paragraph { TextAlignment = textAlign };
                if (column < rows[row].Count)
                    AddInlines(paragraph.Inlines, rows[row][column].Inlines, cellOptions);
                rich.Blocks.Add(paragraph);

                var cell = new Border
                {
                    Style = Style(isHeader ? "TableHeaderCellStyle" : "TableCellStyle"),
                    BorderThickness = new Thickness(0, 0, isLastCol ? 0 : 1, isLastRow ? 0 : 1),
                    Padding = options.Compact ? new Thickness(10, 6, 10, 6) : new Thickness(12, 8, 12, 8),
                    Child = rich
                };
                if (isStriped)
                    zebraCells.Add(cell);

                Grid.SetRow(cell, row);
                Grid.SetColumn(cell, column);
                grid.Children.Add(cell);
            }
        }

        var tableName = $"表格，{rows.Length} 行 {columns} 列";
        AutomationProperties.SetName(grid, tableName);

        var scrollViewer = CreateHorizontalScrollViewer(grid);
        AutomationProperties.SetName(scrollViewer, tableName);

        var outerBorder = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(1),
            Child = scrollViewer
        };
        AutomationProperties.SetName(outerBorder, tableName);

        void ApplyZebraStripe()
        {
            var isDark = ResolveIsDark(outerBorder);
            var stripeBrush = new SolidColorBrush(isDark
                ? Color.FromArgb(14, 255, 255, 255)
                : Color.FromArgb(10, 0, 0, 0));
            foreach (var cell in zebraCells)
                cell.Background = stripeBrush;
        }

        ApplyZebraStripe();
        outerBorder.Loaded += (_, _) => ApplyZebraStripe();
        outerBorder.ActualThemeChanged += (_, _) => ApplyZebraStripe();

        return outerBorder;
    }

    private UIElement RenderLinkCard(LinkCardBlock link, RenderOptions options)
    {
        var resolvedUrl = UnwrapZhihuLink(link.Url);
        var isInternal = ZhihuLinkRouter.IsInternalZhihuUrl(resolvedUrl);
        var displayTitle = string.IsNullOrWhiteSpace(link.Title) ? resolvedUrl : link.Title.Trim();
        var domain = Uri.TryCreate(resolvedUrl, UriKind.Absolute, out var parsedUri) ? parsedUri.Host : null;
        var secondaryText = !string.IsNullOrWhiteSpace(link.Subtitle)
            ? (string.IsNullOrWhiteSpace(domain) ? link.Subtitle : $"{link.Subtitle} · {domain}")
            : domain;

        var layout = new Grid { ColumnSpacing = 12 };
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var badgeIcon = new FluentSymbolIcon
        {
            Symbol = FluentSymbol.Globe,
            FontSize = options.Compact ? 16 : 18,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"]
        };
        AutomationProperties.SetAccessibilityView(badgeIcon, AccessibilityView.Raw);
        var iconBadge = new Border
        {
            Width = options.Compact ? 32 : 36,
            Height = options.Compact ? 32 : 36,
            CornerRadius = new CornerRadius(8),
            Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"],
            VerticalAlignment = VerticalAlignment.Center,
            Child = badgeIcon
        };
        AutomationProperties.SetAccessibilityView(iconBadge, AccessibilityView.Raw);
        layout.Children.Add(iconBadge);

        var textStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        textStack.Children.Add(new TextBlock
        {
            Text = displayTitle,
            Style = Style("BodyStrongTextBlockStyle"),
            FontFamily = options.ReadingFont,
            FontSize = options.Compact ? 13 : 14,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.Wrap
        });
        if (!string.IsNullOrWhiteSpace(secondaryText))
        {
            textStack.Children.Add(new TextBlock
            {
                Text = secondaryText,
                Style = Style("CaptionTextBlockStyle"),
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
        }
        Grid.SetColumn(textStack, 1);
        layout.Children.Add(textStack);

        var openGlyph = new FluentSymbolIcon
        {
            Symbol = FluentSymbol.Open,
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"]
        };
        AutomationProperties.SetAccessibilityView(openGlyph, AccessibilityView.Raw);
        Grid.SetColumn(openGlyph, 2);
        layout.Children.Add(openGlyph);

        var flyout = new MenuFlyout();
        var openLink = new MenuFlyoutItem
        {
            Text = "打开链接",
            Icon = new FluentSymbolIcon { Symbol = FluentSymbol.Open }
        };
        AutomationProperties.SetAutomationId(openLink, "DocumentLinkCard_Open");
        AutomationProperties.SetName(openLink, "打开链接");
        AutomationProperties.SetAccessibilityView(openLink.Icon, AccessibilityView.Raw);
        openLink.Click += async (_, _) => await ZhihuLinkRouter.OpenUrlAsync(resolvedUrl);
        var pinLink = new MenuFlyoutItem
        {
            Text = "固定链接到顶栏",
            Icon = new FluentSymbolIcon { Symbol = FluentSymbol.Pin },
            IsEnabled = PinnedItemsService.CreateFromUrl(link.Url, link.Title) is not null
        };
        AutomationProperties.SetAutomationId(pinLink, "DocumentLinkCard_Pin");
        AutomationProperties.SetName(pinLink, $"固定链接到顶栏：{displayTitle}");
        AutomationProperties.SetAccessibilityView(pinLink.Icon, AccessibilityView.Raw);
        pinLink.Click += (_, _) =>
        {
            if (PinnedItemsService.CreateFromUrl(link.Url, link.Title) is { } item)
                App.Current.MainWindow?.PinItemWithFeedback(item);
        };
        var copyLink = new MenuFlyoutItem
        {
            Text = "复制链接",
            Icon = new FluentSymbolIcon { Symbol = FluentSymbol.Copy }
        };
        AutomationProperties.SetAutomationId(copyLink, "DocumentLinkCard_Copy");
        AutomationProperties.SetName(copyLink, "复制链接");
        AutomationProperties.SetAccessibilityView(copyLink.Icon, AccessibilityView.Raw);
        copyLink.Click += (_, _) => CopyToClipboard(resolvedUrl);
        flyout.Items.Add(openLink);
        flyout.Items.Add(pinLink);
        flyout.Items.Add(copyLink);

        var button = new Button
        {
            Content = layout,
            Style = Style("FluentSubtleButtonStyle"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = options.Compact ? new Thickness(12, 10, 12, 10) : new Thickness(14, 12, 14, 12),
            CornerRadius = new CornerRadius(8),
            ContextFlyout = flyout
        };
        AutomationProperties.SetName(
            button,
            isInternal ? $"在应用内打开：{displayTitle}" : $"打开链接卡片：{displayTitle}");
        ToolTipService.SetToolTip(button, ZhihuLinkRouter.GetLinkToolTip(resolvedUrl));
        button.Click += (_, _) => _ = ZhihuLinkRouter.OpenUrlAsync(resolvedUrl);
        return new Border
        {
            Style = Style("FluentCardStyle"),
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(8),
            Child = button
        };
    }

    private UIElement RenderMath(string tex, string? url, double fontSize)
    {
        var mathName = $"数学公式：{tex}";
        var host = new Grid { HorizontalAlignment = HorizontalAlignment.Center };
        AutomationProperties.SetName(host, mathName);
        var fallback = new TextBlock
        {
            Text = tex,
            FontFamily = CodeFontFamily,
            FontSize = fontSize,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        };
        var image = new Image { Stretch = Stretch.Uniform, Visibility = Visibility.Collapsed };
        AutomationProperties.SetName(image, mathName);
        host.Children.Add(fallback);
        host.Children.Add(image);
        CancellationTokenSource? cancellation = null;
        async Task LoadAsync()
        {
            cancellation?.Cancel();
            cancellation?.Dispose();
            cancellation = new CancellationTokenSource();
            var token = cancellation.Token;
            image.Visibility = Visibility.Collapsed;
            fallback.Visibility = Visibility.Visible;
            try
            {
                var color = new AccessibilitySettings().HighContrast
                    ? new UISettings().GetColorValue(UIColorType.Foreground)
                    : host.ActualTheme == ElementTheme.Dark ? Colors.White : Color.FromArgb(255, 27, 27, 27);
                var rendered = await math.RenderAsync(tex, url, color, host.XamlRoot?.RasterizationScale ?? 1, fontSize, token);
                token.ThrowIfCancellationRequested();
                image.Source = rendered.Bitmap;
                image.Width = rendered.Width;
                image.Height = rendered.Height;
                image.Visibility = Visibility.Visible;
                fallback.Visibility = Visibility.Collapsed;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception)
            {
                // TeX remains selectable when the equation service or native rasterizer is unavailable.
            }
        }
        host.Loaded += async (_, _) => await LoadAsync();
        host.ActualThemeChanged += async (_, _) => { if (host.IsLoaded) await LoadAsync(); };
        host.Unloaded += (_, _) => { cancellation?.Cancel(); cancellation?.Dispose(); cancellation = null; };
        return host;
    }

    public static string UnwrapZhihuLink(string url) =>
        ZhihuLinkParser.Parse(url).NormalizedUrl;

    public static Task OpenExternalAsync(string url) =>
        ZhihuLinkRouter.OpenExternalBrowserAsync(url);

    public static void CopyToClipboard(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        try
        {
            var data = new DataPackage();
            data.SetText(text);
            Clipboard.SetContent(data);
        }
        catch (Exception ex)
        {
            App.Current.MainWindow?.ShowNotice("复制失败", ex.Message);
        }
    }

    private static Style Style(string key) => (Style)Application.Current.Resources[key];
    private static Brush ResourceBrush(string key) => (Brush)Application.Current.Resources[key];

    private static string PlainText(IReadOnlyList<ZhihuInline> inlines) => string.Concat(inlines.Select(inline => inline switch
    {
        TextInline text => text.Text,
        BoldInline bold => PlainText(bold.Children),
        ItalicInline italic => PlainText(italic.Children),
        UnderlineInline underline => PlainText(underline.Children),
        StrikethroughInline strike => PlainText(strike.Children),
        HighlightInline highlight => PlainText(highlight.Children),
        SuperscriptInline sup => PlainText(sup.Children),
        SubscriptInline sub => PlainText(sub.Children),
        KeyboardInline kbd => kbd.Key,
        FootnoteRefInline footnote => $"[{footnote.Label}]",
        CodeInline code => code.Code,
        LinkInline link => PlainText(link.Children),
        MentionInline mention => mention.DisplayText,
        InlineImageInline inlineImage => inlineImage.AltText ?? "",
        MathInline equation => equation.Tex,
        ImageInline img => img.Alt ?? "",
        LineBreakInline => "\n",
        _ => ""
    }));
}
