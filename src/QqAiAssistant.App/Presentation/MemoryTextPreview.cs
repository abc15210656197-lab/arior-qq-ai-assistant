using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.Presentation;

/// <summary>Typesets memory prose for reading without changing the editable file.</summary>
public sealed class MemoryTextPreview : ContentControl
{
    public static readonly DependencyProperty MarkdownProperty = DependencyProperty.Register(nameof(Markdown),
        typeof(string), typeof(MemoryTextPreview), new PropertyMetadata(string.Empty, OnMarkdownChanged));

    public MemoryTextPreview()
    {
        Focusable = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
    }

    public string Markdown
    {
        get => (string)GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    private static void OnMarkdownChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args) =>
        ((MemoryTextPreview)sender).Render(args.NewValue as string ?? string.Empty);

    private void Render(string markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) { Content = null; return; }
        var document = new FlowDocument { FontSize = 14, LineHeight = 25, PagePadding = new Thickness(0) };
        document.SetBinding(FlowDocument.FontFamilyProperty, new Binding(nameof(FontFamily)) { Source = this });
        document.SetBinding(FlowDocument.ForegroundProperty, new Binding(nameof(Foreground)) { Source = this });
        foreach (var section in AnswerPresentationBuilder.Build(MemoryDisplayText.Clean(markdown)).Sections)
        {
            if (section.Heading is { Length: > 0 } title)
            {
                var heading = new Paragraph(new Run(title))
                {
                    Margin = new Thickness(0, document.Blocks.Count == 0 ? 0 : 15, 0, 7),
                    FontSize = 16, FontWeight = FontWeights.SemiBold
                };
                heading.SetResourceReference(TextElement.ForegroundProperty, "AccentBrush");
                document.Blocks.Add(heading);
            }
            foreach (var block in section.Blocks)
            {
                if (block.TableRows is { Count: > 0 } rows)
                {
                    var table = new Table { CellSpacing = 6, Margin = new Thickness(0, 0, 0, 6) };
                    var group = new TableRowGroup();
                    table.RowGroups.Add(group);
                    foreach (var row in rows)
                    {
                        var cells = new TableRow();
                        group.Rows.Add(cells);
                        foreach (var cell in row) cells.Cells.Add(new TableCell(CreateParagraph(cell)));
                    }
                    document.Blocks.Add(table);
                    continue;
                }
                var paragraph = CreateParagraph(block.Inlines);
                if (block.IsBullet)
                {
                    if (document.Blocks.LastBlock is not List list)
                    {
                        list = new List { MarkerStyle = TextMarkerStyle.Disc, MarkerOffset = 4, Padding = new Thickness(19, 0, 0, 0), Margin = new Thickness(0, 0, 0, 8) };
                        document.Blocks.Add(list);
                    }
                    list.ListItems.Add(new ListItem(paragraph));
                }
                else document.Blocks.Add(paragraph);
            }
        }
        Content = new RichTextBox(document)
        {
            IsReadOnly = true, IsReadOnlyCaretVisible = false, Background = Brushes.Transparent,
            BorderThickness = new Thickness(0), Padding = new Thickness(0),
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
    }

    private static Paragraph CreateParagraph(IReadOnlyList<PresentationInline> items)
    {
        var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 7) };
        foreach (var item in items)
            paragraph.Inlines.Add(new Run(item.Text) { FontWeight = item.Bold ? FontWeights.SemiBold : FontWeights.Normal });
        return paragraph;
    }
}
