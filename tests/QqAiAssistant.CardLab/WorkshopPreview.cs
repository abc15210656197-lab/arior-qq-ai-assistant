using System.Collections.Immutable;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QqAiAssistant.App.Services.AcademicWorkflow;
using Row = QqAiAssistant.App.Presentation.AcademicDrawer.AcademicDrawerRow;
using Choice = QqAiAssistant.App.Presentation.AcademicDrawer.RegistrationChoice;

namespace QqAiAssistant.CardLab;

public partial class LabWindow
{
    private const string Workshop = "A-0044";
    private readonly Dictionary<string, DateTimeOffset> _selected = new();
    private DateTimeOffset? _opened;
    private Row? _choiceRow;

    // Project the same item into the Held template without creating a second test or writing to a store.
    private Row AfterSignup(Row original)
    {
        var item = original.Item with
        {
            Participation = AcademicParticipationDecision.Participating,
            Disposition = AcademicItemDisposition.Held,
            ConfirmedRegistrationSessionIds = _selected.Count == 0 ? null : _selected.Keys.ToImmutableArray()
        };
        return new Row(item, $"点「{original.ParticipationAction}」后 · 挂起　已选 {_selected.Count} 场 · 仅供测试")
            { SnapshotInstant = Phase.At };
    }

    private void AppendChoices(List<Row> rows)
    {
        _choiceRow = null;
        if (!_data.IsLocal) return;
        if (Phase.At < _opened) _opened = null;
        foreach (var key in _selected.Where(pair => pair.Value > Phase.At).Select(pair => pair.Key).ToArray())
            _selected.Remove(key);
        var index = rows.FindIndex(row => row.Item.Id == Workshop);
        if (index < 0 || (Filter.SelectedIndex != 5 && _opened is null)) return;
        var row = rows[index];
        if (!row.AsksParticipation || row.Item.GetRegistrationSessions().Count == 0 ||
            (Preview.IsChecked == true && EndedPreview.Project(row, Phase.At) is EndedPreview)) return;
        _choiceRow = AfterSignup(row);
        rows.Insert(index + 1, _choiceRow);
    }

    private bool TryChoose(Button button)
    {
        if (!_data.IsLocal) return false;
        if (button.DataContext is Choice choice && _choiceRow is { } current && choice.ItemId == Workshop)
        {
            var key = current.Item.RegistrationSessionId(choice.Session);
            if (!_selected.Remove(key)) _selected.Add(key, Phase.At);
        }
        else if (button is { Tag: "True", DataContext: Row row } && row.Item.Id == Workshop && row.AsksParticipation)
            _opened = Phase.At;
        else return false;

        Pause();
        Paint();
        if (_choiceRow is { } preview)
        {
            _list.ScrollIntoView(preview);
            Hint.Text = $"挂起 · {preview.RegistrationChoices.Count} 场，已选 {preview.Item.GetCalendarItems().Count()} 场。仅在此处模拟，未修改实际周历。";
        }
        return true;
    }

    private static byte[] RenderCard(FrameworkElement parent, double scale = 1.5)
    {
        var size = new Rect(0, 0, parent.ActualWidth, parent.ActualHeight);
        // A ListBoxItem has a scroll offset. Draw in its own coordinates, as used by the hit targets.
        var surface = new DrawingVisual();
        using (var context = surface.RenderOpen())
        {
            var brush = new VisualBrush(parent) { Stretch = Stretch.Fill };
            context.DrawRectangle(brush, null, size);
        }
        var image = new RenderTargetBitmap((int)Math.Ceiling(size.Width * scale), (int)Math.Ceiling(size.Height * scale),
            96 * scale, 96 * scale, PixelFormats.Pbgra32);
        image.Render(surface);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }

    private object VerifyChoices(bool save = true)
    {
        static void Require(bool valid, string what)
        {
            if (!valid) throw new InvalidDataException(what);
        }
        Button[] Buttons(Row row)
        {
            _list.ScrollIntoView(row);
            UpdateLayout();
            var container = (ListBoxItem)_list.ItemContainerGenerator.ContainerFromItem(row);
            return Walk(container).OfType<Button>().Where(b => b.IsVisible).ToArray();
        }
        object CaptureCard(Row row)
        {
            var actions = Buttons(row).Where(b => b.DataContext is Choice && b.Content is "加入周历" or "移出周历").ToArray();
            Require(actions.Length == 6, "Six visible choices");
            var container = (ListBoxItem)_list.ItemContainerGenerator.ContainerFromItem(row);
            var parent = Walk(container).OfType<Border>().First(b => b.Name == "ChecklistRowSurface");
            var boxes = actions.Select(b =>
            {
                var point = b.TranslatePoint(new Point(), parent);
                var option = (Choice)b.DataContext;
                return new { x = point.X, y = point.Y, w = b.ActualWidth, h = b.ActualHeight,
                    title = option.Title, when = option.Arrangement, action = option.ActionLabel };
            }).ToArray();
            return new { w = parent.ActualWidth, h = parent.ActualHeight, boxes, png = RenderCard(parent) };
        }
        Filter.SelectedIndex = 0;
        Move(Array.FindIndex(_data.Phases, p => p.At == _data.Anchor.AddSeconds(-1)));
        var first = _list.Items.OfType<Row>().Single(r => r.Item.Id == Workshop);
        Require(_choiceRow is null && TryChoose(Buttons(first).Single(b => b.Content is "我要报名")), "Open workshop");
        var held = _choiceRow!;
        Require(held.ShowsRegistrationChoices && !held.AsksParticipation && !held.Item.GetCalendarItems().Any() &&
            held.RegistrationChoices.GroupBy(c => (c.Session.Date, c.Session.Time)).Select(g => g.Count())
                .SequenceEqual([4, 1, 1]), "Initial held card");
        var empty = CaptureCard(held);
        object? selected = null;
        for (var i = 0; i < 12; i++)
        {
            var add = i < 6;
            var ordinal = i % 6;
            var before = _choiceRow!;
            var choice = before.RegistrationChoices[ordinal];
            var button = Buttons(before).Single(b => b.DataContext is Choice option &&
                option.Session == choice.Session && b.Content?.ToString() == option.ActionLabel);
            Require(choice.IsSelected != add && TryChoose(button), "Toggle one session");
            var after = _choiceRow!;
            var keys = after.RegistrationChoices.Where(c => c.IsSelected).Select(c => c.Title).ToHashSet();
            Require(keys.Count == (add ? ordinal + 1 : 5 - ordinal) &&
                keys.SetEquals(after.Item.GetCalendarItems().Select(i => i.Value.Title)) &&
                after.RegistrationChoices[ordinal].IsSelected == add && !first.Item.GetCalendarItems().Any(), "Isolated week");
            if (i == 5) selected = CaptureCard(after);
        }
        Move(Array.FindIndex(_data.Phases, p => p.At == _data.Anchor.AddSeconds(1)));
        var closed = _list.Items.OfType<Row>().Single(r => r.Item.Id == Workshop && r.AsksParticipation);
        Require(TryChoose(Buttons(closed).Single(b => b.Content is "报上了")) &&
            _choiceRow!.RegistrationChoices.Count == 6 && !_selected.Any(), "Closed confirmation");
        Move(0);
        Require(_choiceRow is null && _opened is null && _selected.Count == 0, "Choice rewind");
        var result = new { empty, selected };
        if (save) Timeline.SaveFrames(Path.Combine(Output, "workshop.local"), result);
        return result;
    }
}
