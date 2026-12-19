using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI.Text;
using Windows.UI.ViewManagement;
using ZhihuFluent.App.Services;
using ZhihuKernel.Abstractions.Models;
using FluentSymbol = FluentIcons.Common.Symbol;
using FluentSymbolIcon = FluentIcons.WinUI.SymbolIcon;
using FontWeights = Microsoft.UI.Text.FontWeights;

namespace ZhihuFluent.App.Rendering;

public sealed class NativeZhihuDocumentRenderer(NativeMathSvgRasterizer math, AppSettingsService settings)
{
    private readonly record struct RenderOptions(double FontSize, double LineHeight, bool Compact);

    public StackPanel Render(ZhihuDocument document)
    {
        var options = new RenderOptions(settings.Current.FontSize, settings.Current.LineHeight, Compact: false);
        return RenderBlocks(document.Blocks, options);
    }

    public StackPanel RenderCompact(ZhihuDocument document, double fontSize = 14)
    {
        var options = new RenderOptions(fontSize, Math.Round(fontSize * 1.55), Compact: true);
        return RenderBlocks(document.Blocks, options);
    }

    private StackPanel RenderBlocks(IReadOnlyList<ZhihuBlock> blocks, RenderOptions options)
    {
        var panel = new StackPanel
        {
            Spacing = options.Compact ? 6 : 16,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        foreach (var block in blocks)
            panel.Children.Add(RenderBlock(block, options));
        return panel;
    }

    private UIElement RenderBlock(ZhihuBlock block, RenderOptions options) => block switch
    {
        ParagraphBlock paragraph => RenderParagraph(paragraph.Inlines, options),
        HeadingBlock heading => RenderHeading(heading, options),
        QuoteBlock quote => RenderQuote(quote, options),
        CodeBlock code => RenderCode(code, options),
        ListBlock list => RenderList(list, options),
        ImageBlock image => RenderImage(image, options),
        TableBlock table => RenderTable(table, options),
        LinkCardBlock link => RenderLinkCard(link, options),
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
                _ => (15.0, FontWeights.SemiBold, 10.0, 2.0)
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

    private UIElement RenderQuote(QuoteBlock quote, RenderOptions options)
    {
        var content = RenderBlocks(quote.Blocks, options with { FontSize = Math.Max(12, options.FontSize - 0.5) });
        content.Opacity = 0.9;
        return new Border
        {
            Style = Style("QuoteBorderStyle"),
            Padding = options.Compact ? new Thickness(12, 8, 12, 8) : new Thickness(16, 12, 16, 12),
            Child = content
        };
    }

    private RichTextBlock RenderParagraph(IReadOnlyList<ZhihuInline> inlines, RenderOptions options)
    {
        var text = new RichTextBlock
        {
            IsTextSelectionEnabled = !options.Compact,
            FontSize = options.FontSize,
            LineHeight = options.LineHeight,
            FontFamily = new FontFamily(!options.Compact && settings.Current.UseSerifFont ? "SimSun" : "Microsoft YaHei UI"),
            TextWrapping = TextWrapping.Wrap
        };
        var paragraph = new Paragraph();
        AddInlines(paragraph.Inlines, inlines, options);
        text.Blocks.Add(paragraph);
        return text;
    }

    private void AddInlines(InlineCollection target, IReadOnlyList<ZhihuInline> inlines, RenderOptions options)
    {
        foreach (var inline in inlines)
        {
            switch (inline)
            {
                case TextInline text:
                    target.Add(new Run { Text = text.Text });
                    break;
                case BoldInline bold:
                    var boldSpan = new Bold();
                    AddInlines(boldSpan.Inlines, bold.Children, options);
                    target.Add(boldSpan);
                    break;
                case ItalicInline italic:
                    var italicSpan = new Italic();
                    AddInlines(italicSpan.Inlines, italic.Children, options);
                    target.Add(italicSpan);
                    break;
                case StrikethroughInline strike:
                    target.Add(new Run
                    {
                        Text = PlainText(strike.Children),
                        TextDecorations = TextDecorations.Strikethrough
                    });
                    break;
                case CodeInline code:
                    target.Add(new Run
                    {
                        Text = code.Code,
                        FontFamily = new FontFamily("Cascadia Code, Consolas"),
                        FontSize = Math.Max(11, options.FontSize - 1),
                        Foreground = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"]
                    });
                    break;
                case LinkInline link:
                    var resolvedUrl = UnwrapZhihuLink(link.Url);
                    var hyperlink = new Hyperlink();
                    AddInlines(hyperlink.Inlines, link.Children, options);
                    hyperlink.Click += async (_, _) => await OpenExternalAsync(resolvedUrl);
                    target.Add(hyperlink);
                    break;
                case MathInline equation:
                    target.Add(new InlineUIContainer { Child = RenderMath(equation.Tex, equation.EquationSvgUrl, options.FontSize) });
                    break;
                case LineBreakInline:
                    target.Add(new LineBreak());
                    break;
            }
        }
    }

    private UIElement RenderCode(CodeBlock code, RenderOptions options)
    {
        var normalizedCode = (code.Code ?? "").TrimEnd('\r', '\n');
        var languageLabel = string.IsNullOrWhiteSpace(code.Language) ? "CODE" : code.Language.Trim();

        var container = new StackPanel { Spacing = 0 };

        var headerGrid = new Grid { Padding = options.Compact ? new Thickness(10, 6, 8, 6) : new Thickness(14, 8, 10, 8) };
        var langPill = new Border
        {
            CornerRadius = new CornerRadius(4),
            Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"],
            Padding = new Thickness(8, 2, 8, 2),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = languageLabel,
                FontFamily = new FontFamily("Cascadia Code, Consolas"),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            }
        };
        headerGrid.Children.Add(langPill);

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
            await Task.Delay(1500);
            if (copyButton.IsLoaded)
            {
                copyIcon.Symbol = FluentSymbol.Copy;
                copyText.Text = "复制";
            }
        };
        headerGrid.Children.Add(copyButton);

        container.Children.Add(new Border
        {
            BorderBrush = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = headerGrid
        });

        var codeBlock = new TextBlock
        {
            Text = normalizedCode,
            FontFamily = new FontFamily("Cascadia Code, Consolas"),
            FontSize = Math.Max(12, options.FontSize - 2),
            LineHeight = Math.Max(18, Math.Round((options.FontSize - 2) * 1.55)),
            IsTextSelectionEnabled = true,
            TextWrapping = TextWrapping.NoWrap,
            Padding = options.Compact ? new Thickness(12, 8, 12, 10) : new Thickness(14, 12, 14, 12)
        };

        container.Children.Add(new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = codeBlock
        });

        return new Border
        {
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"],
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Child = container
        };
    }

    private UIElement RenderList(ListBlock list, RenderOptions options)
    {
        var panel = new StackPanel
        {
            Spacing = options.Compact ? 4 : 10,
            Margin = new Thickness(options.Compact ? 6 : 10, 0, 0, 0)
        };
        for (var index = 0; index < list.Items.Count; index++)
        {
            var row = new Grid { ColumnSpacing = options.Compact ? 6 : 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(new TextBlock
            {
                Text = list.Ordered ? $"{index + 1}." : "•",
                MinWidth = options.Compact ? 16 : 20,
                FontSize = options.FontSize,
                LineHeight = options.LineHeight,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            });
            var body = RenderBlocks(list.Items[index], options);
            Grid.SetColumn(body, 1);
            row.Children.Add(body);
            panel.Children.Add(row);
        }
        return panel;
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
        var rows = table.Headers.Concat(table.Rows).ToArray();
        var columns = rows.Length == 0 ? 0 : rows.Max(x => x.Count);
        var grid = new Grid();
        for (var column = 0; column < columns; column++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 96 });
        for (var row = 0; row < rows.Length; row++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var isHeader = row < table.Headers.Count;
            var isLastRow = row == rows.Length - 1;
            for (var column = 0; column < columns; column++)
            {
                var isLastCol = column == columns - 1;
                var cell = new Border
                {
                    Style = Style(isHeader ? "TableHeaderCellStyle" : "TableCellStyle"),
                    BorderThickness = new Thickness(0, 0, isLastCol ? 0 : 1, isLastRow ? 0 : 1),
                    Padding = options.Compact ? new Thickness(10, 6, 10, 6) : new Thickness(12, 8, 12, 8),
                    Child = new TextBlock
                    {
                        Text = column < rows[row].Count ? rows[row][column] : "",
                        TextWrapping = TextWrapping.Wrap,
                        IsTextSelectionEnabled = !options.Compact,
                        FontSize = Math.Max(12, options.FontSize - 2),
                        FontWeight = isHeader ? FontWeights.SemiBold : FontWeights.Normal
                    }
                };
                Grid.SetRow(cell, row);
                Grid.SetColumn(cell, column);
                grid.Children.Add(cell);
            }
        }
        return new Border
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
            FontFamily = new FontFamily("Cascadia Code, Consolas"),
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
                    : host.ActualTheme == ElementTheme.Dark ? Colors.White : Windows.UI.Color.FromArgb(255, 27, 27, 27);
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
        StrikethroughInline strike => PlainText(strike.Children),
        CodeInline code => code.Code,
        LinkInline link => PlainText(link.Children),
        MathInline equation => equation.Tex,
        LineBreakInline => "\n",
        _ => ""
    }));
}
