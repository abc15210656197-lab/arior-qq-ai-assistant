using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App.Presentation;

/// <summary>
/// Renders QQ-style inline message runs inside a shrink-wrapping TextBlock:
/// plain text, highlighted @mentions, safe clickable web links, and subtle inline segment badges,
/// adapting contrast cleanly between incoming white bubbles and outgoing Arior purple bubbles.
/// </summary>
public static class InboxRichText
{
    private static readonly Brush IncomingTextBrush = FrozenBrush("#201A20");
    private static readonly Brush OutgoingTextBrush = FrozenBrush("#FFFFFF");
    private static readonly Brush IncomingMentionBrush = FrozenBrush("#6A005E");
    private static readonly Brush OutgoingMentionBrush = FrozenBrush("#F6DFB0");
    private static readonly Brush IncomingLinkBrush = FrozenBrush("#6A005E");
    private static readonly Brush OutgoingLinkBrush = FrozenBrush("#F6DFB0");
    private static readonly Brush IncomingBadgeBrush = FrozenBrush("#776D78");
    private static readonly Brush OutgoingBadgeBrush = FrozenBrush("#E6D4E5");

    public static readonly DependencyProperty RunsProperty = DependencyProperty.RegisterAttached(
        "Runs", typeof(IReadOnlyList<InboxTextRun>), typeof(InboxRichText),
        new PropertyMetadata(null, OnVisualStateChanged));

    public static readonly DependencyProperty IsSelfProperty = DependencyProperty.RegisterAttached(
        "IsSelf", typeof(bool), typeof(InboxRichText),
        new PropertyMetadata(false, OnVisualStateChanged));

    public static IReadOnlyList<InboxTextRun>? GetRuns(DependencyObject element) =>
        (IReadOnlyList<InboxTextRun>?)element.GetValue(RunsProperty);

    public static void SetRuns(DependencyObject element, IReadOnlyList<InboxTextRun>? value) =>
        element.SetValue(RunsProperty, value);

    public static bool GetIsSelf(DependencyObject element) => (bool)element.GetValue(IsSelfProperty);
    public static void SetIsSelf(DependencyObject element, bool value) => element.SetValue(IsSelfProperty, value);

    private static void OnVisualStateChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not TextBlock block) return;
        Populate(block, GetRuns(block), GetIsSelf(block));
    }

    internal static void Populate(TextBlock block, IReadOnlyList<InboxTextRun>? runs, bool isSelf)
    {
        block.Inlines.Clear();
        if (runs is null || runs.Count == 0) return;

        var textBrush = isSelf ? OutgoingTextBrush : IncomingTextBrush;
        var mentionBrush = isSelf ? OutgoingMentionBrush : IncomingMentionBrush;
        var linkBrush = isSelf ? OutgoingLinkBrush : IncomingLinkBrush;
        var badgeBrush = isSelf ? OutgoingBadgeBrush : IncomingBadgeBrush;

        foreach (var run in runs)
        {
            switch (run.Kind)
            {
                case InboxTextRunKind.Mention:
                    block.Inlines.Add(new Run(run.Text)
                    {
                        Foreground = mentionBrush,
                        FontWeight = FontWeights.SemiBold,
                        ToolTip = run.IsCurrentGroupCard ? "当前群名片" : null
                    });
                    break;

                case InboxTextRunKind.Link when run.Uri is { } uri:
                    var link = new Hyperlink(new Run(run.Text))
                    {
                        Foreground = linkBrush,
                        NavigateUri = uri,
                        Cursor = Cursors.Hand,
                        TextDecorations = TextDecorations.Underline,
                        ToolTip = $"打开链接\n{uri.AbsoluteUri}"
                    };
                    AutomationProperties.SetName(link, $"打开链接：{run.Text}");
                    link.RequestNavigate += (_, e) =>
                    {
                        e.Handled = true;
                        LinkDisplayFormatter.OpenSafeWebUri(uri);
                    };
                    block.Inlines.Add(link);
                    break;

                case InboxTextRunKind.Badge:
                    block.Inlines.Add(new Run(run.Text)
                    {
                        Foreground = badgeBrush,
                        FontStyle = FontStyles.Normal
                    });
                    break;

                default:
                    block.Inlines.Add(new Run(run.Text) { Foreground = textBrush });
                    break;
            }
        }
    }

    private static Brush FrozenBrush(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromInvariantString(hex)!;
        brush.Freeze();
        return brush;
    }
}
