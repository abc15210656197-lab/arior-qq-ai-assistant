using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.Presentation;

internal partial class ModelMonitorDemoGroupBackground : UserControl
{
    public ModelMonitorDemoGroupBackground() => InitializeComponent();

    public event RoutedEventHandler? ReturnRequested;

    internal void ShowGroup(ModelMonitorGroupBackgroundTarget target)
    {
        var (background, cards) = ReadExample(target.InputSnapshot);
        DemoGroupBackgroundGroupName.Text = target.GroupName;
        DemoGroupBackgroundText.Text = string.IsNullOrWhiteSpace(background) ? "这组测试资料暂无群聊背景。" : background;
        DemoGroupKnowledgeCards.ItemsSource = cards;
        DemoGroupCardsHint.Visibility = cards.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        DemoGroupBackgroundScroll.ScrollToTop();
    }

    private static (string Background, string[] Cards) ReadExample(string snapshot)
    {
        var backgrounds = new List<string>();
        var cards = new List<string>();
        if (!TryReadRow(snapshot))
            foreach (var line in snapshot.Split('\n')) TryReadRow(line);

        return (string.Join("\n\n", backgrounds.Distinct(StringComparer.Ordinal)),
            cards.Distinct(StringComparer.Ordinal).ToArray());

        bool TryReadRow(string row)
        {
            if (string.IsNullOrWhiteSpace(row)) return false;
            try
            {
                using var document = JsonDocument.Parse(row);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return false;
                if (ReadText(root, "derived_group_background")?.Trim() is { Length: > 0 } summary) backgrounds.Add(summary);
                if (root.TryGetProperty("knowledge_card", out var card))
                {
                    if (card.ValueKind == JsonValueKind.String && card.GetString() is { } text)
                        cards.AddRange(text.Split(['；', '\r', '\n'],
                            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
                    else if (card.ValueKind == JsonValueKind.Object && ReadText(card, "text")?.Trim() is { Length: > 0 } body)
                        cards.Add(body);
                }
                return true;
            }
            catch (JsonException) { return false; }
        }
    }

    private static string? ReadText(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal void ClearGroup()
    {
        DemoGroupBackgroundGroupName.Text = "";
        DemoGroupBackgroundText.Text = "";
        DemoGroupKnowledgeCards.ItemsSource = null;
    }

    internal void FocusReturnButton() => DemoGroupBackgroundReturnButton.Focus();

    private void ReturnButton_OnClick(object sender, RoutedEventArgs e) => ReturnRequested?.Invoke(this, e);
}
