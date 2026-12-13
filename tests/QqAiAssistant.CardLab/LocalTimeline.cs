using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Presentation;
using Row = QqAiAssistant.App.Presentation.AcademicDrawer.AcademicDrawerRow;

namespace QqAiAssistant.CardLab;

internal sealed partial record Timeline
{
    private static readonly byte[] Purpose = Encoding.UTF8.GetBytes("Arior.CardLab.DateOnly.v1");
    public Dictionary<string, byte[]>? Originals { get; init; }
    internal bool IsLocal => Originals is not null;

    // Private recordings are never included in the assembly or copied by the normal build.
    private static Timeline? TryLoadLocal()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "CardLab.local");
        if (!File.Exists(file)) return null;
        var bytes = ProtectedData.Unprotect(File.ReadAllBytes(file), Purpose, DataProtectionScope.CurrentUser);
        try
        {
            var value = JsonSerializer.Deserialize<Timeline>(bytes, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (value is not { IsLocal: true } || value.Cases.Length == 0 ||
                value.Cases.Any(c => string.IsNullOrWhiteSpace(c.Provenance)) ||
                !value.Phases.Any(p => p.At == value.Anchor.AddSeconds(-1)))
                throw new InvalidDataException("本机回放文件不完整。");
            return value;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static Dictionary<string, AcademicItem>? ReadReferenceCards()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "items.local");
        if (!File.Exists(file)) return null;
        var bytes = ProtectedData.Unprotect(File.ReadAllBytes(file), Purpose, DataProtectionScope.CurrentUser);
        try
        {
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            options.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
            return JsonSerializer.Deserialize<Dictionary<string, AcademicItem>>(bytes, options);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static void SaveFrames(string path, object frames)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(frames);
        try { File.WriteAllBytes(path, ProtectedData.Protect(bytes, Purpose, DataProtectionScope.CurrentUser)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}

public partial class LabWindow
{
    private BitmapImage ReadImage(string key)
    {
        var image = new BitmapImage();
        using var stream = new MemoryStream(_data.Originals![key], writable: false);
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }

    private StackPanel Evidence(Scenario sample)
    {
        var content = new StackPanel { Margin = new Thickness(22, 14, 22, 24) };
        foreach (var message in sample.Received(Phase.At))
        {
            content.Children.Add(new TextBlock
            {
                Text = $"{message.At:yyyy-MM-dd HH:mm:ss}　{message.Group}　{message.Sender}",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 5),
                FontWeight = FontWeights.SemiBold
            });
            content.Children.Add(new TextBlock { Text = message.Body, TextWrapping = TextWrapping.Wrap });
            foreach (var key in message.Pictures)
            {
                content.Children.Add(new TextBlock
                {
                    Text = "QQ 原图 · 图内日期未改", Margin = new Thickness(0, 10, 0, 6),
                    FontSize = 12
                });
                content.Children.Add(new Image
                {
                    Source = ReadImage(key), StretchDirection = System.Windows.Controls.StretchDirection.DownOnly,
                    HorizontalAlignment = HorizontalAlignment.Left, MaxWidth = 640
                });
            }
        }
        return content;
    }

    private void ShowLocalEvidence(Scenario sample)
    {
        var panel = new ScrollViewer
        {
            Content = Evidence(sample), VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        new Window
        {
            Title = $"{sample.Id} · {sample.Provenance} · 日期已平移", Owner = this,
            Width = 720, Height = Math.Min(740, SystemParameters.WorkArea.Height * 0.85),
            Content = panel, Background = Background, FontSize = 15,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        }.ShowDialog();
    }

    private void CheckReplayBoundaries(Row[] rows)
    {
        foreach (var row in rows)
        {
            var sample = _data.Cases.First(s => s.Id == row.SectionHeading?.Split(' ')[0]);
            var arrived = sample.Received(Phase.At).Length;
            if (sample.Id == "A-0023" &&
                (row.Item.Value.Time != new TimeOnly(arrived < 4 ? 18 : 16, 30) ||
                    row.Item.PreviousValues?.Count != (arrived < 4 ? 0 : 1)))
                throw new InvalidDataException("Proposed change applied as final");
            if (sample.Id == "A-0025" && (row.Item.Value.Time != new TimeOnly(16, 10) ||
                row.CardDetails?.Contains("304") != (arrived >= 2)))
                throw new InvalidDataException("Venue supplement lost its time or arrived early");
            if (sample.Id == "A-0029" && (row.Item.Value.Date.HasValue != (arrived >= 2) ||
                row.Item.Value.Registration?.GetSessions().Single().Time.HasValue != false))
                throw new InvalidDataException("Inferred a missing registration time");
            if (sample.Id == "A-0043" && row.Item.PreviousValues?.Count != (arrived >= 3 ? 1 : 0))
                throw new InvalidDataException("Homework update count");
        }
    }

    private void CaptureReferences()
    {
        // Optional, temporary, encrypted input. No workflow state or identifiers go into the captures.
        if (Timeline.ReadReferenceCards() is not { } source) return;
        var cards = new Dictionary<string, object>();
        var instant = DateTimeOffset.Now;
        foreach (var (key, item) in source)
        {
            var pending = item.PendingScheduleProposals.FirstOrDefault();
            var proposalOnly = item.Disposition == AcademicItemDisposition.Read && pending is not null;
            object row = proposalOnly
                ? new AcademicDrawer.ProposalRow(item.Id, item.Value.Kind, pending!, false,
                    conflict: item.GetScheduleProposalConflict(pending!))
                : new Row(item, null) { SnapshotInstant = instant };
            _list.ItemsSource = null;
            _list.ItemTemplate = (DataTemplate)_list.Resources[proposalOnly ? "ChecklistProposalTemplate" : "ChecklistItemTemplate"];
            _list.ItemsSource = new[] { row };
            _list.ScrollIntoView(row);
            UpdateLayout();
            var container = (ListBoxItem)_list.ItemContainerGenerator.ContainerFromItem(row);
            FrameworkElement surface = proposalOnly ? container : Walk(container).OfType<Border>().First(b => b.Name == "ChecklistRowSurface");
            cards.Add(key, new { w = surface.ActualWidth, h = surface.ActualHeight, png = RenderCard(surface, 1.25) });
        }
        Timeline.SaveFrames(Path.Combine(Output, "references.local"), new { instant, cards });
    }

    private void VerifyLocalReplay()
    {
        static void Check(bool ok, string error)
        {
            if (!ok) throw new InvalidDataException(error);
        }
        Filter.SelectedIndex = 0;
        var frames = new List<object>();
        var rendered = new HashSet<string>();
        var images = new HashSet<string>();
        Check(_data.Cases.Select(c => c.Id).Distinct().Count() == _data.Cases.Length, "Duplicate scenario");
        Check(_data.Phases.Zip(_data.Phases.Skip(1)).All(p => p.First.At < p.Second.At), "Unordered playback");
        var curated = _data.Cases.All(c => c.Role is not null);
        foreach (var sample in _data.Cases)
        {
            var batches = sample.Input.Batches;
            Check(batches.Length > 0 && batches.SequenceEqual(batches.OrderBy(b => b.At)) &&
                batches.All(b => b.Messages.Length > 0 && b.Messages.All(m => m.At == b.At)), sample.Id);
            if (curated)
            {
                Check(sample.Role is "model" or "ui", "Unknown assessment type");
                for (var n = 0; n < batches.Length; n++)
                    Check(_data.Phases.Any(p => p.At >= batches[n].At &&
                        (n + 1 == batches.Length || p.At < batches[n + 1].At)), $"Skipped step {sample.Id}");
            }
            foreach (var sha in batches.SelectMany(b => b.Messages).SelectMany(m => m.Pictures))
            {
                if (!images.Add(sha)) continue;
                Check(Convert.ToHexStringLower(SHA256.HashData(_data.Originals![sha])) == sha &&
                    ReadImage(sha).PixelWidth > 0, "Image integrity");
            }
            if (sample.Signup && sample.At is { } deadline)
            {
                var d = DateTimeOffset.Parse(deadline);
                foreach (int second in new[] { -1, 0, 1 })
                {
                    var probe = d.AddSeconds(second);
                    Check(_data.Phases.Any(p => p.At == probe), "Missing registration boundary");
                    var row = sample.Rows(probe).Single();
                    Check(row.AsksParticipation && row.Status.RegistrationClosed == (second > 0), "Registration state");
                }
            }
        }
        for (var i = 0; i < _data.Phases.Length; i++)
        {
            Move(i);
            UpdateLayout();
            var rows = _list.Items.Cast<Row>().ToArray();
            Check(rows.All(r => r.SnapshotInstant == Phase.At && r.Item.Sources.All(s => s.SentAtUtc <= Phase.At)), "Future message");
            foreach (var row in rows.Where(r => rendered.Add(r.Item.Id)))
            {
                _list.ScrollIntoView(row);
                UpdateLayout();
                Check(_list.ItemContainerGenerator.ContainerFromItem(row) is ListBoxItem, "Unrendered card");
            }
            if (curated) CheckReplayBoundaries(rows);
            if (Phase.At == _data.Anchor.AddSeconds(1))
            {
                var workshop = rows.Single(r => r.Item.Id == "A-0044");
                Check(workshop.Status.RegistrationClosed && workshop.SessionOverview!.Slots
                    .Select(s => s.Lines.Count).SequenceEqual([4, 1, 1]), "Workshop registration");
            }
            frames.Add(new { label = Phase.Label, at = Phase.At, jump = Phase.Jump, cards = BuildFrame(rows, Phase.At) });
        }
        foreach (var sample in _data.Cases)
        {
            Check(sample.Received(Phase.At).Length == sample.Input.Batches.Sum(b => b.Messages.Length), "Truncated playback");
            Check(Evidence(sample).Children.Count > 0, "Empty evidence");
        }
        // Exercise the local template itself at the approved point, final second and rewind.
        Filter.SelectedIndex = 5;
        Move(Array.FindIndex(_data.Phases, p => p.Label == "原卡时刻"));
        var approved = (Row)_list.Items[0];
        Check(approved.StatusChips.Count(c => c.IsPassed) == 2 &&
            approved.CardEventDateLabel.StartsWith("明天") && approved.CardEventSubLabel == "11:00 开始",
            "Workshop reference");
        Preview.IsChecked = true;
        var end = Array.FindIndex(_data.Phases, p => p.Label == "工作坊结束");
        Check(end > 0 && _data.Phases[end - 1].At == _data.Phases[end].At.AddSeconds(-1), "End boundary");
        Move(end);
        UpdateLayout();
        var labels = Walk(_list).OfType<TextBlock>().Where(t => t.IsVisible).Select(t => t.Text).ToArray();
        Check(labels.Contains("活动已结束") && labels.Contains($"{Phase.At:MM-dd HH:mm} 结束") &&
            !labels.Any(text => text.Contains("你报上了吗")), "Local end preview");
        Move(end - 1);
        Check(_list.Items[0] is Row active && active.AsksParticipation &&
            active.StatusChips[0].Text.StartsWith("进行中"), "Local preview rewind");
        Preview.IsChecked = false;
        Filter.SelectedIndex = 0;
        Move(0);
        Check(_data.Cases.All(s => s.Received(Phase.At).Length == 0), "Rewind");
        VerifyChoices();
        CaptureReferences();
        Timeline.SaveFrames(Path.Combine(Output, "frames.local"), frames);
        File.WriteAllText(Path.Combine(Output, "verified-local.txt"),
            $"scenarios={_data.Cases.Length}, phases={frames.Count}, rendered={rendered.Count}, images={images.Count}, workshop=6/6, toggles=12");
    }
}
