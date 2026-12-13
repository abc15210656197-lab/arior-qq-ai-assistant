using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;
using Row = QqAiAssistant.App.Presentation.AcademicDrawer.AcademicDrawerRow;

namespace QqAiAssistant.CardLab;

internal sealed partial record Timeline(DateTimeOffset Anchor, Phase[] Phases, Scenario[] Cases)
{
    internal static Timeline Load()
    {
        if (TryLoadLocal() is { } replay) return replay;
        using var stream = typeof(Timeline).Assembly.GetManifestResourceStream("Timeline.json")!;
        return JsonSerializer.Deserialize<Timeline>(stream, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }
}

internal sealed record Phase(string Label, DateTimeOffset At, bool Jump = false, string? Hint = null);
internal sealed record Input(Batch[] Batches);
internal sealed record Batch(DateTimeOffset At, Message[] Messages);
internal sealed record Link(string Text);
internal sealed record Message(string Id, DateTimeOffset At, string Group, string Text,
    [property: JsonPropertyName("group_kind")] string Kind,
    [property: JsonPropertyName("attachment_description")] string? Attachment, Link[]? Links, string? Sender = null,
    string? ImageSha = null, string[]? ImageShas = null, string? DateNote = null)
{
    internal IEnumerable<string> Pictures => ImageShas is { Length: > 0 } ? ImageShas : ImageSha is { } sha ? [sha] : [];
    internal string Body => string.Join("\n", new[] { Text, Attachment, Links?.FirstOrDefault()?.Text, DateNote }
        .Where(text => !string.IsNullOrWhiteSpace(text)));
}

internal sealed record Update(int Index, string Text, bool Replace);
internal sealed record Session(string At, string? End, string? Room, string Name, string? Wording = null);
internal sealed record Companion(int Index, string Title, string Details, string? At, string? Wording = null,
    string? Kind = null, ReplayStage[]? Stages = null);
internal sealed record ReplayStage(int Index, string Details, string? Title = null);

internal sealed record Scenario(string Id, string Title, string Kind, string Details, string? At,
    string? End, Input Input, Session[]? Sessions, string? Results, Update[]? Updates,
    int DeadlineFrom, int EndDisputedFrom, int ShowFrom, string? OriginalAt, int ChangedFrom, Companion? Companion,
    string? Provenance = null, int SessionsFrom = 0, string? Wording = null, ReplayStage[]? Stages = null,
    string? Role = null, string? Suite = null)
{
    private static DateOnly? Day(string? stamp) => stamp is null ? null :
        DateOnly.ParseExact(stamp[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static TimeOnly? Time(string? stamp) => stamp is not { Length: > 10 } ? null :
        TimeOnly.ParseExact(stamp.Substring(11, 5), "HH:mm", CultureInfo.InvariantCulture);

    private static TimeOnly? Until(string? end) => end is null ? null :
        TimeOnly.ParseExact(end, "HH:mm", CultureInfo.InvariantCulture);

    internal string Heading => Role == "ui" ? $"{Id} · 界面" : Suite == "positive" ? $"{Id} · 正例" :
        Provenance is null or "原消息" ? Id : $"{Id} · {Provenance}";
    internal bool HasDeadline(DateTimeOffset now) =>
        Signup && (DeadlineFrom <= 1 || Received(now).Length >= DeadlineFrom);

    public bool Signup => Kind == "signup";
    public bool Undated => Kind is "choice" or "notice" or "task" || At?.Length == 10;

    // Only the prefix that has actually arrived is visible, including in the evidence view.
    internal Message[] Received(DateTimeOffset now) => Input.Batches.TakeWhile(batch => batch.At <= now)
        .SelectMany(batch => batch.Messages).Where(message => message.At <= now).ToArray();

    private AcademicSource Source(Message message) =>
        new(Id + "-" + message.Id, Id + "-group", message.Group, message.At.ToUniversalTime());

    private AcademicCandidate Candidate(Message[] messages, int count)
    {
        var stamp = count < DeadlineFrom ? null : count < ChangedFrom ? OriginalAt : At;
        var details = Details;
        foreach (var change in Updates ?? [])
            if (count >= change.Index) details = change.Replace ? change.Text : details + change.Text;
        // A pending proposal can change the explanation without changing the active date or revision count.
        var stage = Stages?.LastOrDefault(s => count >= s.Index);
        var title = stage?.Title ?? Title;
        details = stage?.Details ?? details;
        var kind = Kind switch
        {
            "event" => AcademicItemKind.Event,
            "notice" => AcademicItemKind.Notice,
            _ => AcademicItemKind.Task
        };
        var first = messages[0];
        var value = new AcademicCandidate(title, kind, first.Body, Date: Day(stamp), Time: Time(stamp),
            EndTime: EndDisputedFrom > 0 && count >= EndDisputedFrom ? null : Until(End), DisplayTitle: title, Details: details) { ScheduleWording = Wording };
        if (Kind is "signup" or "choice")
        {
            var evidence = SessionsFrom > 1 && count >= SessionsFrom ? messages[SessionsFrom - 1] : first;
            var source = Source(evidence);
            var sessions = (Sessions ?? []).Where(_ => count >= SessionsFrom).Select(s => new AcademicRegistrationSession(
                Day(s.At)!.Value, Time(s.At), EndDisputedFrom > 0 && count >= EndDisputedFrom ? null : Until(s.End), s.Room, s.Wording, new(source, evidence.Body))
                { Title = s.Name }).ToImmutableArray();
            value = value with { Registration = new AcademicRegistration(title) { Sessions = sessions } };
            if (Results is not null) value = value with
            {
                LayeredText = new(null, [], [new("入选结果公布", Day(Results)!.Value, new(source, first.Text))])
            };
        }
        return value;
    }

    internal IEnumerable<Row> Rows(DateTimeOffset now)
    {
        var messages = Received(now);
        if (Kind == "none" || messages.Length < Math.Max(1, ShowFrom)) yield break;
        var value = Candidate(messages, messages.Length);
        var sources = messages.Where(m => m.Kind != "user" && (Companion is null || m == messages[0] ||
                (Companion.Index > 1 && (messages.Length < Companion.Index || m.At < messages[Companion.Index - 1].At))))
            .Select(Source).ToArray();
        var previous = new List<AcademicRevision>();
        foreach (var update in Updates ?? [])
        {
            if (update.Index > messages.Length) continue;
            var old = Candidate(messages, update.Index - 1);
            previous.Add(new(old, sources[0], messages[update.Index - 1].At.ToUniversalTime())
            {
                FollowUp = new(new(sources[0], old.Evidence), new(Source(messages[update.Index - 1]),
                    messages[update.Index - 1].Text), update.Text, null),
                ResultValue = Candidate(messages, update.Index)
            });
        }
        if (ChangedFrom > 1 && ChangedFrom <= messages.Length)
            previous.Add(new(Candidate(messages, ChangedFrom - 1), sources[0], messages[ChangedFrom - 1].At.ToUniversalTime()));
        var item = new AcademicItem(Id, value, AcademicItemStatus.Active, sources, PreviousValues: previous);
        yield return new Row(item, Heading) { SnapshotInstant = now };
        if (Companion is { } other && other.Index <= messages.Length)
        {
            var second = messages[other.Index - 1];
            var stage = other.Stages?.LastOrDefault(s => messages.Length >= s.Index);
            var next = value with { Title = other.Title, DisplayTitle = other.Title, Details = stage?.Details ?? other.Details,
                Date = Day(other.At ?? At), Evidence = second.Body, ScheduleWording = other.Wording,
                Kind = other.Kind == "event" ? AcademicItemKind.Event : value.Kind };
            var secondary = messages.Skip(other.Index - 1).Select(Source).ToArray();
            yield return new Row(new(Id + "-2", next, AcademicItemStatus.Active, secondary), Heading)
                { SnapshotInstant = now };
        }
    }
}

// Provides the ordinary drawer's XAML without a live workflow, store, network or system clock override.
internal sealed class EmptySource : IAcademicDrawerSource
{
    public event Action? Changed { add { } remove { } }
    public AcademicDrawerSnapshot GetSnapshot() => new(null, [], "", false);
    public Task EnableAsync(IReadOnlyList<string> groupIds) => Task.CompletedTask;
    public Task EnableCommunityAsync(IReadOnlyList<string> groupIds) => Task.CompletedTask;
    public Task SetPausedAsync(bool paused) => Task.CompletedTask;
    public Task ImportPreviewAsync() => Task.CompletedTask;
    public Task RetryAsync() => Task.CompletedTask;
    public Task RefreshAsync() => Task.CompletedTask;
    public Task RecheckItemAsync(string itemId) => Task.CompletedTask;
    public Task SaveAsync(AcademicDrawerDraft draft) => Task.CompletedTask;
    public Task SetCompletedAsync(string itemId, bool completed) => Task.CompletedTask;
    public Task ResolveReviewAsync(string itemId, bool accept) => Task.CompletedTask;
    public Task OpenEvidenceAsync(AcademicSource source) => Task.CompletedTask;
    public Task<AcademicProfileDiscovery?> DiscoverProfileAsync() => Task.FromResult<AcademicProfileDiscovery?>(null);
    public Task SaveProfileAsync(AcademicProfile profile) => Task.CompletedTask;
    public Task KeepItemAsync(string itemId) => Task.CompletedTask;
}
