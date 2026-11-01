using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace QqAiAssistant.App.Presentation;

/// <summary>
/// Renders a deliberately small, non-executable answer format. No HTML, WebView, image loading,
/// arbitrary file links, or automatic navigation is supported here.
/// </summary>
public sealed class AnswerView : ContentControl
{
    private static readonly Brush Ink = FrozenBrush("#201A20");
    private static readonly Brush Muted = FrozenBrush("#776D78");
    private static readonly Brush Accent = FrozenBrush("#6A005E");
    private static readonly Brush Soft = FrozenBrush("#F6EFF5");
    private static readonly Brush Line = FrozenBrush("#E8DFE7");
    private readonly TextBlock _feedback;

    public AnswerView(PresentationDocument document)
    {
        Document = document ?? throw new ArgumentNullException(nameof(document));
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        Focusable = false;
        AutomationProperties.SetName(this, "AI 回答，按主题显示，可展开原文与相关资料");

        var root = new StackPanel();
        foreach (var section in document.Sections)
            root.Children.Add(CreateSection(section));

        var footer = new DockPanel { Margin = new Thickness(0, 9, 0, 0), LastChildFill = true };
        var copy = MakeQuietButton("复制回答");
        copy.FontSize = 12;
        copy.ToolTip = "复制排版后的正文和简短出处编号，不含内部消息编号";
        DockPanel.SetDock(copy, Dock.Right);
        _feedback = Caption(string.Empty);
        _feedback.VerticalAlignment = VerticalAlignment.Center;
        copy.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(Document.CopyText);
                _feedback.Text = "已复制回答";
            }
            catch (ExternalException)
            {
                _feedback.Text = "剪贴板暂时被其他程序占用，请再试一次。";
            }
            catch (InvalidOperationException)
            {
                _feedback.Text = "暂时无法复制，请选中文字后按 Ctrl+C。";
            }
        };
        footer.Children.Add(copy);
        footer.Children.Add(_feedback);
        root.Children.Add(footer);
        Content = root;
    }

    public PresentationDocument Document { get; }

    private FrameworkElement CreateSection(PresentationSection section)
    {
        var body = new StackPanel { Margin = new Thickness(0, 3, 0, 0) };
        var sourceDetails = new StackPanel();
        var cards = new Dictionary<int, Border>();
        foreach (var citation in section.Citations)
        {
            if (cards.ContainsKey(citation.Number)) continue;
            var detail = CreateSourceCard(citation);
            cards.Add(citation.Number, detail);
            sourceDetails.Children.Add(detail);
        }

        void ToggleSource(int number)
        {
            if (!cards.TryGetValue(number, out var card)) return;
            card.Visibility = card.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            if (card.Visibility == Visibility.Visible)
                _ = card.Dispatcher.InvokeAsync(() => card.BringIntoView());
        }

        if (section.Blocks.Count > 0)
            body.Children.Add(CreateBody(section.Blocks, ToggleSource));

        if (cards.Count > 0)
        {
            var references = new WrapPanel { Margin = new Thickness(0, 6, 0, 1) };
            var label = Caption("原文依据");
            label.VerticalAlignment = VerticalAlignment.Center;
            label.Margin = new Thickness(0, 0, 7, 0);
            references.Children.Add(label);
            foreach (var citation in section.Citations.DistinctBy(item => item.Number))
            {
                var number = citation.Number;
                var button = MakeQuietButton($"[{number}]");
                button.Padding = new Thickness(9, 3, 9, 3);
                button.MinHeight = 28;
                button.Margin = new Thickness(0, 0, 5, 5);
                button.Background = Soft;
                button.ToolTip = citation.Label;
                AutomationProperties.SetName(button, $"展开原文 {number}：{citation.Label}");
                button.Click += (_, _) => ToggleSource(number);
                references.Children.Add(button);
            }
            body.Children.Add(references);
            body.Children.Add(sourceDetails);
        }

        if (section.Resources.Count > 0)
        {
            var title = new TextBlock
            {
                Text = "相关资料",
                FontWeight = FontWeights.SemiBold,
                FontSize = 12,
                Foreground = Muted,
                Margin = new Thickness(0, 13, 0, 8)
            };
            body.Children.Add(title);
            foreach (var resource in section.Resources)
                body.Children.Add(CreateResourceCard(resource, ToggleSource));
            var note = Caption("链接来自已引用原文；网页和文件内容尚未解析，仅在点击后打开。 ");
            note.Margin = new Thickness(0, 3, 0, 0);
            body.Children.Add(note);
        }
        if (!string.IsNullOrWhiteSpace(section.ResourceNotice))
        {
            var notice = Caption(section.ResourceNotice);
            notice.Margin = new Thickness(0, 5, 0, 0);
            body.Children.Add(notice);
        }

        if (string.IsNullOrWhiteSpace(section.Heading))
        {
            body.Margin = new Thickness(0, 0, 0, 14);
            return body;
        }

        var heading = new TextBlock
        {
            Text = section.Heading,
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 25,
            Foreground = Ink,
            Margin = new Thickness(0, 0, 4, 0)
        };
        var expander = new Expander
        {
            Header = heading,
            Content = body,
            IsExpanded = true,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 0, 0, 17),
            Padding = new Thickness(0, 8, 0, 0),
            BorderBrush = Line,
            BorderThickness = new Thickness(0, 1, 0, 0)
        };
        AutomationProperties.SetName(expander, $"主题：{section.Heading}");
        return expander;
    }

    private RichTextBox CreateBody(IReadOnlyList<PresentationBlock> blocks, Action<int> toggleSource)
    {
        var document = new FlowDocument
        {
            FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
            FontSize = 14.5,
            Foreground = Ink,
            LineHeight = 25,
            PagePadding = new Thickness(0),
            ColumnWidth = double.PositiveInfinity
        };
        foreach (var block in blocks)
        {
            var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 8) };
            if (block.IsBullet)
            {
                paragraph.Margin = new Thickness(13, 0, 0, 8);
                paragraph.TextIndent = -13;
                paragraph.Inlines.Add(new Run("• ") { Foreground = Muted });
            }
            foreach (var inline in block.Inlines)
            {
                var run = new Run(inline.Text)
                {
                    FontWeight = inline.Bold ? FontWeights.SemiBold : FontWeights.Normal
                };
                if (inline.Code)
                {
                    run.FontFamily = new FontFamily("Cascadia Mono, Consolas");
                    run.FontSize = 13;
                    run.Background = Soft;
                }

                if (inline.CitationNumber is int number)
                {
                    var link = new Hyperlink(new Run($"[{number}]"))
                    {
                        Foreground = Accent,
                        TextDecorations = null,
                        FontSize = 12,
                        FontWeight = FontWeights.SemiBold,
                        ToolTip = $"查看原文 {number}"
                    };
                    AutomationProperties.SetName(link, $"查看原文 {number}");
                    link.Click += (_, args) => { args.Handled = true; toggleSource(number); };
                    paragraph.Inlines.Add(link);
                }
                else if (AnswerLinkPolicy.TryGetWebUri(inline.Url, out var uri) && uri is not null)
                {
                    var link = new Hyperlink(run)
                    {
                        Foreground = Accent,
                        NavigateUri = uri,
                        ToolTip = $"打开原文链接 · {uri.Host}"
                    };
                    link.RequestNavigate += (_, args) => { args.Handled = true; OpenWebLink(uri); };
                    paragraph.Inlines.Add(link);
                }
                else
                    paragraph.Inlines.Add(run);
            }
            document.Blocks.Add(paragraph);
        }

        var richText = new RichTextBox
        {
            Document = document,
            IsReadOnly = true,
            IsDocumentEnabled = true,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Padding = new Thickness(0),
            Margin = new Thickness(0),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(richText, "AI 回答正文，可选择并复制文字");
        return richText;
    }

    private Border CreateSourceCard(PresentationCitation citation)
    {
        var panel = new StackPanel();
        var header = new DockPanel { LastChildFill = true };
        var close = MakeQuietButton("收起");
        close.FontSize = 11;
        close.Padding = new Thickness(7, 2, 7, 2);
        close.MinHeight = 25;
        DockPanel.SetDock(close, Dock.Right);
        header.Children.Add(close);
        header.Children.Add(new TextBlock
        {
            Text = $"[{citation.Number}] {citation.Label}",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = Accent,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 20,
            Margin = new Thickness(0, 0, 5, 0)
        });
        panel.Children.Add(header);
        var original = new TextBox
        {
            Text = citation.OriginalText,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            MinHeight = 0,
            Margin = new Thickness(0, 8, 0, 0),
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        AutomationProperties.SetName(original, $"原文 {citation.Number}，可选择并复制");
        panel.Children.Add(original);
        var card = new Border
        {
            Child = panel,
            Background = Soft,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12),
            Margin = new Thickness(0, 5, 0, 5),
            Visibility = Visibility.Collapsed
        };
        close.Click += (_, _) => card.Visibility = Visibility.Collapsed;
        return card;
    }

    private FrameworkElement CreateResourceCard(PresentationResource resource, Action<int> toggleSource)
    {
        var panel = new StackPanel();
        var uri = AnswerLinkPolicy.TryGetWebUri(resource.Url, out var parsedUri) ? parsedUri : null;
        if (uri is not null)
        {
            var open = MakeQuietButton(resource.Title + "  ↗");
            open.HorizontalContentAlignment = HorizontalAlignment.Left;
            open.Padding = new Thickness(0);
            open.MinHeight = 25;
            open.FontSize = 13;
            open.Content = new TextBlock { Text = resource.Title + "  ↗", TextWrapping = TextWrapping.Wrap };
            open.ToolTip = $"在浏览器打开 · {uri.Host}";
            AutomationProperties.SetName(open, $"打开相关资料：{resource.Title}，网站 {uri.Host}");
            open.Click += (_, _) => OpenWebLink(uri);
            panel.Children.Add(open);
        }
        else
            panel.Children.Add(new TextBlock
            {
                Text = resource.Title,
                FontSize = 13,
                FontWeight = FontWeights.Medium,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 22,
                Foreground = Ink
            });

        var footer = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        var detail = Caption(uri is not null ? $"{ResourceKind(resource.Kind)} · {uri.Host}" :
            $"{ResourceKind(resource.Kind)} · 暂无可打开链接，可查看原消息");
        detail.Margin = new Thickness(0, 0, 8, 0);
        detail.VerticalAlignment = VerticalAlignment.Center;
        footer.Children.Add(detail);
        if (resource.CitationNumber > 0)
        {
            var reference = MakeQuietButton($"原文 [{resource.CitationNumber}]");
            reference.FontSize = 11;
            reference.Padding = new Thickness(6, 2, 6, 2);
            reference.MinHeight = 24;
            reference.Click += (_, _) => toggleSource(resource.CitationNumber);
            footer.Children.Add(reference);
        }
        panel.Children.Add(footer);
        return new Border
        {
            Child = panel,
            Background = Brushes.White,
            BorderBrush = Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 9, 12, 9),
            Margin = new Thickness(0, 0, 0, 7)
        };
    }

    private void OpenWebLink(Uri uri)
    {
        // Validate again at the only navigation boundary. This path is reached by an explicit click only.
        if (!AnswerLinkPolicy.TryGetWebUri(uri.AbsoluteUri, out var safeUri) || safeUri is null) return;
        try
        {
            _ = Process.Start(new ProcessStartInfo(safeUri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Win32Exception)
        {
            _feedback.Text = "无法打开默认浏览器，请在原文中复制链接。";
        }
        catch (InvalidOperationException)
        {
            _feedback.Text = "暂时无法打开链接，请稍后再试。";
        }
    }

    private static string ResourceKind(string kind) => kind.ToLowerInvariant() switch
    {
        "file" or "文件" or "群文件" => "群文件",
        "image" or "图片" => "图片",
        "video" or "视频" => "视频",
        "audio" or "音频" => "音频",
        _ => "网页"
    };

    private static TextBlock Caption(string text) => new()
    {
        Text = text,
        FontSize = 11,
        Foreground = Muted,
        TextWrapping = TextWrapping.Wrap,
        LineHeight = 19
    };

    private static Button MakeQuietButton(string text) => new()
    {
        Content = text,
        Background = Brushes.Transparent,
        BorderBrush = Brushes.Transparent,
        Foreground = Accent,
        MinHeight = 29,
        Padding = new Thickness(8, 4, 8, 4)
    };

    private static Brush FrozenBrush(string value)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromInvariantString(value)!;
        brush.Freeze();
        return brush;
    }
}
