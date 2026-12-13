using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Row = QqAiAssistant.App.Presentation.AcademicDrawer.AcademicDrawerRow;

namespace QqAiAssistant.CardLab;

public partial class LabWindow
{
    internal const string Output = @"D:\QQ-AI-Assistant\Build\test-results\CardLab";

    internal void Verify()
    {
        Directory.CreateDirectory(Output);
        static void Check(bool valid, string message)
        {
            if (!valid) throw new InvalidDataException(message);
        }
        WindowStartupLocation = WindowStartupLocation.Manual;
        WindowStyle = WindowStyle.None;
        Left = Top = -10000;
        ShowActivated = ShowInTaskbar = false;
        Show();
        try
        {
            if (_data.IsLocal)
            {
                VerifyLocalReplay();
                return;
            }
            var report = new List<string>();
            var frames = new List<object>();
            Check(_data.Cases.Select(c => c.Id).Distinct().Count() == 44, "Case inventory");
            Check(_data.Phases.Zip(_data.Phases.Skip(1)).All(p => p.First.At < p.Second.At), "Ordered clock");
            var anchor = _data.Anchor;
            Check(_data.Phases[3].At == anchor.AddSeconds(-1) && _data.Phases[4].At == anchor &&
                _data.Phases[5].At == anchor.AddSeconds(1), "Deadline trio");
            foreach (var sample in _data.Cases)
            {
                var batches = sample.Input.Batches;
                Check(batches.SequenceEqual(batches.OrderBy(b => b.At)) &&
                    batches.All(b => b.Messages.All(m => m.At <= b.At)), sample.Id);
                if (sample.Signup)
                    Check(DateTimeOffset.Parse(sample.At!) == anchor && batches[0].At == _data.Phases[1].At, sample.Id);
            }
            for (int i = 0; i < _data.Phases.Length; i++)
            {
                Move(i);
                UpdateLayout();
                var rows = _list.Items.Cast<Row>().ToArray();
                Check(rows.All(r => r.SnapshotInstant == Phase.At &&
                    r.Item.Sources.All(s => s.SentAtUtc <= Phase.At)), "Clock or future message");
                Check(rows.All(r => r.Item.Id is not ("A-0010" or "A-0014")), "Negative controls");
                var signups = rows.Where(r => r.HasRegistration && r.Item.Value.Date is not null).ToArray();
                Check(signups.All(r => r.AsksParticipation && r.Status.RegistrationClosed == (Phase.At > anchor)), "Registration");
                Check(rows.Where(r => r.Item.Id is "A-0021" or "A-0028").All(r => !r.Status.RegistrationClosed), "Undated");
                if (i >= 3) Check(signups.Length == 7, "Seven registrations");
                if (i > 0)
                {
                    Row workshop = rows.Single(r => r.Item.Id == "A-0044");
                    Check(workshop.SessionOverview?.Slots.Select(s => s.Lines.Count).SequenceEqual([4, 1, 1]) == true, "Sessions");
                    if (i == 14) Check(workshop.CardEventDateLabel == "明天 05-11" &&
                        workshop.StatusChips.Count(c => c.IsPassed) == 2, "Approved point");
                    if (i >= 19) Check(workshop.Status.LeadDate is null && workshop.Status.Chips.All(c => c.IsPassed), "Ended");
                    if (i is 3 or 4 or 5 or 11 or 14 or 19 or 20)
                    {
                        _list.ScrollIntoView(workshop);
                        UpdateLayout();
                        Capture($"phase-{i}");
                        var container = (ListBoxItem)_list.ItemContainerGenerator.ContainerFromItem(workshop);
                        Check(container != null, $"Rendered card {i}: {_list.IsVisible} {_list.ActualWidth}x{_list.ActualHeight}");
                        var question = Walk(container!).OfType<TextBlock>().Single(t => t.Name == "RegistrationDecisionQuestion");
                        Check(question.IsVisible && question.Text == (i <= 4 ? "你要报名参加吗？" : "报名已截止，你报上了吗？"), "Rendered prompt");
                    }
                }
                if (i >= 8) Check(rows.Single(r => r.Item.Id == "A-0043").Item.PreviousValues?.Count == 1, "One history entry");
                if (i == 20) Check(rows.All(r => !r.StatusChips.Any(c => c.Text.StartsWith("进行中"))), "No ongoing event");
                if (i == 14)
                {
                    // Exercise the templates beyond the first viewport, including date-only and undated rows.
                    foreach (var row in rows)
                    {
                        _list.ScrollIntoView(row);
                        UpdateLayout();
                        Check(_list.ItemContainerGenerator.ContainerFromItem(row) is ListBoxItem, $"Render {row.Item.Id}");
                    }
                    _list.ScrollIntoView(rows[0]);
                    UpdateLayout();
                }
                // The offline annotation page reads these states rather than reimplementing the clock.
                var frame = BuildFrame(rows, Phase.At);
                frames.Add(new { label = Phase.Label, at = Phase.At, cards = frame });
                report.Add($"{Phase.At:O}\t{Phase.Label}\t{rows.Length} cards\t{signups.Length} registrations");
            }
            Move(3);
            UpdateLayout();
            Check(!_list.Items.Cast<Row>().Any(r => r.Status.RegistrationClosed ||
                r.Item.Sources.Any(s => s.SentAtUtc > Phase.At)), "Rewind");
            for (var index = 1; index <= 5; index++)
            {
                Filter.SelectedIndex = index;
                UpdateLayout();
                Check(_list.Items.Count > 0, "Filter");
                if (index == 1) Check(_list.Items.Count == 7, "Signup filter");
                if (index == 5) Check(_list.Items.Count == 1, "Single workshop");
            }
            Move(14);
            var focus = (Row)_list.Items[0];
            focus.IsSessionListExpanded = true;
            UpdateLayout();
            Capture("expanded");
            Move(19);
            Preview.IsChecked = true;
            Paint();
            UpdateLayout();
            Capture("proposal");
            var labels = Walk(_list).OfType<TextBlock>().Where(t => t.IsVisible).Select(t => t.Text).ToArray();
            Check(labels.Contains("活动已结束") && labels.Contains("05-11 16:00 结束") &&
                labels.Contains("影像技能工作坊报名") && !labels.Any(text => text.Contains("你报上了吗")), "Proposed end");
            Move(18);
            UpdateLayout();
            Check(_list.Items[0] is Row r && r.AsksParticipation && r.StatusChips[0].Text.StartsWith("进行中"), "End too early");
            File.WriteAllText(Path.Combine(Output, "frames.json"), JsonSerializer.Serialize(frames));
            File.WriteAllLines(Path.Combine(Output, "verified.txt"), report);
        }
        finally { Close(); }
    }

    private static object[] BuildFrame(Row[] rows, DateTimeOffset now) => rows.Select(row =>
    {
        var last = row.Item.Sources.Last();
        var preview = EndedPreview.Project(row, now) as EndedPreview;
        return new
        {
            id = row.SectionHeading?.Split(' ')[0], name = row.CardTitle, day = row.CardEventDateLabel,
            time = row.CardEventSubLabel, details = row.CardDetails, ask = row.AsksParticipation,
            closed = row.Status.RegistrationClosed, kind = row.HasRegistration ? "待办 · 报名" : row.IsTask ? "待办" : row.Item.Value.Kind == QqAiAssistant.App.Services.AcademicWorkflow.AcademicItemKind.Notice ? "通知" : "日程",
            chips = row.StatusChips.Select(c => new { text = c.Text, passed = c.IsPassed, hot = c.IsHighlight }),
            group = last.GroupName, published = last.SentAtUtc.ToOffset(now.Offset).ToString("MM-dd HH:mm:ss"),
            end = preview?.CardEventSubLabel, summary = row.SessionOverview?.Summary
        };
    }).ToArray();

    private static IEnumerable<DependencyObject> Walk(DependencyObject obj)
    {
        yield return obj;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(obj); i++)
            foreach (var child in Walk(VisualTreeHelper.GetChild(obj, i))) yield return child;
    }

    private void Capture(string name)
    {
        var bitmap = new RenderTargetBitmap((int)ActualWidth, (int)ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(this);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(Output, name + ".png"));
        encoder.Save(file);
    }
}
