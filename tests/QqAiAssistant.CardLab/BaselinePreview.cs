using System.IO;
using System.Windows;
using System.Windows.Controls;
using Row = QqAiAssistant.App.Presentation.AcademicDrawer.AcademicDrawerRow;

namespace QqAiAssistant.CardLab;

public partial class LabWindow
{
    // Local reference frames only. No saved prompt output or answers are consumed.
    internal void CaptureBaseline()
    {
        var folder = AppContext.BaseDirectory;
        var path = Path.Combine(folder, "baseline-frames.local");
        if (!folder.StartsWith(@"D:\", StringComparison.OrdinalIgnoreCase) || !_data.IsLocal || File.Exists(path))
            throw new InvalidOperationException("Use a fresh private staging directory on D.");
        WindowStartupLocation = WindowStartupLocation.Manual;
        WindowStyle = WindowStyle.None;
        Left = Top = -10000;
        ShowActivated = ShowInTaskbar = false;
        Show();
        try
        {
            var frames = new List<object>();
            Filter.SelectedIndex = 0;
            Preview.IsChecked = false;
            void Capture(string id, string phase, int index, bool ended = false)
            {
                if (index < 0) throw new InvalidDataException("Missing clock boundary.");
                Preview.IsChecked = ended;
                Move(index);
                Paint();
                UpdateLayout();
                var item = _list.Items.Cast<object>().Single(x => Unwrap(x) is Row row &&
                    row.Item.Id == id && !ReferenceEquals(row, _choiceRow));
                var card = (Row)Unwrap(item)!;
                if (card.Item.Sources.Any(s => s.SentAtUtc > Phase.At)) throw new InvalidDataException("Future source.");
                _list.ScrollIntoView(item);
                UpdateLayout();
                var parent = (ListBoxItem)_list.ItemContainerGenerator.ContainerFromItem(item);
                var panel = Walk(parent).OfType<Border>().First(b => b.Name == "ChecklistRowSurface");
                var buttons = Walk(panel).OfType<Button>().Where(b => b.IsVisible).Select(b => b.Content?.ToString()).ToArray();
                if (phase is "before" or "exact" or "after")
                {
                    var closed = phase == "after";
                    if (!card.AsksParticipation || card.Status.RegistrationClosed != closed ||
                        !buttons.Contains(closed ? "报上了" : "我要报名"))
                        throw new InvalidDataException("Wrong registration affordance.");
                }
                if (ended && (buttons.Contains("报上了") || !Walk(panel).OfType<TextBlock>()
                        .Any(b => b.IsVisible && b.Text == "活动已结束")))
                    throw new InvalidDataException("Invalid end preview.");
                frames.Add(new { id, phase, at = Phase.At, w = panel.ActualWidth, h = panel.ActualHeight,
                    png = RenderCard(panel, 1.25) });
            }
            // Frozen development and UI membership. Never render a hidden case into the report.
            foreach (var id in new[] { "A-0024", "A-0026", "A-0029", Workshop, "A-0050" })
            {
                var sample = _data.Cases.Single(s => s.Id == id && s.Signup);
                var end = DateTimeOffset.Parse(sample.At!);
                foreach (var (key, second) in new[] { ("before", -1), ("exact", 0), ("after", 1) })
                    Capture(id, key, Array.FindIndex(_data.Phases, p => p.At == end.AddSeconds(second)));
            }
            Filter.SelectedIndex = 5;
            var last = Array.FindIndex(_data.Phases, p => p.Label == "工作坊结束");
            if (last <= 0 || _data.Phases[last-1].At.AddSeconds(1) != _data.Phases[last].At)
                throw new InvalidDataException("Missing event end.");
            Capture(Workshop, "running", last - 1);
            Capture(Workshop, "finished", last, ended: true);
            Capture(Workshop, "rewind", last - 1);
            if (!_list.Items.OfType<Row>().Single(r => !ReferenceEquals(r, _choiceRow)).AsksParticipation)
                throw new InvalidDataException("Rewind retained the finished state.");
            var choices = VerifyChoices(save: false);
            Timeline.SaveFrames(path, new { frames, choices });
        }
        finally { Close(); }
    }
}
