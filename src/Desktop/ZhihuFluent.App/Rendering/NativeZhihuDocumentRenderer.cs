using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Text;
using Windows.UI.ViewManagement;
using ZhihuFluent.App.Services;
using ZhihuKernel.Abstractions.Models;
using FluentIconVariant = FluentIcons.Common.IconVariant;
using FluentSymbol = FluentIcons.Common.Symbol;
using FluentSymbolIcon = FluentIcons.WinUI.SymbolIcon;
using FontWeights = Microsoft.UI.Text.FontWeights;

namespace ZhihuFluent.App.Rendering;

public sealed class NativeZhihuDocumentRenderer(NativeMathSvgRasterizer math, AppSettingsService settings)
{
    private readonly record struct RenderOptions(double FontSize, double LineHeight, bool Compact);

    private sealed record SegmentRenderContext(
        IReadOnlyDictionary<string, ZhihuSegmentInfo> ByPid,
        Action<ZhihuSegmentInfo, ZhihuSegmentMark, string>? OnSegmentClick,
        Func<ZhihuSegmentInfo, ZhihuSegmentMark, string, bool, Task<bool>>? OnSegmentLike);

    private sealed class HighlightCursor(IReadOnlyList<(int Start, int End)> ranges)
    {
        public int Offset { get; set; }
        public IReadOnlyList<(int Start, int End)> Ranges { get; } = ranges;
        public List<Run> HighlightedRuns { get; } = [];
    }

    private sealed class SegmentWrapPanel : Panel
    {
        public double HorizontalSpacing { get; set; } = 8;
        public double VerticalSpacing { get; set; } = 6;

        protected override Size MeasureOverride(Size availableSize)
        {
            var maxWidth = double.IsInfinity(availableSize.Width) || availableSize.Width <= 0
                ? double.PositiveInfinity
                : availableSize.Width;

            double rowWidth = 0;
            double rowHeight = 0;
            double totalWidth = 0;
            double totalHeight = 0;

            foreach (var child in Children)
            {
                child.Measure(new Size(maxWidth, double.PositiveInfinity));
                var desired = child.DesiredSize;
                if (rowWidth > 0 && rowWidth + HorizontalSpacing + desired.Width > maxWidth)
                {
                    totalWidth = Math.Max(totalWidth, rowWidth);
                    totalHeight += rowHeight + VerticalSpacing;
                    rowWidth = desired.Width;
                    rowHeight = desired.Height;
                }
                else
                {
                    if (rowWidth > 0)
                        rowWidth += HorizontalSpacing;
                    rowWidth += desired.Width;
                    rowHeight = Math.Max(rowHeight, desired.Height);
                }
            }

            if (rowWidth > 0)
            {
                totalWidth = Math.Max(totalWidth, rowWidth);
                totalHeight += rowHeight;
            }

            return new Size(double.IsInfinity(maxWidth) ? totalWidth : Math.Min(totalWidth, maxWidth), totalHeight);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            var maxWidth = finalSize.Width > 0 ? finalSize.Width : double.PositiveInfinity;
            double x = 0;
            double y = 0;
            double rowHeight = 0;

            foreach (var child in Children)
            {
                var desired = child.DesiredSize;
                var width = Math.Min(desired.Width, maxWidth);
                if (x > 0 && x + HorizontalSpacing + width > maxWidth)
                {
                    x = 0;
                    y += rowHeight + VerticalSpacing;
                    rowHeight = 0;
                }
                else if (x > 0)
                {
                    x += HorizontalSpacing;
                }

                child.Arrange(new Rect(x, y, width, desired.Height));
                x += width;
                rowHeight = Math.Max(rowHeight, desired.Height);
            }

            return new Size(finalSize.Width, y + rowHeight);
        }
    }

    private static readonly FontFamily CodeFontFamily = new("Cascadia Code, Consolas, Courier New");

    public StackPanel Render(ZhihuDocument document)
    {
        var options = new RenderOptions(settings.Current.FontSize, settings.Current.LineHeight, Compact: false);
        return RenderBlocks(document.Blocks, options);
    }

    public IReadOnlyList<UIElement> Render(
        ZhihuDocument document,
        IReadOnlyList<ZhihuSegmentInfo>? segmentInfos,
        Action<ZhihuSegmentInfo, ZhihuSegmentMark, string>? onSegmentClick = null,
        Func<ZhihuSegmentInfo, ZhihuSegmentMark, string, bool, Task<bool>>? onSegmentLike = null)
    {
        var options = new RenderOptions(settings.Current.FontSize, settings.Current.LineHeight, Compact: false);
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
        var options = new RenderOptions(fontSize, Math.Round(fontSize * 1.55), Compact: true);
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
            Spacing = options.Compact ? 6 : 16,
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
        TableBlock table => RenderTable(table, options),
        RichTableBlock richTable => RenderRichTable(richTable, options),
        LinkCardBlock link => RenderLinkCard(link, options),
        DetailsBlock details => RenderDetails(details, options, segments),
        FootnotesBlock footnotes => RenderFootnotes(footnotes, options),
        MathBlock equation => new ScrollViewer
        {
            Content = RenderMath(equation.Tex, equation.EquationSvgUrl, options.FontSize),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalAlignment = HorizontalAlignment.Center
        },
        DividerBlock => new Rectangle
        {
            Style = Style("DocumentDividerStyle"),
            Margin = options.Compact ? new Thickness(0, 4, 0, 4) : new Thickness(0, 10, 0, 10)
        },
        _ => new TextBlock { Text = "暂不支持的内容块", TextWrapping = TextWrapping.Wrap }
    };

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
            FontSize = fontSize,
            LineHeight = Math.Round(fontSize * 1.38),
            FontWeight = weight,
            TextWrapping = TextWrapping.Wrap,
            Foreground = level >= 5
                ? (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
                : (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"]
        };
        var paragraph = new Paragraph();
        AddInlines(paragraph.Inlines, heading.Inlines, options with { FontSize = fontSize });
        rich.Blocks.Add(paragraph);

        if (!options.Compact && level == 2)
        {
            return new Border
            {
                BorderBrush = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"],
                BorderThickness = new Thickness(3, 0, 0, 0),
                Padding = new Thickness(10, 1, 0, 1),
                Margin = new Thickness(0, topMargin, 0, bottomMargin),
                Child = rich
            };
        }

        rich.Margin = new Thickness(0, topMargin, 0, bottomMargin);
        return rich;
    }

    private UIElement RenderQuote(QuoteBlock quote, RenderOptions options, SegmentRenderContext? segments = null)
    {
        var content = RenderBlocks(quote.Blocks, options with { FontSize = Math.Max(12, options.FontSize - 0.5) }, segments);
        content.Opacity = 0.9;
        return new Border
        {
            Style = Style("QuoteBorderStyle"),
            Padding = options.Compact ? new Thickness(12, 8, 12, 8) : new Thickness(16, 12, 16, 12),
            Child = content
        };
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
        var titleBlock = new TextBlock
        {
            Text = titleText,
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
            FontFamily = new FontFamily(!options.Compact && settings.Current.UseSerifFont ? "SimSun" : "Microsoft YaHei UI"),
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
        var mergedRanges = BuildMergedHighlightRanges(segInfo, paragraphPlain);
        var highlightCursor = mergedRanges.Count > 0 ? new HighlightCursor(mergedRanges) : null;

        AddInlines(paragraph.Inlines, block.Inlines, options, highlightCursor);
        text.Blocks.Add(paragraph);

        if (highlightCursor is { HighlightedRuns.Count: > 0 })
        {
            void ApplySegmentHighlightTheme()
            {
                var isDark = ResolveIsDark(text);
                var brush = new SolidColorBrush(isDark
                    ? Color.FromArgb(255, 125, 186, 255)
                    : Color.FromArgb(255, 16, 98, 214));
                foreach (var run in highlightCursor.HighlightedRuns)
                    run.Foreground = brush;
            }

            ApplySegmentHighlightTheme();
            text.Loaded += (_, _) => ApplySegmentHighlightTheme();
            text.ActualThemeChanged += (_, _) => ApplySegmentHighlightTheme();
        }

        var visibleMarks = segInfo.Marks
            .Where(m => m.SegmentIds.Count > 0 || m.CommentCount > 0 || m.LikeCount > 0)
            .Take(4)
            .ToArray();

        if (visibleMarks.Length == 0)
            return text;

        var wrap = new SegmentWrapPanel { HorizontalSpacing = 8, VerticalSpacing = 6 };
        foreach (var mark in visibleMarks)
        {
            var snippet = ExtractMarkSnippet(segInfo.Text, paragraphPlain, mark.StartIndex, mark.EndIndex);
            wrap.Children.Add(BuildSegmentPill(segInfo, mark, snippet, segments!));
        }

        var container = new StackPanel { Spacing = 8 };
        container.Children.Add(text);
        container.Children.Add(wrap);
        return container;
    }

    private UIElement BuildSegmentPill(
        ZhihuSegmentInfo segInfo,
        ZhihuSegmentMark mark,
        string snippet,
        SegmentRenderContext segments)
    {
        var displaySnippet = TruncateSnippet(string.IsNullOrWhiteSpace(snippet) ? segInfo.Text : snippet, 26);

        var accentBar = new Border
        {
            Width = 3,
            Height = 16,
            CornerRadius = new CornerRadius(1.5),
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        var quoteIcon = new FluentSymbolIcon
        {
            Symbol = FluentSymbol.Bookmark,
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        };

        var snippetText = new TextBlock
        {
            Text = $"「{displaySnippet}」",
            FontSize = 12,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 240,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        if (!string.IsNullOrWhiteSpace(snippet))
            ToolTipService.SetToolTip(snippetText, snippet);

        // Comment count trigger button
        var commentRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        var commentIcon = new FluentSymbolIcon
        {
            Symbol = FluentSymbol.Comment,
            FontSize = 12,
            Foreground = (Brush)Application.Current.Resources["ZhihuVotePillForegroundBrush"],
            VerticalAlignment = VerticalAlignment.Center
        };
        var commentLabel = new TextBlock
        {
            Text = mark.CommentCount > 0 ? $"{FormatSegmentCount(mark.CommentCount)} 条划线评论" : "划线评论",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)Application.Current.Resources["ZhihuVotePillForegroundBrush"],
            VerticalAlignment = VerticalAlignment.Center
        };
        commentRow.Children.Add(commentIcon);
        commentRow.Children.Add(commentLabel);

        var commentButton = new Button
        {
            Content = commentRow,
            Style = Style("FluentSubtleButtonStyle"),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(6, 2, 6, 2),
            MinWidth = 0,
            MinHeight = 0,
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = segments.OnSegmentClick is not null && mark.SegmentIds.Count > 0
        };
        AutomationProperties.SetName(commentButton, $"查看划线评论：{displaySnippet}");
        commentButton.Click += (_, _) => segments.OnSegmentClick?.Invoke(segInfo, mark, snippet);

        // Compact like toggle button with optimistic update
        var liked = mark.IsLiked;
        var likeCount = mark.LikeCount;
        var likeBusy = false;

        var likeIcon = new FluentSymbolIcon
        {
            Symbol = FluentSymbol.ThumbLike,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        var likeText = new TextBlock
        {
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center
        };
        var likeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        likeRow.Children.Add(likeIcon);
        likeRow.Children.Add(likeText);

        var likeButton = new Button
        {
            Content = likeRow,
            Style = Style("FluentSubtleButtonStyle"),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(6, 2, 6, 2),
            MinWidth = 0,
            MinHeight = 0,
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = segments.OnSegmentLike is not null
        };
        AutomationProperties.SetName(likeButton, "点赞划线");

        void UpdateLikeVisual()
        {
            likeIcon.IconVariant = liked ? FluentIconVariant.Filled : FluentIconVariant.Regular;
            likeText.Text = likeCount > 0 ? FormatSegmentCount(likeCount) : "赞";
            var fg = liked
                ? (Brush)Application.Current.Resources["ZhihuVotePillForegroundBrush"]
                : (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
            likeIcon.Foreground = fg;
            likeText.Foreground = fg;
            likeText.FontWeight = liked ? FontWeights.SemiBold : FontWeights.Normal;
            likeButton.Background = liked
                ? (Brush)Application.Current.Resources["ZhihuVotePillBrush"]
                : new SolidColorBrush(Colors.Transparent);
        }

        UpdateLikeVisual();

        likeButton.Click += async (_, _) =>
        {
            if (likeBusy || segments.OnSegmentLike is null)
                return;
            likeBusy = true;
            var prevLiked = liked;
            var prevCount = likeCount;
            var nextLiked = !liked;
            liked = nextLiked;
            likeCount = Math.Max(0, likeCount + (nextLiked ? 1 : -1));
            UpdateLikeVisual();
            try
            {
                var ok = await segments.OnSegmentLike(segInfo, mark, snippet, nextLiked);
                if (!ok)
                {
                    liked = prevLiked;
                    likeCount = prevCount;
                    UpdateLikeVisual();
                }
            }
            catch (Exception)
            {
                liked = prevLiked;
                likeCount = prevCount;
                UpdateLikeVisual();
            }
            finally
            {
                likeBusy = false;
            }
        };

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };
        row.Children.Add(accentBar);
        row.Children.Add(quoteIcon);
        row.Children.Add(snippetText);
        row.Children.Add(commentButton);
        row.Children.Add(likeButton);

        var pill = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            Padding = new Thickness(0, 3, 6, 3),
            Child = row
        };

        void ApplyPillTheme()
        {
            var isDark = ResolveIsDark(pill);
            var accent = new SolidColorBrush(isDark
                ? Color.FromArgb(255, 117, 184, 255)
                : Color.FromArgb(255, 23, 114, 246));
            accentBar.Background = accent;
            quoteIcon.Foreground = accent;
            pill.Background = new SolidColorBrush(isDark
                ? Color.FromArgb(26, 117, 184, 255)
                : Color.FromArgb(14, 23, 114, 246));
        }

        ApplyPillTheme();
        pill.Loaded += (_, _) => ApplyPillTheme();
        pill.ActualThemeChanged += (_, _) => ApplyPillTheme();
        return pill;
    }

    private static List<(int Start, int End)> BuildMergedHighlightRanges(ZhihuSegmentInfo segInfo, string paragraphPlain)
    {
        var raw = new List<(int Start, int End)>();
        if (paragraphPlain.Length == 0)
            return raw;

        foreach (var mark in segInfo.Marks)
        {
            if (mark.EndIndex <= mark.StartIndex)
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
                raw.Add((start, end));
        }

        if (raw.Count <= 1)
            return raw;

        raw.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.End.CompareTo(b.End));
        var merged = new List<(int Start, int End)>(raw.Count) { raw[0] };
        for (var i = 1; i < raw.Count; i++)
        {
            var last = merged[^1];
            if (raw[i].Start <= last.End)
                merged[^1] = (last.Start, Math.Max(last.End, raw[i].End));
            else
                merged.Add(raw[i]);
        }
        return merged;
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

    private static string TruncateSnippet(string text, int maxChars)
    {
        var clean = string.Join(' ', text.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        if (clean.Length <= maxChars)
            return clean;
        var len = SafeUtf16Boundary(clean, maxChars, moveBackward: true);
        return clean[..len].TrimEnd() + "…";
    }

    private static string FormatSegmentCount(int count) =>
        count >= 10000 ? $"{count / 10000d:0.#}万" : Math.Max(0, count).ToString("N0");

    private void AddInlines(InlineCollection target, IReadOnlyList<ZhihuInline> inlines, RenderOptions options, HighlightCursor? highlightCursor = null)
    {
        foreach (var inline in inlines)
        {
            switch (inline)
            {
                case TextInline text:
                    AddTextInline(target, text.Text, highlightCursor);
                    break;
                case BoldInline bold:
                    var boldSpan = new Bold();
                    AddInlines(boldSpan.Inlines, bold.Children, options, highlightCursor);
                    target.Add(boldSpan);
                    break;
                case ItalicInline italic:
                    var italicSpan = new Italic();
                    AddInlines(italicSpan.Inlines, italic.Children, options, highlightCursor);
                    target.Add(italicSpan);
                    break;
                case UnderlineInline underline:
                    var underlineSpan = new Underline();
                    AddInlines(underlineSpan.Inlines, underline.Children, options, highlightCursor);
                    target.Add(underlineSpan);
                    break;
                case StrikethroughInline strike:
                    var strikeSpan = new Span { TextDecorations = TextDecorations.Strikethrough };
                    AddInlines(strikeSpan.Inlines, strike.Children, options, highlightCursor);
                    target.Add(strikeSpan);
                    break;
                case HighlightInline highlight:
                    if (highlightCursor is not null)
                        highlightCursor.Offset += PlainText(highlight.Children).Length;
                    target.Add(new InlineUIContainer { Child = RenderHighlightChip(highlight.Children, options) });
                    break;
                case SuperscriptInline sup:
                    var supSpan = new Span { FontSize = Math.Max(10, Math.Round(options.FontSize * 0.78)) };
                    Typography.SetVariants(supSpan, FontVariants.Superscript);
                    AddInlines(supSpan.Inlines, sup.Children, options with { FontSize = Math.Max(10, Math.Round(options.FontSize * 0.78)) }, highlightCursor);
                    target.Add(supSpan);
                    break;
                case SubscriptInline sub:
                    var subSpan = new Span { FontSize = Math.Max(10, Math.Round(options.FontSize * 0.78)) };
                    Typography.SetVariants(subSpan, FontVariants.Subscript);
                    AddInlines(subSpan.Inlines, sub.Children, options with { FontSize = Math.Max(10, Math.Round(options.FontSize * 0.78)) }, highlightCursor);
                    target.Add(subSpan);
                    break;
                case KeyboardInline kbd:
                    if (highlightCursor is not null)
                        highlightCursor.Offset += kbd.Key.Length;
                    target.Add(new InlineUIContainer { Child = RenderKeyboardChip(kbd.Key, options) });
                    break;
                case FootnoteRefInline footnoteRef:
                    if (highlightCursor is not null)
                        highlightCursor.Offset += footnoteRef.Label.Length + 2;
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
                    AddInlines(hyperlink.Inlines, link.Children, options, highlightCursor);
                    hyperlink.Click += async (_, _) => await OpenExternalAsync(resolvedUrl);
                    target.Add(hyperlink);
                    break;
                case MathInline equation:
                    if (highlightCursor is not null)
                        highlightCursor.Offset += equation.Tex.Length;
                    target.Add(new InlineUIContainer { Child = RenderMath(equation.Tex, equation.EquationSvgUrl, options.FontSize) });
                    break;
                case ImageInline imageInline:
                    if (highlightCursor is not null)
                        highlightCursor.Offset += (imageInline.Alt ?? "").Length;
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

    private static void AddTextInline(InlineCollection target, string text, HighlightCursor? cursor)
    {
        if (string.IsNullOrEmpty(text))
            return;

        if (cursor is null || cursor.Ranges.Count == 0)
        {
            target.Add(new Run { Text = text });
            return;
        }

        var spanStart = cursor.Offset;
        var spanEnd = spanStart + text.Length;
        cursor.Offset = spanEnd;

        var localPos = 0;
        foreach (var (rangeStart, rangeEnd) in cursor.Ranges)
        {
            if (rangeEnd <= spanStart)
                continue;
            if (rangeStart >= spanEnd)
                break;

            var hlStart = SafeUtf16Boundary(text, Math.Max(rangeStart - spanStart, localPos), moveBackward: true);
            if (hlStart < localPos)
                hlStart = localPos;
            var hlEnd = SafeUtf16Boundary(text, Math.Min(rangeEnd - spanStart, text.Length), moveBackward: false);

            if (hlStart > localPos)
                target.Add(new Run { Text = text[localPos..hlStart] });

            if (hlEnd > hlStart)
            {
                var run = new Run
                {
                    Text = text[hlStart..hlEnd],
                    TextDecorations = TextDecorations.Underline
                };
                cursor.HighlightedRuns.Add(run);
                target.Add(run);
                localPos = hlEnd;
            }
        }

        if (localPos < text.Length)
            target.Add(new Run { Text = text[localPos..] });
    }

    private UIElement RenderHighlightChip(IReadOnlyList<ZhihuInline> children, RenderOptions options)
    {
        var text = new TextBlock
        {
            Text = PlainText(children),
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
            var url = footnoteRef.Url!;
            button.Click += async (_, _) => await OpenExternalAsync(url);
            AutomationProperties.SetName(button, $"注释 {footnoteRef.Label}");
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
        if (hasText && hasUrl && !string.Equals(footnoteRef.CitationText, footnoteRef.Url, StringComparison.OrdinalIgnoreCase))
            return $"{footnoteRef.CitationText}\n{footnoteRef.Url}";
        if (hasText)
            return footnoteRef.CitationText;
        if (hasUrl)
            return footnoteRef.Url;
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

        var langPillContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        langPillContent.Children.Add(new FluentSymbolIcon
        {
            Symbol = FluentSymbol.Code,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"]
        });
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
        var copyText = new TextBlock { Text = "复制", FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        var copyContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        copyContent.Children.Add(copyIcon);
        copyContent.Children.Add(copyText);

        var copyButton = new Button
        {
            Content = copyContent,
            Style = Style("FluentSubtleButtonStyle"),
            Padding = new Thickness(8, 4, 8, 4),
            CornerRadius = new CornerRadius(4),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(copyButton, "复制代码");
        copyButton.Click += async (_, _) =>
        {
            CopyToClipboard(normalizedCode);
            copyIcon.Symbol = FluentSymbol.Checkmark;
            copyText.Text = "已复制";
            await Task.Delay(1800);
            if (copyButton.IsLoaded)
            {
                copyIcon.Symbol = FluentSymbol.Copy;
                copyText.Text = "复制";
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

            var gutterBorder = new Border
            {
                BorderBrush = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"],
                BorderThickness = new Thickness(0, 0, 1, 0),
                Child = gutterText
            };

            bodyGrid.Children.Add(gutterBorder);
            Grid.SetColumn(codeRich, 1);
            bodyGrid.Children.Add(codeRich);
            scrollContent = bodyGrid;
        }
        else
        {
            scrollContent = codeRich;
        }

        container.Children.Add(new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = scrollContent
        });

        var card = new Border
        {
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Child = container
        };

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

        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        header.Children.Add(new FluentSymbolIcon
        {
            Symbol = FluentSymbol.Book,
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"]
        });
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
                var link = new Hyperlink();
                link.Inlines.Add(new Run { Text = entry.Url });
                var target = entry.Url;
                link.Click += async (_, _) => await OpenExternalAsync(target);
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

    private UIElement RenderImage(ImageBlock block, RenderOptions options)
    {
        var resolvedUrl = UnwrapZhihuLink(block.Url);
        var host = new Border { HorizontalAlignment = HorizontalAlignment.Stretch };
        var load = new Button
        {
            Content = "点击加载配图",
            Style = Style("FluentSubtleButtonStyle"),
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            HorizontalAlignment = HorizontalAlignment.Center,
            Padding = new Thickness(12, 8, 12, 8)
        };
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
            AutomationProperties.SetName(image, string.IsNullOrWhiteSpace(block.Caption) ? "配图" : block.Caption);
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

        var outerBorder = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(1),
            Child = new ScrollViewer
            {
                Content = grid,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
            }
        };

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
        var domain = Uri.TryCreate(resolvedUrl, UriKind.Absolute, out var parsedUri) ? parsedUri.Host : null;
        var secondaryText = !string.IsNullOrWhiteSpace(link.Subtitle)
            ? (string.IsNullOrWhiteSpace(domain) ? link.Subtitle : $"{link.Subtitle} · {domain}")
            : domain;

        var layout = new Grid { ColumnSpacing = 12 };
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var iconBadge = new Border
        {
            Width = options.Compact ? 32 : 36,
            Height = options.Compact ? 32 : 36,
            CornerRadius = new CornerRadius(8),
            Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"],
            VerticalAlignment = VerticalAlignment.Center,
            Child = new FluentSymbolIcon
            {
                Symbol = FluentSymbol.Globe,
                FontSize = options.Compact ? 16 : 18,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"]
            }
        };
        layout.Children.Add(iconBadge);

        var textStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        textStack.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(link.Title) ? resolvedUrl : link.Title,
            Style = Style("BodyStrongTextBlockStyle"),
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
        Grid.SetColumn(openGlyph, 2);
        layout.Children.Add(openGlyph);

        var flyout = new MenuFlyout();
        var openInBrowser = new MenuFlyoutItem
        {
            Text = "在浏览器中打开",
            Icon = new FluentSymbolIcon { Symbol = FluentSymbol.Open }
        };
        openInBrowser.Click += async (_, _) => await OpenExternalAsync(resolvedUrl);
        var copyLink = new MenuFlyoutItem
        {
            Text = "复制链接",
            Icon = new FluentSymbolIcon { Symbol = FluentSymbol.Copy }
        };
        copyLink.Click += (_, _) => CopyToClipboard(resolvedUrl);
        flyout.Items.Add(openInBrowser);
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
        AutomationProperties.SetName(button, link.Title);
        button.Click += async (_, _) => await OpenExternalAsync(resolvedUrl);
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
        var host = new Grid { HorizontalAlignment = HorizontalAlignment.Center };
        var fallback = new TextBlock
        {
            Text = tex,
            FontFamily = CodeFontFamily,
            FontSize = fontSize,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        };
        var image = new Image { Stretch = Stretch.Uniform, Visibility = Visibility.Collapsed };
        AutomationProperties.SetName(image, $"公式 {tex}");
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

    public static string UnwrapZhihuLink(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return url;
        if (!string.Equals(uri.Host, "link.zhihu.com", StringComparison.OrdinalIgnoreCase)) return url;
        var query = uri.Query.TrimStart('?');
        foreach (var segment in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = segment.IndexOf('=');
            if (eq <= 0) continue;
            var key = segment[..eq];
            if (!string.Equals(key, "target", StringComparison.OrdinalIgnoreCase)) continue;
            var raw = segment[(eq + 1)..].Replace('+', ' ');
            var decoded = Uri.UnescapeDataString(raw);
            if (Uri.TryCreate(decoded, UriKind.Absolute, out var targetUri) &&
                targetUri.Scheme is "http" or "https")
                return targetUri.AbsoluteUri;
        }
        return url;
    }

    public static async Task OpenExternalAsync(string url)
    {
        var target = UnwrapZhihuLink(url);
        if (!Uri.TryCreate(target, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return;
        try { await Windows.System.Launcher.LaunchUriAsync(uri); }
        catch (Exception ex) { App.Current.MainWindow?.ShowNotice("链接无法打开", ex.Message); }
    }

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
        MathInline equation => equation.Tex,
        ImageInline img => img.Alt ?? "",
        LineBreakInline => "\n",
        _ => ""
    }));
}
