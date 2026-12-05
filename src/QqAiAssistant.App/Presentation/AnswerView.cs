using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace QqAiAssistant.App.Presentation;

/// <summary>
/// Renders a deliberately small, non-executable answer format. Navigation and attachment previews
/// are only initiated by an explicit click on a verified resource.
/// </summary>
public sealed class AnswerView : ContentControl
{
    private static readonly Regex BulletTopic = new(
        """^[\p{L}\p{N}][\p{L}\p{N}（）() /·-]{1,15}?(?=[：:]|(?:主要)?包括|不少[：:]|里[，,]|有\s*[“「])""",
        RegexOptions.CultureInvariant);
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
        bool animateEntrance = false,
        Func<Task>? reviewAnswer = null,
        string? reviewFeedback = null,
        bool isReviewing = false,
        bool isReviewed = false)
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
        if (document.FullReadDraft is { } draft)
        {
            var disclosure = CreateCollapsedDisclosure($"完整原始发现底稿 · 共 {draft.Count} 条（点击展开核对）",
                () => CreateFullReadDraft(draft));
            disclosure.BorderBrush = Line;
            disclosure.BorderThickness = new Thickness(0, 1, 0, 0);
            disclosure.Padding = new Thickness(0, 6, 0, 0);
            _sections.Children.Add(disclosure);
        }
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
        var messages = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        if (reviewAnswer is not null || isReviewing || isReviewed)
        {
            var status = Caption(reviewFeedback ?? string.Empty);
            status.Visibility = string.IsNullOrWhiteSpace(reviewFeedback) ? Visibility.Collapsed : Visibility.Visible;
            AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
            var review = MakeQuietButton(isReviewed ? "已复核" : isReviewing ? "正在复核…" : "复核回答");
            review.FontSize = 12;
            review.IsEnabled = reviewAnswer is not null && !isReviewing && !isReviewed;
            DockPanel.SetDock(review, Dock.Right);
            if (reviewAnswer is not null)
            {
                review.Click += async (_, _) =>
                {
                    if (!review.IsEnabled) return;
                    review.IsEnabled = false;
                    review.Content = "正在复核…";
                    status.Visibility = Visibility.Collapsed;
                    try { await reviewAnswer(); }
                    catch (Exception)
                    {
                        status.Text = "暂时无法复核回答，请再试一次。";
                        status.Visibility = Visibility.Visible;
                    }
                    finally
                    {
                        review.Content = "复核回答";
                        review.IsEnabled = true;
                    }
                };
            }
            footer.Children.Add(review);
            messages.Children.Add(status);
        }
        else if (!string.IsNullOrWhiteSpace(reviewFeedback))
            messages.Children.Add(Caption(reviewFeedback));
        messages.Children.Add(_feedback);
        footer.Children.Add(messages);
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

    private StackPanel CreateFullReadDraft(PresentationFullReadDraft draft)
    {
        var body = new StackPanel { Margin = new Thickness(14, 6, 0, 0) };
        foreach (var section in draft.Sections)
        {
            if (!string.IsNullOrWhiteSpace(section.Heading))
            {
                var heading = Caption(section.Heading);
                heading.FontSize = 14;
                heading.FontWeight = FontWeights.SemiBold;
                heading.Foreground = Ink;
                heading.Margin = new Thickness(0, 2, 0, 6);
                body.Children.Add(heading);
            }
            foreach (var finding in section.Findings)
                body.Children.Add(CreateFullReadFinding(finding));
        }
        return body;
    }

    private StackPanel CreateFullReadFinding(PresentationFullReadFinding finding)
    {
        var body = new StackPanel();
        foreach (var section in finding.Sections)
            body.Children.Add(CreateSection(section));
        if (finding.Duplicates.Count > 0)
        {
            var disclosure = CreateCollapsedDisclosure($"另有 {finding.Duplicates.Count} 处同内容转发", () =>
            {
                var duplicates = new StackPanel { Margin = new Thickness(14, 4, 0, 0) };
                foreach (var duplicate in finding.Duplicates)
                    duplicates.Children.Add(CreateFullReadFinding(duplicate));
                return duplicates;
            });
            disclosure.Margin = new Thickness(0, 0, 0, 12);
            body.Children.Add(disclosure);
        }
        return body;
    }

    private static Expander CreateCollapsedDisclosure(string title, Func<FrameworkElement> content)
    {
        var header = Caption(title);
        header.FontSize = 12;
        header.Foreground = Accent;
        var disclosure = new Expander
        {
            Header = header,
            IsExpanded = false,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(disclosure, title);

        // A long draft can contain hundreds of selectable documents. Create controls on first expansion.
        disclosure.Expanded += ShowContent;
        return disclosure;

        void ShowContent(object sender, RoutedEventArgs args)
        {
            disclosure.Expanded -= ShowContent;
            disclosure.Content = content();
        }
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
        var sources = section.Citations.DistinctBy(citation => citation.Number).ToDictionary(citation => citation.Number);
        var headingSources = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        body.Children.Add(headingSources);

        if (section.Blocks.Count > 0)
            body.Children.Add(CreateBody(section.Blocks, sources));

        if (!_streaming && sources.Count > 0)
        {
            var inlineCited = CollectInlineCitationNumbers(section);
            var unlinked = sources.Values.Where(citation => !inlineCited.Contains(citation.Number)).ToArray();
            if (unlinked.Length > 0)
            {
                var entry = Caption(string.Empty);
                entry.Margin = new Thickness(0, 0, 0, 4);
                var details = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
                entry.Inlines.Add(CreateSourceLink(unlinked, panel => details.Content = panel));
                body.Children.Add(entry);
                body.Children.Add(details);
            }
        }

        if (section.Resources.Count > 0)
        {
            var details = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
            body.Children.Add(CreateResources(section.Resources, OpenResourceSource));
            body.Children.Add(details);

            async void OpenResourceSource(int number)
            {
                if (!sources.TryGetValue(number, out var citation)) return;
                if (CanNavigateSource(citation))
                {
                    await NavigateSourceAsync(citation);
                    return;
                }

                details.Content = details.Tag is int shown && shown == number ? null : CreateSourceList([citation]);
                details.Tag = details.Content is null ? null : number;
                if (details.Content is FrameworkElement content) content.BringIntoView();
            }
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
        if (section.HeadingInlines is { } title)
        {
            AddInlines(heading.Inlines, title, bold: true);
            AddSourceLink(heading.Inlines, InlineSources(title, sources), panel =>
            {
                headingSources.Content = panel;
                if (panel is not null) expander.IsExpanded = true;
            });
        }
        else heading.Text = section.Heading;
        AutomationProperties.SetName(expander, $"主题：{section.Heading}");
        return expander;
    }

    private RichTextBox CreateBody(IReadOnlyList<PresentationBlock> blocks,
        IReadOnlyDictionary<int, PresentationCitation> sources)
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
                document.Blocks.Add(CreateTable(rows, block.TableHasHeader, sources));
                continue;
            }
            var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 8) };
            if (block.IsBullet)
            {
                paragraph.Margin = new Thickness(13, 0, 0, 8);
                paragraph.TextIndent = -13;
                paragraph.Inlines.Add(new Run("• ") { Foreground = Muted });
            }
            AddInlines(paragraph.Inlines, block.Inlines, emphasizeTopic: block.IsBullet);
            BlockUIContainer? details = null;
            AddSourceLink(paragraph.Inlines, InlineSources(block.Inlines, sources), panel =>
            {
                if (panel is null)
                {
                    if (details is not null) document.Blocks.Remove(details);
                    return;
                }

                details ??= new BlockUIContainer(panel)
                {
                    Margin = new Thickness(block.IsBullet ? 13 : 0, 0, 0, 2)
                };
                document.Blocks.InsertAfter(paragraph, details);
            });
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

    private void AddInlines(InlineCollection target, IReadOnlyList<PresentationInline> inlines,
        bool bold = false, bool emphasizeTopic = false)
    {
        var lastReadingInline = inlines.Count - 1;
        while (lastReadingInline >= 0 && (inlines[lastReadingInline].CitationNumber.HasValue ||
               string.IsNullOrWhiteSpace(inlines[lastReadingInline].Text)))
            lastReadingInline--;

        for (var index = 0; index <= lastReadingInline; index++)
        {
            var inline = inlines[index];
            if (inline.CitationNumber.HasValue) continue;
            if (index > 0 && index < lastReadingInline && string.IsNullOrWhiteSpace(inline.Text) &&
                inlines[index - 1].CitationNumber.HasValue && inlines[index + 1].CitationNumber.HasValue) continue;
            var content = index == lastReadingInline && lastReadingInline < inlines.Count - 1
                ? inline.Text.TrimEnd() : inline.Text;
            if (emphasizeTopic && content.Length > 0)
            {
                emphasizeTopic = false;
                if (!inline.Bold && !inline.Code && inline.Url is null)
                {
                    var topic = BulletTopic.Match(content);
                    if (topic.Success)
                    {
                        target.Add(new Run(topic.Value) { FontWeight = FontWeights.SemiBold });
                        content = content[topic.Length..];
                    }
                }
            }

            var run = new Run(content)
            {
                FontWeight = inline.Bold || bold ? FontWeights.SemiBold : FontWeights.Normal
            };
            if (inline.Code)
            {
                run.FontFamily = new FontFamily("Cascadia Mono, Consolas");
                run.FontSize = 13;
                run.Background = Soft;
            }

            if (AnswerLinkPolicy.TryGetWebUri(inline.Url, out var uri) && uri is not null)
            {
                var shortText = LinkDisplayFormatter.FormatInlineLinkLabel(inline.Text, uri);
                var linkRun = new Run(shortText + " ↗")
                {
                    FontWeight = inline.Bold || bold ? FontWeights.SemiBold : FontWeights.Normal
                };
                var link = new Hyperlink(linkRun)
                {
                    Foreground = Accent,
                    NavigateUri = uri,
                    TextDecorations = null,
                    Cursor = Cursors.Hand,
                    ToolTip = $"打开链接 · {LinkDisplayFormatter.ShortHost(uri)}\n{uri.AbsoluteUri}"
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
        IReadOnlyDictionary<int, PresentationCitation> sources)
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
            var cells = rows[rowIndex];
            var rowSources = InlineSources(cells.SelectMany(cell => cell), sources);
            TableRow? details = null;
            for (var column = 0; column < columns; column++)
            {
                var paragraph = new Paragraph { Margin = new Thickness(0) };
                if (column < cells.Count) AddInlines(paragraph.Inlines, cells[column], bold: header);
                if (column == cells.Count - 1)
                    AddSourceLink(paragraph.Inlines, rowSources, panel =>
                    {
                        if (panel is null)
                        {
                            if (details is not null) group.Rows.Remove(details);
                            return;
                        }

                        details ??= new TableRow
                        {
                            Cells =
                            {
                                new TableCell(new BlockUIContainer(panel))
                                {
                                    ColumnSpan = columns,
                                    Padding = new Thickness(8, 3, 8, 2),
                                    BorderBrush = Line,
                                    BorderThickness = new Thickness(0, 0, 1, 1)
                                }
                            }
                        };
                        group.Rows.Insert(group.Rows.IndexOf(row) + 1, details);
                    });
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

    private PresentationCitation[] InlineSources(IEnumerable<PresentationInline> inlines,
        IReadOnlyDictionary<int, PresentationCitation> sources) =>
        _streaming ? [] : inlines.Where(inline => inline.CitationNumber.HasValue)
            .Select(inline => inline.CitationNumber.GetValueOrDefault()).Distinct()
            .Select(number => sources.GetValueOrDefault(number)).OfType<PresentationCitation>().ToArray();

    private void AddSourceLink(InlineCollection inlines, IReadOnlyList<PresentationCitation> sources,
        Action<Border?> displaySources)
    {
        if (sources.Count == 0) return;
        inlines.Add(new Run("\u00a0\u00a0"));
        inlines.Add(CreateSourceLink(sources, displaySources));
    }

    private Hyperlink CreateSourceLink(IReadOnlyList<PresentationCitation> sources, Action<Border?> displaySources)
    {
        var label = new Run("来源");
        var link = new Hyperlink(label)
        {
            Foreground = Accent,
            TextDecorations = null,
            FontSize = 11,
            FontWeight = FontWeights.Normal,
            Cursor = Cursors.Hand
        };
        AutomationProperties.SetName(link, label.Text);
        Border? sourceList = null;
        var open = false;
        link.Click += (_, args) =>
        {
            args.Handled = true;
            open = !open;
            displaySources(open ? sourceList ??= CreateSourceList(sources) : null);
            label.Text = open ? "收起来源" : "来源";
            AutomationProperties.SetName(link, label.Text);
        };
        return link;
    }

    private Border CreateSourceList(IReadOnlyList<PresentationCitation> sources)
    {
        var rows = new StackPanel();
        foreach (var citation in sources)
        {
            var metadata = citation.ConversationName is null ? citation.Label
                : $"{citation.ConversationName} · {citation.SenderName} · " +
                  (citation.SentAt?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "时间未提供");
            var row = new Grid { Margin = new Thickness(0, 2, 0, 2), MinHeight = 19 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var label = Caption(metadata);
            label.Margin = new Thickness(0, 0, 7, 0);
            row.Children.Add(label);

            var original = new TextBox
            {
                Text = citation.OriginalText,
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Foreground = Ink,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                MinHeight = 0,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            AutomationProperties.SetName(original, "原文，可选择并复制");
            Grid.SetColumn(original, 1);
            row.Children.Add(original);

            if (CanNavigateSource(citation))
            {
                var open = MakeQuietButton("在收件查看 ↗");
                open.FontSize = 11;
                open.MinHeight = 19;
                open.Padding = new Thickness(6, 0, 0, 0);
                open.VerticalAlignment = VerticalAlignment.Top;
                open.Cursor = Cursors.Hand;
                AutomationProperties.SetName(open, "在收件查看");
                open.RequestBringIntoView += KeepVisibleSourceActionInPlace;
                open.Click += async (_, _) => await NavigateSourceAsync(citation);
                Grid.SetColumn(open, 2);
                row.Children.Add(open);
            }
            rows.Children.Add(new Border
            {
                Child = row,
                BorderBrush = Line,
                BorderThickness = new Thickness(0, 0, 0, 1)
            });
        }

        return new Border
        {
            Child = rows,
            BorderBrush = Line,
            BorderThickness = new Thickness(1, 0, 0, 0),
            Padding = new Thickness(9, 0, 0, 0),
            Margin = new Thickness(0, 0, 0, 7),
            MaxWidth = 685,
            HorizontalAlignment = HorizontalAlignment.Left
        };
    }

    private static void KeepVisibleSourceActionInPlace(object sender, RequestBringIntoViewEventArgs args)
    {
        if (sender is not Button action || !ReferenceEquals(args.TargetObject, action) || !args.TargetRect.IsEmpty)
            return;

        for (var parent = VisualTreeHelper.GetParent(action); parent is not null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is not ScrollContentPresenter viewport ||
                viewport.TemplatedParent is not ScrollViewer scroll || scroll.CanContentScroll || scroll.ScrollableHeight <= 0)
                continue;

            // The document can report the position of the whole embedded source list instead of this row.
            // Keep a visible action under the pointer and reveal the actual button when tabbing offscreen.
            var bounds = action.TransformToAncestor(viewport).TransformBounds(new Rect(action.RenderSize));
            if (bounds.Top >= viewport.ActualHeight)
                scroll.ScrollToVerticalOffset(scroll.VerticalOffset + bounds.Bottom - viewport.ActualHeight);
            else if (bounds.Bottom <= 0)
                scroll.ScrollToVerticalOffset(scroll.VerticalOffset + bounds.Top);
            args.Handled = true;
            return;
        }
    }


    private bool CanNavigateSource(PresentationCitation citation) => _navigateSource is not null && !citation.IsLocalAttachment;

    private async Task NavigateSourceAsync(PresentationCitation citation)
    {
        if (_navigateSource is null) return;
        try { await _navigateSource(citation); }
        catch (Exception) { _feedback.Text = "暂时无法打开收件会话，请重试。"; }
    }

    // Referenced websites, files and attachments render as compact icon cards directly beneath the
    // section text, without repeating inline [n] original links. Long lists fold cleanly after the first few.
    private FrameworkElement CreateResources(IReadOnlyList<PresentationResource> resources, Action<int> toggleSource)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        var images = resources.Where(resource => ResourceKind(resource.Kind) == "图片").ToArray();
        var others = resources.Where(resource => ResourceKind(resource.Kind) != "图片").ToArray();
        if (others.Length > 0)
        {
            var visibleCards = new WrapPanel();
            var hiddenCards = new WrapPanel { Visibility = Visibility.Collapsed };
            for (var index = 0; index < others.Length; index++)
                (index < FoldedResourceThreshold ? visibleCards : hiddenCards).Children.Add(CreateResourceCard(others[index], toggleSource));
            panel.Children.Add(visibleCards);
            if (hiddenCards.Children.Count > 0)
            {
                var more = MakeChip($"+ 其余 {hiddenCards.Children.Count} 项");
                more.Background = Brushes.Transparent;
                more.HorizontalAlignment = HorizontalAlignment.Left;
                more.Click += (_, _) =>
                {
                    hiddenCards.Visibility = hiddenCards.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
                    more.Content = hiddenCards.Visibility == Visibility.Visible ? "收起" : $"+ 其余 {hiddenCards.Children.Count} 项";
                };
                panel.Children.Add(hiddenCards);
                panel.Children.Add(more);
            }
        }
        if (images.Length > 0)
        {
            var line = new WrapPanel { Margin = new Thickness(0, 2, 0, 0) };
            var label = Caption($"图片 {images.Length} 张（未在此加载）");
            label.VerticalAlignment = VerticalAlignment.Center;
            label.Margin = new Thickness(0, 0, 6, 4);
            line.Children.Add(label);
            var openable = images.Where(image => image.Attachment is not null).ToArray();
            var imageCards = new WrapPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 2, 0, 0) };
            for (var index = 0; index < openable.Length; index++)
                imageCards.Children.Add(CreateResourceCard(openable[index] with { Title = $"图片 {index + 1}" }, toggleSource));
            if (openable.Length > 0)
            {
                var show = MakeChip($"查看图片附件（{openable.Length}）");
                show.Background = Brushes.Transparent;
                show.Click += (_, _) =>
                {
                    imageCards.Visibility = imageCards.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
                    show.Content = imageCards.Visibility == Visibility.Visible ? "收起图片附件" : $"查看图片附件（{openable.Length}）";
                };
                line.Children.Add(show);
            }
            panel.Children.Add(line);
            if (openable.Length > 0) panel.Children.Add(imageCards);
        }
        return panel;
    }

    private FrameworkElement CreateResourceCard(PresentationResource resource, Action<int> toggleSource)
    {
        var attachment = resource.Attachment;
        var kind = ResourceKind(resource.Kind);
        var uri = attachment is null && kind is not ("群文件" or "图片") &&
            AnswerLinkPolicy.TryGetWebUri(resource.Url, out var parsedUri) && !AnswerLinkPolicy.IsQqAttachmentHost(parsedUri!) ? parsedUri : null;
        var cleanTitle = LinkDisplayFormatter.FormatCardTitle(resource.Title, uri, maxLength: 24);
        var subtitle = attachment is { DocumentId: not null, IsImage: false } ? "本地文件"
            : attachment is not null ? kind
            : uri is not null ? LinkDisplayFormatter.ShortHost(uri)
            : $"{kind} · 查看原消息";
        var iconKind = uri is not null ? LinkText.CompactCardIconKind.Web
            : kind == "图片" ? LinkText.CompactCardIconKind.Image
            : kind is "视频" or "音频" ? LinkText.CompactCardIconKind.Media
            : LinkDisplayFormatter.FileExtensionBadge(cleanTitle) == "PDF" ? LinkText.CompactCardIconKind.Pdf
            : LinkText.CompactCardIconKind.File;
        var toolTip = uri is not null
            ? $"{cleanTitle}\n{uri.AbsoluteUri}"
            : attachment?.IsImage == true ? $"预览图片：{cleanTitle}"
            : attachment is not null ? $"打开文件：{cleanTitle}"
            : $"{cleanTitle}（点击查看原消息）";

        var status = Caption(string.Empty);
        status.Visibility = Visibility.Collapsed;
        status.VerticalAlignment = VerticalAlignment.Center;
        status.Margin = new Thickness(0, 2, 0, 4);

        Button? open = null;
        Button? folder = null;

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

        open = LinkText.CreateCompactIconCard(
            title: cleanTitle,
            subtitle: subtitle,
            iconKind: iconKind,
            showExternalArrow: uri is not null,
            toolTip: toolTip,
            automationName: $"打开相关资料：{cleanTitle}",
            academicPalette: false,
            onClick: async () =>
            {
                if (attachment is not null && _openAttachment is not null)
                    await RunAttachmentActionAsync(attachment, _openAttachment);
                else if (uri is not null)
                    OpenWebLink(uri);
                else if (resource.CitationNumber > 0)
                    toggleSource(resource.CitationNumber);
            });

        if (attachment is null) return open;

        var container = new StackPanel { Margin = new Thickness(0, 0, 7, 6) };
        open.Margin = new Thickness(0);
        if (kind != "图片" && _openAttachmentFolder is not null)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(open);
            folder = new Button
            {
                Width = 28,
                Height = 36,
                Margin = new Thickness(3, 0, 0, 0),
                ToolTip = "打开所在文件夹",
                Cursor = Cursors.Hand,
                Style = LinkText.CreateCardButtonStyle(FrozenBrush("#FBF8FB"), Soft, Line, FrozenBrush("#CBB2C8")),
                Padding = new Thickness(0),
                Content = new Path
                {
                    Width = 13,
                    Height = 13,
                    Stretch = Stretch.Uniform,
                    Stroke = Muted,
                    StrokeThickness = 1.25,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round,
                    Data = Geometry.Parse(LinkText.FolderIconData),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            AutomationProperties.SetName(folder, $"打开所在文件夹：{cleanTitle}");
            folder.Click += async (_, _) => await RunAttachmentActionAsync(attachment, _openAttachmentFolder);
            row.Children.Add(folder);
            container.Children.Add(row);
        }
        else
        {
            container.Children.Add(open);
        }
        container.Children.Add(status);
        return container;
    }

    private static HashSet<int> CollectInlineCitationNumbers(PresentationSection section)
    {
        var numbers = new HashSet<int>();
        if (section.HeadingInlines is not null)
            foreach (var inline in section.HeadingInlines)
                if (inline.CitationNumber is int n) numbers.Add(n);
        foreach (var block in section.Blocks)
        {
            foreach (var inline in block.Inlines)
                if (inline.CitationNumber is int n) numbers.Add(n);
            if (block.TableRows is not null)
                foreach (var row in block.TableRows)
                    foreach (var cell in row)
                        foreach (var inline in cell)
                            if (inline.CitationNumber is int n) numbers.Add(n);
        }
        return numbers;
    }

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
