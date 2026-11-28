using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace QqAiAssistant.App.Presentation;

/// <summary>
/// Attached helpers for rendering concise, named, one-click web hyperlinks inside any TextBlock
/// and rendering compact icon cards for extracted web links or attached resources.
/// </summary>
public static class LinkText
{
    private static readonly Brush DefaultLinkBrush = FrozenBrush("#6A005E");
    private static readonly Brush CardSurface = FrozenBrush("#FBF8FB");
    private static readonly Brush CardHoverSurface = FrozenBrush("#F5ECF4");
    private static readonly Brush CardBorder = FrozenBrush("#E6DBE5");
    private static readonly Brush CardHoverBorder = FrozenBrush("#CBB2C8");
    private static readonly Brush CardInk = FrozenBrush("#201A20");
    private static readonly Brush CardMuted = FrozenBrush("#776D78");
    private static readonly Brush CardAccent = FrozenBrush("#6A005E");
    private static readonly Brush ChatBadgeBg = FrozenBrush("#F3EBF6");

    // Warm academic card palette (used inside AcademicDrawer).
    private static readonly Brush AcademicCardSurface = FrozenBrush("#FFFCF6");
    private static readonly Brush AcademicCardHover = FrozenBrush("#F8EFE0");
    private static readonly Brush AcademicCardBorder = FrozenBrush("#DFCBA8");
    private static readonly Brush AcademicCardHoverBorder = FrozenBrush("#B9914D");
    private static readonly Brush AcademicBadgeBg = FrozenBrush("#F5EBD8");
    private static readonly Brush AcademicAccent = FrozenBrush("#805B24");

    // Crisp 16x16 vector icon paths.
    internal const string GlobeIconData = "M8,1.5 A6.5,6.5 0 1,0 8,14.5 A6.5,6.5 0 1,0 8,1.5 M1.8,8 L14.2,8 M8,1.5 C10,3.3 10.7,5.6 10.7,8 C10.7,10.4 10,12.7 8,14.5 C6,12.7 5.3,10.4 5.3,8 C5.3,5.6 6,3.3 8,1.5";
    internal const string FileIconData = "M4,1.5 L9.5,1.5 L12.5,4.5 L12.5,14.5 L4,14.5 Z M9.2,1.5 L9.2,4.8 L12.5,4.8 M5.8,8.2 L10.6,8.2 M5.8,10.8 L9.4,10.8";
    internal const string ImageIconData = "M2.5,3 L13.5,3 L13.5,13 L2.5,13 Z M5.5,6 A1,1 0 1,0 5.5,8 A1,1 0 1,0 5.5,6 M3,12 L6.5,8.6 L9,11 L10.8,9.3 L13,11.6";
    internal const string MediaIconData = "M3,2.5 L13,2.5 L13,13.5 L3,13.5 Z M6.6,5.5 L10.8,8 L6.6,10.5 Z";
    internal const string FolderIconData = "M2,4 L6.2,4 L7.6,5.6 L14,5.6 L14,12.8 L2,12.8 Z";

    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
        "Text", typeof(string), typeof(LinkText),
        new PropertyMetadata(null, OnTextChanged));

    public static readonly DependencyProperty LinkForegroundProperty = DependencyProperty.RegisterAttached(
        "LinkForeground", typeof(Brush), typeof(LinkText),
        new PropertyMetadata(DefaultLinkBrush, OnTextChanged));

    public static readonly DependencyProperty CompactProseLinksProperty = DependencyProperty.RegisterAttached(
        "CompactProseLinks", typeof(bool), typeof(LinkText), new PropertyMetadata(false, OnTextChanged));

    public static readonly DependencyProperty ExtractedLinksFromProperty = DependencyProperty.RegisterAttached(
        "ExtractedLinksFrom", typeof(string), typeof(LinkText),
        new PropertyMetadata(null, OnExtractedLinksChanged));

    public static readonly DependencyProperty UseAcademicPaletteProperty = DependencyProperty.RegisterAttached(
        "UseAcademicPalette", typeof(bool), typeof(LinkText),
        new PropertyMetadata(false, OnExtractedLinksChanged));

    public static string? GetText(DependencyObject element) => (string?)element.GetValue(TextProperty);
    public static void SetText(DependencyObject element, string? value) => element.SetValue(TextProperty, value);

    public static Brush GetLinkForeground(DependencyObject element) => (Brush)element.GetValue(LinkForegroundProperty);
    public static void SetLinkForeground(DependencyObject element, Brush value) => element.SetValue(LinkForegroundProperty, value);

    public static bool GetCompactProseLinks(DependencyObject element) => (bool)element.GetValue(CompactProseLinksProperty);
    public static void SetCompactProseLinks(DependencyObject element, bool value) => element.SetValue(CompactProseLinksProperty, value);

    public static string? GetExtractedLinksFrom(DependencyObject element) => (string?)element.GetValue(ExtractedLinksFromProperty);
    public static void SetExtractedLinksFrom(DependencyObject element, string? value) => element.SetValue(ExtractedLinksFromProperty, value);

    public static bool GetUseAcademicPalette(DependencyObject element) => (bool)element.GetValue(UseAcademicPaletteProperty);
    public static void SetUseAcademicPalette(DependencyObject element, bool value) => element.SetValue(UseAcademicPaletteProperty, value);

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock block) return;
        PopulateInlines(block, GetText(block), GetLinkForeground(block) ?? DefaultLinkBrush, GetCompactProseLinks(block));
    }

    private static void OnExtractedLinksChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Panel panel) return;
        var source = GetExtractedLinksFrom(panel);
        var links = LinkDisplayFormatter.ExtractCompactLinks(source);
        panel.Children.Clear();
        if (links.Count == 0)
        {
            panel.Visibility = Visibility.Collapsed;
            return;
        }
        var academic = GetUseAcademicPalette(panel);
        foreach (var link in links)
            panel.Children.Add(CreateCompactWebCard(link, academic));
        panel.Visibility = Visibility.Visible;
    }

    internal static void PopulateInlines(TextBlock block, string? text, Brush linkBrush, bool compactProseLinks = false)
    {
        if (string.IsNullOrEmpty(text))
        {
            block.Text = string.Empty;
            return;
        }
        if (text.IndexOf("http://", StringComparison.OrdinalIgnoreCase) < 0 &&
            text.IndexOf("https://", StringComparison.OrdinalIgnoreCase) < 0)
        {
            block.Text = text;
            return;
        }

        var items = new List<Inline>();
        var formatted = false;
        var plain = new StringBuilder();
        void Flush()
        {
            if (plain.Length == 0) return;
            items.Add(new Run(plain.ToString()));
            plain.Clear();
        }

        for (var index = 0; index < text.Length;)
        {
            if (text[index] == '[' && TryReadMarkdownLink(text, index, out var end, out var label, out var url))
            {
                var trimmedUrl = LinkDisplayFormatter.TrimUrlPunctuation(url);
                if (AnswerLinkPolicy.TryGetWebUri(trimmedUrl, out var uri, out var malformed) && uri is not null &&
                    !AnswerLinkPolicy.IsQqAttachmentHost(uri))
                {
                    Flush();
                    var shortLabel = LinkDisplayFormatter.FormatInlineLinkLabel(label, uri);
                    items.Add(CreateInlineHyperlink(shortLabel, uri, linkBrush));
                    formatted = true;
                    index = end;
                    continue;
                }
                if (StartsWithWebUrl(trimmedUrl.AsSpan()) && (malformed || compactProseLinks))
                {
                    if (malformed)
                        plain.Append(text, index, end - index);
                    else
                    {
                        plain.Append(uri is null ? "链接" : "QQ 附件");
                        formatted = true;
                    }
                    index = end;
                    continue;
                }
            }
            if (StartsWithWebUrl(text.AsSpan(index)))
            {
                var urlEnd = index;
                while (urlEnd < text.Length && !char.IsWhiteSpace(text[urlEnd]) &&
                       text[urlEnd] is not ('<' or '>' or '"' or '\'' or '[' or ']' or '{' or '}'))
                    urlEnd++;
                if (LinkDisplayFormatter.TryGetBareWebUri(text[index..urlEnd], out var uri, out var length,
                    out var malformed, compactProseLinks) && uri is not null &&
                    !AnswerLinkPolicy.IsQqAttachmentHost(uri))
                {
                    Flush();
                    var shortLabel = LinkDisplayFormatter.FormatInlineLinkLabel(null, uri);
                    items.Add(CreateInlineHyperlink(shortLabel, uri, linkBrush));
                    formatted = true;
                    index += length;
                    continue;
                }
                if (compactProseLinks && !malformed)
                {
                    plain.Append(uri is null ? "链接" : "QQ 附件");
                    formatted = true;
                    index += length;
                    continue;
                }
            }
            plain.Append(text[index++]);
        }
        Flush();
        if (!formatted)
        {
            block.Text = text;
            return;
        }
        block.Inlines.Clear();
        foreach (var item in items)
            block.Inlines.Add(item);
    }

    private static bool StartsWithWebUrl(ReadOnlySpan<char> value) =>
        value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || value.StartsWith("http://", StringComparison.OrdinalIgnoreCase);

    private static Hyperlink CreateInlineHyperlink(string shortLabel, Uri uri, Brush foreground)
    {
        var link = new Hyperlink(new Run(shortLabel + " ↗"))
        {
            Foreground = foreground,
            NavigateUri = uri,
            Cursor = Cursors.Hand,
            TextDecorations = null,
            ToolTip = $"打开链接 · {shortLabel}\n{uri.AbsoluteUri}"
        };
        AutomationProperties.SetName(link, $"打开链接：{shortLabel}（{LinkDisplayFormatter.ShortHost(uri)}）");
        link.RequestNavigate += (_, args) =>
        {
            args.Handled = true;
            LinkDisplayFormatter.OpenSafeWebUri(uri);
        };
        return link;
    }

    internal static Button CreateCompactWebCard(CompactWebLink link, bool academicPalette) =>
        CreateCompactIconCard(
            title: link.Title,
            subtitle: link.Host,
            iconKind: CompactCardIconKind.Web,
            showExternalArrow: true,
            toolTip: $"{link.Title}\n{link.Uri.AbsoluteUri}",
            automationName: $"打开网页：{link.Title}（{link.Host}）",
            academicPalette: academicPalette,
            onClick: () => LinkDisplayFormatter.OpenSafeWebUri(link.Uri));

    internal enum CompactCardIconKind { Web, File, Pdf, Image, Media }

    internal static Button CreateCompactIconCard(
        string title,
        string subtitle,
        CompactCardIconKind iconKind,
        bool showExternalArrow,
        string toolTip,
        string automationName,
        bool academicPalette = false,
        Action? onClick = null)
    {
        var iconData = iconKind switch
        {
            CompactCardIconKind.Pdf => FileIconData,
            CompactCardIconKind.File => FileIconData,
            CompactCardIconKind.Image => ImageIconData,
            CompactCardIconKind.Media => MediaIconData,
            _ => GlobeIconData
        };
        var badgeBg = academicPalette ? AcademicBadgeBg : ChatBadgeBg;
        var badgeInk = academicPalette ? AcademicAccent : CardAccent;
        var accent = academicPalette ? AcademicAccent : CardAccent;
        var surface = academicPalette ? AcademicCardSurface : CardSurface;
        var hoverSurface = academicPalette ? AcademicCardHover : CardHoverSurface;
        var borderBrush = academicPalette ? AcademicCardBorder : CardBorder;
        var hoverBorder = academicPalette ? AcademicCardHoverBorder : CardHoverBorder;

        var iconPath = new Path
        {
            Width = 13,
            Height = 13,
            Stretch = Stretch.Uniform,
            Stroke = badgeInk,
            StrokeThickness = 1.25,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Data = Geometry.Parse(iconData),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var iconBadge = new Border
        {
            Width = 24,
            Height = 24,
            CornerRadius = new CornerRadius(6),
            Background = badgeBg,
            Child = iconPath,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0)
        };

        var titleText = new TextBlock
        {
            Text = title,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = CardInk,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 178
        };
        var subtitleText = new TextBlock
        {
            Text = subtitle,
            FontSize = 10.5,
            Foreground = CardMuted,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 178,
            Margin = new Thickness(0, 1, 0, 0)
        };
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(titleText);
        if (!string.IsNullOrWhiteSpace(subtitle)) labels.Children.Add(subtitleText);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(iconBadge, 0);
        Grid.SetColumn(labels, 1);
        grid.Children.Add(iconBadge);
        grid.Children.Add(labels);
        if (showExternalArrow)
        {
            var arrow = new TextBlock
            {
                Text = "↗",
                FontSize = 11,
                Foreground = accent,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(6, 1, 0, 0),
                Opacity = 0.85
            };
            Grid.SetColumn(arrow, 2);
            grid.Children.Add(arrow);
        }

        var button = new Button
        {
            Content = grid,
            ToolTip = toolTip,
            Cursor = Cursors.Hand,
            Padding = new Thickness(8, 5, 8, 5),
            Margin = new Thickness(0, 0, 7, 6),
            MinHeight = 36,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Background = surface,
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1),
            Style = CreateCardButtonStyle(surface, hoverSurface, borderBrush, hoverBorder)
        };
        AutomationProperties.SetName(button, automationName);
        if (onClick is not null)
            button.Click += (_, _) => onClick();
        return button;
    }

    internal static Style CreateCardButtonStyle(Brush normalBg, Brush hoverBg, Brush normalBorder, Brush hoverBorder)
    {
        var style = new Style(typeof(Button));
        style.Setters.Add(new Setter(Control.BackgroundProperty, normalBg));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, normalBorder));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(8, 5, 8, 5)));
        style.Setters.Add(new Setter(FrameworkElement.CursorProperty, Cursors.Hand));

        var borderFactory = new FrameworkElementFactory(typeof(Border));
        borderFactory.Name = "CardChrome";
        borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        borderFactory.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding(nameof(Control.Background))
        {
            RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent)
        });
        borderFactory.SetBinding(Border.BorderBrushProperty, new System.Windows.Data.Binding(nameof(Control.BorderBrush))
        {
            RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent)
        });
        borderFactory.SetBinding(Border.BorderThicknessProperty, new System.Windows.Data.Binding(nameof(Control.BorderThickness))
        {
            RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent)
        });
        borderFactory.SetBinding(Border.PaddingProperty, new System.Windows.Data.Binding(nameof(Control.Padding))
        {
            RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent)
        });
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
        borderFactory.AppendChild(presenter);
        var template = new ControlTemplate(typeof(Button)) { VisualTree = borderFactory };
        style.Setters.Add(new Setter(Control.TemplateProperty, template));

        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Control.BackgroundProperty, hoverBg));
        hover.Setters.Add(new Setter(Control.BorderBrushProperty, hoverBorder));
        style.Triggers.Add(hover);

        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.55));
        style.Triggers.Add(disabled);
        return style;
    }

    private static bool TryReadMarkdownLink(string text, int index, out int end, out string label, out string url)
    {
        end = index;
        label = url = string.Empty;
        var searchLength = Math.Min(256, text.Length - index - 1);
        var closeOffset = text.AsSpan(index + 1, searchLength).IndexOf("](", StringComparison.Ordinal);
        if (closeOffset < 0) return false;
        var close = index + 1 + closeOffset;
        var finalOffset = text.AsSpan(close + 2, Math.Min(4096, text.Length - close - 2)).IndexOf(')');
        if (finalOffset < 0) return false;
        var final = close + 2 + finalOffset;
        label = text[(index + 1)..close];
        url = text[(close + 2)..final];
        end = final + 1;
        return !label.Contains('[') && !label.Contains('\r') && !label.Contains('\n');
    }

    private static Brush FrozenBrush(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromInvariantString(hex)!;
        brush.Freeze();
        return brush;
    }
}
