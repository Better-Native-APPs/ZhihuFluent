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
using FontWeights = Microsoft.UI.Text.FontWeights;

namespace ZhihuFluent.App.Rendering;

public sealed class NativeZhihuDocumentRenderer(NativeMathSvgRasterizer math, AppSettingsService settings)
{
    public StackPanel Render(ZhihuDocument document)
    {
        var panel = new StackPanel { Spacing = 18, HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var block in document.Blocks) panel.Children.Add(RenderBlock(block));
        return panel;
    }

    private UIElement RenderBlock(ZhihuBlock block) => block switch
    {
        ParagraphBlock paragraph => RenderParagraph(paragraph.Inlines),
        HeadingBlock heading => new TextBlock
        {
            Text = PlainText(heading.Inlines), TextWrapping = TextWrapping.Wrap,
            Style = Style(heading.Level <= 2 ? "SubtitleTextBlockStyle" : "BodyStrongTextBlockStyle"),
            Margin = new Thickness(0, 12, 0, 0)
        },
        QuoteBlock quote => new Border { Style = Style("QuoteBorderStyle"), Child = Render(new ZhihuDocument(quote.Blocks)) },
        CodeBlock code => RenderCode(code),
        ListBlock list => RenderList(list),
        ImageBlock image => RenderImage(image),
        TableBlock table => RenderTable(table),
        LinkCardBlock link => RenderLinkCard(link),
        MathBlock equation => new ScrollViewer
        {
            Content = RenderMath(equation.Tex, equation.EquationSvgUrl),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalAlignment = HorizontalAlignment.Center
        },
        DividerBlock => new Rectangle { Style = Style("DocumentDividerStyle") },
        _ => new TextBlock { Text = "暂不支持的内容块", TextWrapping = TextWrapping.Wrap }
    };

    private RichTextBlock RenderParagraph(IReadOnlyList<ZhihuInline> inlines)
    {
        var text = new RichTextBlock
        {
            IsTextSelectionEnabled = true,
            FontSize = settings.Current.FontSize,
            LineHeight = settings.Current.LineHeight,
            FontFamily = new FontFamily(settings.Current.UseSerifFont ? "SimSun" : "Microsoft YaHei UI"),
            TextWrapping = TextWrapping.Wrap
        };
        var paragraph = new Paragraph();
        AddInlines(paragraph.Inlines, inlines);
        text.Blocks.Add(paragraph);
        return text;
    }

    private void AddInlines(InlineCollection target, IReadOnlyList<ZhihuInline> inlines)
    {
        foreach (var inline in inlines)
        {
            switch (inline)
            {
                case TextInline text: target.Add(new Run { Text = text.Text }); break;
                case BoldInline bold:
                    var boldSpan = new Bold();
                    AddInlines(boldSpan.Inlines, bold.Children);
                    target.Add(boldSpan);
                    break;
                case ItalicInline italic:
                    var italicSpan = new Italic();
                    AddInlines(italicSpan.Inlines, italic.Children);
                    target.Add(italicSpan);
                    break;
                case StrikethroughInline strike:
                    target.Add(new Run { Text = PlainText(strike.Children), TextDecorations = TextDecorations.Strikethrough });
                    break;
                case CodeInline code:
                    target.Add(new Run { Text = code.Code, FontFamily = new FontFamily("Cascadia Code"), FontSize = settings.Current.FontSize - 1 });
                    break;
                case LinkInline link:
                    var hyperlink = new Hyperlink();
                    AddInlines(hyperlink.Inlines, link.Children);
                    hyperlink.Click += async (_, _) => await OpenExternalAsync(link.Url);
                    target.Add(hyperlink);
                    break;
                case MathInline equation:
                    target.Add(new InlineUIContainer { Child = RenderMath(equation.Tex, equation.EquationSvgUrl) });
                    break;
                case LineBreakInline: target.Add(new LineBreak()); break;
            }
        }
    }

    private UIElement RenderCode(CodeBlock code)
    {
        var panel = new StackPanel { Spacing = 10 };
        var header = new Grid();
        header.Children.Add(new TextBlock
        {
            Text = code.Language ?? "代码", FontSize = 12, VerticalAlignment = VerticalAlignment.Center
        });
        var copy = new Button { Content = "复制", HorizontalAlignment = HorizontalAlignment.Right };
        copy.Click += (_, _) =>
        {
            try
            {
                var data = new DataPackage();
                data.SetText(code.Code);
                Clipboard.SetContent(data);
            }
            catch (Exception ex) { App.Current.MainWindow?.ShowNotice("复制失败", ex.Message); }
        };
        header.Children.Add(copy);
        panel.Children.Add(header);
        panel.Children.Add(new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new TextBlock
            {
                Text = code.Code, FontFamily = new FontFamily("Cascadia Code"),
                FontSize = Math.Max(12, settings.Current.FontSize - 2), IsTextSelectionEnabled = true
            }
        });
        return new Border { Style = Style("CodeBorderStyle"), Child = panel };
    }

    private UIElement RenderList(ListBlock list)
    {
        var panel = new StackPanel { Spacing = 10, Margin = new Thickness(12, 0, 0, 0) };
        for (var index = 0; index < list.Items.Count; index++)
        {
            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(new TextBlock
            {
                Text = list.Ordered ? $"{index + 1}." : "•", MinWidth = 20,
                FontSize = settings.Current.FontSize, LineHeight = settings.Current.LineHeight
            });
            var body = Render(new ZhihuDocument(list.Items[index]));
            Grid.SetColumn(body, 1);
            row.Children.Add(body);
            panel.Children.Add(row);
        }
        return panel;
    }

    private UIElement RenderImage(ImageBlock block)
    {
        var host = new Border { HorizontalAlignment = HorizontalAlignment.Stretch };
        var load = new Button
        {
            Content = "点击加载配图", Style = Style("FluentSubtleButtonStyle"),
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            HorizontalAlignment = HorizontalAlignment.Center, Padding = new Thickness(12, 8, 12, 8)
        };
        CancellationTokenSource? cancellation = null;
        var requested = !settings.Current.CollapseImagesByDefault;
        var imageLoaded = false;
        async Task LoadImageAsync()
        {
            cancellation?.Cancel();
            cancellation?.Dispose();
            cancellation = new CancellationTokenSource();
            var token = cancellation.Token;
            var progress = new ProgressRing
            {
                IsActive = true, Width = 24, Height = 24,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetName(progress, "正在加载配图");
            host.Child = new Border
            {
                MinHeight = 160, CornerRadius = new CornerRadius(8),
                Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"],
                Child = new Grid { Children = { progress } }
            };
            var source = await ZhihuImageLoader.LoadAsync(block.Url, maxDecodeWidth: 1200, cancellationToken: token);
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
                Source = source, MaxHeight = 680, Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            if (block.Width > 0) image.MaxWidth = block.Width;
            AutomationProperties.SetName(image, string.IsNullOrWhiteSpace(block.Caption) ? "配图" : block.Caption);
            var body = new StackPanel { Spacing = 8 };
            body.Children.Add(new Border { CornerRadius = new CornerRadius(8), Child = image });
            if (!string.IsNullOrWhiteSpace(block.Caption))
                body.Children.Add(new TextBlock
                {
                    Text = block.Caption, TextWrapping = TextWrapping.Wrap, FontSize = 12,
                    Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                    TextAlignment = TextAlignment.Center, Margin = new Thickness(12, 0, 12, 0)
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

    private UIElement RenderTable(TableBlock table)
    {
        var rows = table.Headers.Concat(table.Rows).ToArray();
        var columns = rows.Length == 0 ? 0 : rows.Max(x => x.Count);
        var grid = new Grid();
        for (var column = 0; column < columns; column++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 100 });
        for (var row = 0; row < rows.Length; row++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (var column = 0; column < columns; column++)
            {
                var cell = new Border
                {
                    Style = Style(row < table.Headers.Count ? "TableHeaderCellStyle" : "TableCellStyle"),
                    Child = new TextBlock
                    {
                        Text = column < rows[row].Count ? rows[row][column] : "",
                        TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
                        FontSize = Math.Max(12, settings.Current.FontSize - 2),
                        FontWeight = row < table.Headers.Count ? FontWeights.SemiBold : FontWeights.Normal
                    }
                };
                Grid.SetRow(cell, row);
                Grid.SetColumn(cell, column);
                grid.Children.Add(cell);
            }
        }
        return new ScrollViewer
        {
            Content = grid, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
    }

    private UIElement RenderLinkCard(LinkCardBlock link)
    {
        var panel = new StackPanel { Spacing = 6 };
        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        title.Children.Add(new FluentIcons.WinUI.SymbolIcon { Symbol = FluentSymbol.Link, FontSize = 20 });
        title.Children.Add(new TextBlock { Text = link.Title, TextWrapping = TextWrapping.Wrap, Style = Style("BodyStrongTextBlockStyle") });
        panel.Children.Add(title);
        if (!string.IsNullOrWhiteSpace(link.Subtitle))
            panel.Children.Add(new TextBlock { Text = link.Subtitle, TextWrapping = TextWrapping.Wrap, FontSize = 12 });
        var button = new HyperlinkButton
        {
            Content = panel, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(16)
        };
        button.Click += async (_, _) => await OpenExternalAsync(link.Url);
        return new Border { Style = Style("FluentCardStyle"), Padding = new Thickness(0), Child = button };
    }

    private UIElement RenderMath(string tex, string? url)
    {
        var host = new Grid { HorizontalAlignment = HorizontalAlignment.Center };
        var fallback = new TextBlock
        {
            Text = tex, FontFamily = new FontFamily("Cascadia Code"), FontSize = settings.Current.FontSize,
            TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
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
                var rendered = await math.RenderAsync(tex, url, color, host.XamlRoot?.RasterizationScale ?? 1, settings.Current.FontSize, token);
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

    private static async Task OpenExternalAsync(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return;
        try { await Windows.System.Launcher.LaunchUriAsync(uri); }
        catch (Exception ex) { App.Current.MainWindow?.ShowNotice("链接无法打开", ex.Message); }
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
