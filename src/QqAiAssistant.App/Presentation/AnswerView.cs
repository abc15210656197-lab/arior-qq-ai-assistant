using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace QqAiAssistant.App.Presentation;

/// <summary>
/// Renders a deliberately small, non-executable answer format. Navigation and attachment previews
/// are only initiated by an explicit click on a verified resource.
/// </summary>
public sealed class AnswerView : ContentControl
{
    private static readonly Brush Ink = FrozenBrush("#201A20");
    private static readonly Brush Muted = FrozenBrush("#776D78");
    private static readonly Brush Accent = FrozenBrush("#6A005E");
    private static readonly Brush Soft = FrozenBrush("#F6EFF5");
    private static readonly Brush Line = FrozenBrush("#E8DFE7");
    private readonly StackPanel _sections = new();
    private readonly TextBlock _feedback = Caption(string.Empty);
    private readonly bool _streaming;
    private readonly Func<PresentationAttachment, Task<string?>>? _openAttachment;
    private readonly Func<PresentationAttachment, Task<string?>>? _openAttachmentFolder;
    private readonly Func<PresentationCitation, Task>? _navigateSource;
    private TranslateTransform? _entranceOffset;

    public AnswerView(PresentationDocument document) : this(document, false) { }

    internal AnswerView(PresentationDocument document, bool streaming,
        Func<PresentationAttachment, Task<string?>>? openAttachment = null,
        Func<PresentationCitation, Task>? navigateSource = null,
        Func<PresentationAttachment, Task<string?>>? openAttachmentFolder = null,
        bool animateEntrance = false)
    {
        Document = document ?? throw new ArgumentNullException(nameof(document));
        _streaming = streaming;
        _openAttachment = openAttachment;
        _openAttachmentFolder = openAttachmentFolder;
        _navigateSource = navigateSource;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        Focusable = false;
        AutomationProperties.SetName(this, streaming ? "正在生成的 AI 回答" : "AI 回答，按主题显示，可查看原文与相关资料");

        foreach (var section in document.Sections)
            _sections.Children.Add(CreateSection(section));
        Content = _sections;
        if (streaming) return;
        if (document.Notice.Length > 0)
        {
            var notice = Caption(document.Notice);
            notice.Margin = new Thickness(0, 4, 0, 0);
            _sections.Children.Add(notice);
        }

        var footer = new DockPanel { Margin = new Thickness(0, 9, 0, 0), LastChildFill = true };
        var copy = MakeQuietButton("复制回答");
        copy.FontSize = 12;
        copy.ToolTip = "复制排版后的正文和简短出处编号，不含内部消息编号";
        DockPanel.SetDock(copy, Dock.Right);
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
        _sections.Children.Add(footer);

        if (animateEntrance && SystemParameters.ClientAreaAnimation)
        {
            Opacity = 0;
            RenderTransform = _entranceOffset = new TranslateTransform(0, 8);
            Loaded += StartEntrance;
            Unloaded += FinishEntrance;
        }
    }

    public PresentationDocument Document { get; private set; }

    private void StartEntrance(object sender, RoutedEventArgs args)
    {
        Loaded -= StartEntrance;
        if (_entranceOffset is not { } offset) return;
        if (!SystemParameters.ClientAreaAnimation)
        {
            FinishEntrance();
            return;
        }

        // Render-only movement keeps selection, citations and the final layout in place.
        // Set the resting values first so stopping or unloading can never leave text hidden.
        Opacity = 1;
        offset.Y = 0;
        var duration = new Duration(TimeSpan.FromMilliseconds(300));
        var fade = new DoubleAnimation(0, 1, duration)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        fade.Completed += (_, _) => FinishEntrance();
        offset.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, 0, duration)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        });
        BeginAnimation(OpacityProperty, fade);
    }

    private void FinishEntrance(object sender, RoutedEventArgs args) => FinishEntrance();

    private void FinishEntrance()
    {
        Loaded -= StartEntrance;
        Unloaded -= FinishEntrance;
        BeginAnimation(OpacityProperty, null);
        Opacity = 1;
        if (_entranceOffset is not { } offset) return;
        offset.BeginAnimation(TranslateTransform.YProperty, null);
        offset.Y = 0;
        if (ReferenceEquals(RenderTransform, offset)) RenderTransform = Transform.Identity;
        _entranceOffset = null;
    }

    internal void UpdateStreamingDocument(PresentationDocument document)
    {
        var unchanged = 0;
        while (unchanged < Document.Sections.Count && unchanged < document.Sections.Count &&
            SameDraftSection(Document.Sections[unchanged], document.Sections[unchanged]))
            unchanged++;
        if (unchanged < _sections.Children.Count)
            _sections.Children.RemoveRange(unchanged, _sections.Children.Count - unchanged);
        for (var index = unchanged; index < document.Sections.Count; index++)
            _sections.Children.Add(CreateSection(document.Sections[index]));
        Document = document;
    }

    private static bool SameDraftSection(PresentationSection first, PresentationSection second)
    {
        if (first.Heading != second.Heading || first.Blocks.Count != second.Blocks.Count ||
            !(first.HeadingInlines ?? []).SequenceEqual(second.HeadingInlines ?? [])) return false;
        for (var index = 0; index < first.Blocks.Count; index++)
        {
            var left = first.Blocks[index];
            var right = second.Blocks[index];
            if (left.IsBullet != right.IsBullet || left.TableHasHeader != right.TableHasHeader ||
                !left.Inlines.SequenceEqual(right.Inlines)) return false;
            if (left.TableRows is null || right.TableRows is null)
            {
                if (left.TableRows != right.TableRows) return false;
                continue;
            }
            if (left.TableRows.Count != right.TableRows.Count) return false;
            for (var row = 0; row < left.TableRows.Count; row++)
            {
                var cells = left.TableRows[row];
                var otherCells = right.TableRows[row];
                if (cells.Count != otherCells.Count || !cells.Zip(otherCells).All(pair => pair.First.SequenceEqual(pair.Second)))
                    return false;
            }
        }
        return true;
    }

    private FrameworkElement CreateSection(PresentationSection section)
    {
        var body = new StackPanel { Margin = new Thickness(0, 3, 0, 0) };
        var sourceDetails = new StackPanel();
        var cards = new Dictionary<int, Border>();
        var distinct = section.Citations.DistinctBy(item => item.Number).ToArray();
        foreach (var citation in distinct)
        {
            if (_navigateSource is not null && !citation.IsLocalAttachment) continue;
            var detail = CreateSourceCard(citation);
            cards.Add(citation.Number, detail);
            sourceDetails.Children.Add(detail);
        }

        async void ToggleSource(int number)
        {
            if (cards.TryGetValue(number, out var card))
            {
                card.Visibility = card.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
                if (card.Visibility == Visibility.Visible)
                    _ = card.Dispatcher.InvokeAsync(() => card.BringIntoView());
                return;
            }
            if (_navigateSource is null || distinct.FirstOrDefault(citation => citation.Number == number) is not { } source) return;
            try { await _navigateSource(source); }
            catch (Exception) { _feedback.Text = "暂时无法打开收件会话，请重试。"; }
        }

        if (section.Blocks.Count > 0)
            body.Children.Add(CreateBody(section.Blocks, ToggleSource));

        if (distinct.Length > 0)
        {
            // The body's inline [n] links already open each original; this row is only an index.
            // A long index is folded behind one line instead of filling several rows with chips.
            var chips = new WrapPanel();
            foreach (var citation in distinct)
            {
                var number = citation.Number;
                var button = MakeChip($"[{number}]");
                button.ToolTip = citation.Label;
                AutomationProperties.SetName(button, $"查看原文 {number}：{citation.Label}");
                button.Click += (_, _) => ToggleSource(number);
                chips.Children.Add(button);
            }
            var references = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
            if (distinct.Length <= FoldedCitationThreshold)
            {
                var label = Caption("原文依据");
                label.VerticalAlignment = VerticalAlignment.Center;
                label.Margin = new Thickness(0, 0, 6, 4);
                references.Children.Add(label);
                references.Children.Add(chips);
                body.Children.Add(references);
            }
            else
            {
                chips.Visibility = Visibility.Collapsed;
                chips.Margin = new Thickness(0, 4, 0, 0);
                var toggle = MakeChip($"原文依据 {distinct.Length} 条 · 展开");
                toggle.Background = Brushes.Transparent;
                toggle.Click += (_, _) =>
                {
                    chips.Visibility = chips.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
                    toggle.Content = $"原文依据 {distinct.Length} 条 · {(chips.Visibility == Visibility.Visible ? "收起" : "展开")}";
                };
                references.Children.Add(toggle);
                body.Children.Add(references);
                body.Children.Add(chips);
            }
            if (cards.Count > 0) body.Children.Add(sourceDetails);
        }

        if (section.Resources.Count > 0)
            body.Children.Add(CreateResources(section.Resources, ToggleSource));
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
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 25,
            Foreground = Ink,
            Margin = new Thickness(0, 0, 4, 0)
        };
        if (section.HeadingInlines is { } title) AddInlines(heading.Inlines, title, ToggleSource, bold: true);
        else heading.Text = section.Heading;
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
            FontSize = 14.5,
            Foreground = Ink,
            LineHeight = 25,
            PagePadding = new Thickness(0),
            ColumnWidth = double.PositiveInfinity
        };
        document.SetBinding(FlowDocument.FontFamilyProperty, new Binding(nameof(FontFamily)) { Source = this });
        foreach (var block in blocks)
        {
            if (block.TableRows is { Count: > 0 } rows)
            {
                document.Blocks.Add(CreateTable(rows, block.TableHasHeader, toggleSource));
                continue;
            }
            var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 8) };
            if (block.IsBullet)
            {
                paragraph.Margin = new Thickness(13, 0, 0, 8);
                paragraph.TextIndent = -13;
                paragraph.Inlines.Add(new Run("• ") { Foreground = Muted });
            }
            AddInlines(paragraph.Inlines, block.Inlines, toggleSource);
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

    private void AddInlines(InlineCollection target, IReadOnlyList<PresentationInline> inlines, Action<int> toggleSource,
        bool bold = false)
    {
        foreach (var inline in inlines)
        {
            var run = new Run(inline.Text)
            {
                FontWeight = inline.Bold || bold ? FontWeights.SemiBold : FontWeights.Normal
            };
            if (inline.Code)
            {
                run.FontFamily = new FontFamily("Cascadia Mono, Consolas");
                run.FontSize = 13;
                run.Background = Soft;
            }

            if (inline.CitationNumber is int number)
            {
                if (_streaming)
                {
                    run.Foreground = Accent;
                    run.FontSize = 12;
                    run.FontWeight = FontWeights.SemiBold;
                    target.Add(run);
                    continue;
                }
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
                target.Add(link);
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
                target.Add(link);
            }
            else
                target.Add(run);
        }
    }

    // A real grid instead of raw "|" text. Columns share the width by how much text they carry, so a
    // short label column does not take as much room as a long notes column; cells wrap.
    private Table CreateTable(IReadOnlyList<IReadOnlyList<IReadOnlyList<PresentationInline>>> rows, bool hasHeader,
        Action<int> toggleSource)
    {
        var columns = rows.Max(row => row.Count);
        var table = new Table
        {
            CellSpacing = 0,
            BorderBrush = Line,
            BorderThickness = new Thickness(1, 1, 0, 0),
            Margin = new Thickness(0, 2, 0, 12),
            FontSize = 13.5,
            LineHeight = 21
        };
        // Weights follow average text length but no column gets less than a third of the widest
        // (FlowDocument columns have no MinWidth); with many columns they share equally.
        var lengths = Enumerable.Range(0, columns).Select(index =>
            rows.Average(row => index < row.Count ? row[index].Sum(inline => inline.Text.Length) : 0)).ToArray();
        var widest = Math.Max(1, lengths.Max());
        foreach (var length in lengths)
            table.Columns.Add(new TableColumn
            {
                Width = new GridLength(columns > 6 ? 1 : Math.Max(Math.Max(length, 1), widest / 3), GridUnitType.Star)
            });
        var group = new TableRowGroup();
        for (var rowIndex = 0; rowIndex < rows.Count; rowIndex++)
        {
            var header = hasHeader && rowIndex == 0;
            var row = new TableRow { Background = header ? Soft : Brushes.Transparent };
            for (var column = 0; column < columns; column++)
            {
                var paragraph = new Paragraph { Margin = new Thickness(0) };
                if (column < rows[rowIndex].Count) AddInlines(paragraph.Inlines, rows[rowIndex][column], toggleSource, header);
                row.Cells.Add(new TableCell(paragraph)
                {
                    BorderBrush = Line,
                    BorderThickness = new Thickness(0, 0, 1, 1),
                    Padding = new Thickness(8, 5, 8, 5)
                });
            }
            group.Rows.Add(row);
        }
        table.RowGroups.Add(group);
        return table;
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

    // Images are titled "[图片]" and are never loaded here, so one line per image only repeated the same
    // card. They are summarised on one line with their originals; files and web pages become compact rows,
    // and a long list is folded after the first few.
    private FrameworkElement CreateResources(IReadOnlyList<PresentationResource> resources, Action<int> toggleSource)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        panel.Children.Add(new TextBlock
        {
            Text = "相关资料",
            FontWeight = FontWeights.SemiBold,
            FontSize = 12,
            Foreground = Muted,
            Margin = new Thickness(0, 0, 0, 4)
        });
        var images = resources.Where(resource => ResourceKind(resource.Kind) == "图片").ToArray();
        var others = resources.Where(resource => ResourceKind(resource.Kind) != "图片").ToArray();
        var hidden = new StackPanel { Visibility = Visibility.Collapsed };
        for (var index = 0; index < others.Length; index++)
            (index < FoldedResourceThreshold ? panel : hidden).Children.Add(CreateResourceRow(others[index], toggleSource));
        if (hidden.Children.Count > 0)
        {
            var more = MakeChip($"展开其余 {hidden.Children.Count} 项");
            more.Background = Brushes.Transparent;
            more.HorizontalAlignment = HorizontalAlignment.Left;
            more.Click += (_, _) =>
            {
                hidden.Visibility = hidden.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
                more.Content = hidden.Visibility == Visibility.Visible ? "收起" : $"展开其余 {hidden.Children.Count} 项";
            };
            panel.Children.Add(hidden);
            panel.Children.Add(more);
        }
        if (images.Length > 0)
        {
            var line = new WrapPanel { Margin = new Thickness(0, 3, 0, 0) };
            var label = Caption($"图片 {images.Length} 张（未在此加载）· 所在原文");
            label.VerticalAlignment = VerticalAlignment.Center;
            label.Margin = new Thickness(0, 0, 6, 4);
            line.Children.Add(label);
            foreach (var number in images.Select(image => image.CitationNumber).Where(number => number > 0).Distinct())
            {
                var reference = MakeChip($"[{number}]");
                reference.Click += (_, _) => toggleSource(number);
                AutomationProperties.SetName(reference, $"查看含图片的原文 {number}");
                line.Children.Add(reference);
            }
            var openable = images.Where(image => image.Attachment is not null).ToArray();
            var links = new StackPanel { Visibility = Visibility.Collapsed };
            for (var index = 0; index < openable.Length; index++)
                links.Children.Add(CreateResourceRow(openable[index] with { Title = $"图片 {index + 1}" }, toggleSource));
            if (openable.Length > 0)
            {
                var show = MakeChip($"查看图片附件（{openable.Length}）");
                show.Background = Brushes.Transparent;
                show.Click += (_, _) =>
                {
                    links.Visibility = links.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
                    show.Content = links.Visibility == Visibility.Visible ? "收起图片附件" : $"查看图片附件（{openable.Length}）";
                };
                line.Children.Add(show);
            }
            panel.Children.Add(line);
            if (openable.Length > 0) panel.Children.Add(links);
        }
        return panel;
    }

    private FrameworkElement CreateResourceRow(PresentationResource resource, Action<int> toggleSource)
    {
        var row = new WrapPanel { Margin = new Thickness(0, 0, 0, 2) };
        var attachment = resource.Attachment;
        var kind = ResourceKind(resource.Kind);
        Button? open = null;
        Button? folder = null;
        var status = Caption(string.Empty);
        status.Visibility = Visibility.Collapsed;
        status.VerticalAlignment = VerticalAlignment.Center;
        status.Margin = new Thickness(6, 0, 0, 0);
        var uri = attachment is null && kind is not ("群文件" or "图片") &&
            AnswerLinkPolicy.TryGetWebUri(resource.Url, out var parsedUri) && !AnswerLinkPolicy.IsQqAttachmentHost(parsedUri!) ? parsedUri : null;
        if (attachment is not null || uri is not null)
        {
            var label = uri is null ? resource.Title : resource.Title + "  ↗";
            open = MakeQuietButton(label);
            open.HorizontalContentAlignment = HorizontalAlignment.Left;
            open.Padding = new Thickness(0, 0, 8, 0);
            open.MinHeight = 22;
            open.FontSize = 13;
            open.Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap };
            open.ToolTip = uri is not null ? $"在浏览器打开 · {uri.Host}" :
                attachment?.IsImage == true ? "在 Arior 预览图片" : "打开本地文件";
            AutomationProperties.SetName(open, $"打开相关资料：{resource.Title}");
            open.Click += async (_, _) =>
            {
                if (attachment is not null && _openAttachment is not null)
                    await RunAttachmentActionAsync(attachment, _openAttachment);
                else if (uri is not null) OpenWebLink(uri);
                else toggleSource(resource.CitationNumber);
            };
            row.Children.Add(open);
            if (attachment is not null && _openAttachmentFolder is not null)
            {
                folder = MakeChip("打开所在文件夹");
                folder.Background = Brushes.Transparent;
                folder.Margin = new Thickness(0, 0, 6, 0);
                AutomationProperties.SetName(folder, $"打开所在文件夹：{resource.Title}");
                folder.Click += async (_, _) => await RunAttachmentActionAsync(attachment, _openAttachmentFolder);
                row.Children.Add(folder);
            }
        }
        else
            row.Children.Add(new TextBlock
            {
                Text = resource.Title,
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                Foreground = Ink,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            });
        var detail = Caption(attachment is { DocumentId: not null, IsImage: false } ? "本地文件" :
            attachment is not null ? kind : uri is not null ? $"{kind} · {uri.Host}" :
            $"{kind} · 查看原消息");
        detail.VerticalAlignment = VerticalAlignment.Center;
        detail.Margin = new Thickness(0, 0, 6, 0);
        row.Children.Add(detail);
        if (resource.CitationNumber > 0)
        {
            var reference = MakeChip($"原文 [{resource.CitationNumber}]");
            reference.Background = Brushes.Transparent;
            reference.Margin = new Thickness(0);
            reference.Click += (_, _) => toggleSource(resource.CitationNumber);
            row.Children.Add(reference);
        }
        if (attachment is not null) row.Children.Add(status);
        return row;

        async Task RunAttachmentActionAsync(PresentationAttachment item, Func<PresentationAttachment, Task<string?>> action)
        {
            if (open is null || !open.IsEnabled) return;
            open.IsEnabled = false;
            if (folder is not null) folder.IsEnabled = false;
            status.Text = "正在准备本地附件…";
            status.Visibility = Visibility.Visible;
            try { status.Text = await action(item) ?? string.Empty; }
            catch (OperationCanceledException) { status.Text = string.Empty; }
            catch { status.Text = "暂时无法打开附件，请重试。"; }
            finally
            {
                status.Visibility = status.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                open.IsEnabled = true;
                if (folder is not null) folder.IsEnabled = true;
            }
        }
    }

    private const int FoldedCitationThreshold = 8;
    private const int FoldedResourceThreshold = 4;

    private static Button MakeChip(string text) => new()
    {
        Content = text,
        Background = Soft,
        BorderBrush = Brushes.Transparent,
        Foreground = Accent,
        FontSize = 11.5,
        MinHeight = 22,
        Padding = new Thickness(6, 1, 6, 1),
        Margin = new Thickness(0, 0, 4, 4)
    };

    private void OpenWebLink(Uri uri)
    {
        // Validate again at the only navigation boundary. This path is reached by an explicit click only.
        if (!AnswerLinkPolicy.TryGetWebUri(uri.AbsoluteUri, out var safeUri) || safeUri is null ||
            AnswerLinkPolicy.IsQqAttachmentHost(safeUri)) return;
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
