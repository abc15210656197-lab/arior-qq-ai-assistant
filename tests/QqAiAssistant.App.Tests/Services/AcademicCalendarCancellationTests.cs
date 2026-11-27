using System.IO;
using System.Security.Cryptography;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicCalendarCancellationTests : IDisposable
{
    private const string Group = "10002";
    private const string OtherGroup = "10003";
    private static readonly DateTimeOffset Start = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly AcademicCandidate Activity = new("城市夜间观测", AcademicItemKind.Event,
        "城市夜间观测于11月23日18:30至20:00进行。", Date: new(2026, 11, 23), Time: new(18, 30), EndTime: new(20, 0));
    private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"calendar-cancel-{Guid.NewGuid():N}.db");
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private EncryptedMessageArchive? _archive;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CalendarSlotSurvivesNotificationAndOpeningUntilExplicitRemoval(bool suggestOnly)
    {
        var store = Open();
        store.Enable([Group], Start);
        store.SaveAdvancedOptions(AcademicAdvancedOptions.Default with
        {
            HeldItemChange = suggestOnly ? AcademicHeldItemChange.SuggestOnly : AcademicHeldItemChange.MoveAutomatically
        });
        ApplyOfficial(store, Source("original", 1), Activity);
        var id = Original(store).Id;
        store.SetItemDisposition(id, AcademicItemDisposition.Held);
        var before = Assert.Single(Original(store).GetCalendarItems());
        var notice = Source("cancel", 2);
        var cancellation = WholeCancellation(id);
        ApplyOfficial(store, notice, cancellation);

        store = Open();
        var original = Original(store);
        var reminder = Assert.Single(original.CalendarCancellations ?? []);
        Assert.Equal(id, original.Id);
        Assert.True(reminder.ReminderPending);
        Assert.False(reminder.Removed);
        Assert.Equal(notice, reminder.Citation.Source);
        Assert.Equal(cancellation.Evidence, reminder.Citation.Quote);
        Assert.Equal(before.Value.Date, Assert.Single(original.GetCalendarItems()).Value.Date);

        store.AcknowledgeCalendarCancellation(id, reminder.Key);
        ApplyOfficial(store, Source("cancel-repeated", 3), cancellation);
        store = Open();
        original = Original(store);
        var acknowledged = Assert.Single(original.CalendarCancellations ?? []);
        Assert.Equal(reminder.Key, acknowledged.Key);
        Assert.False(acknowledged.ReminderPending);
        Assert.False(acknowledged.Removed);
        var stillScheduled = Assert.Single(original.GetCalendarItems());
        Assert.Equal(before.Id, stillScheduled.Id);
        Assert.Equal(before.Value.Time, stillScheduled.Value.Time);
        Assert.Equal(before.Value.EndTime, stillScheduled.Value.EndTime);

        store.RemoveCancelledCalendarItem(id, reminder.Key);
        store.RemoveCancelledCalendarItem(id, reminder.Key);
        ApplyOfficial(store, Source("cancel-removal-repeat", 4), cancellation);
        var retryTime = Start.AddMinutes(5);
        Assert.Equal(1, store.ReenqueueOfficialMessagesForRetry(Group, notice.GroupName,
            [(notice.MessageId, notice.SentAtUtc)], retryTime, replaceEarlierResults: true));
        ApplyNextOfficial(store, retryTime, cancellation);
        var retained = Original(Open());
        Assert.Equal(id, retained.Id);
        Assert.Empty(retained.GetCalendarItems());
        Assert.Equal(Activity.Date, retained.Value.Date);
        Assert.Equal(Activity.Time, retained.Value.Time);
        Assert.Null(retained.Participation);
        var removed = Assert.Single(retained.CalendarCancellations ?? []);
        Assert.False(removed.ReminderPending);
        Assert.True(removed.Removed);
        Assert.Equal(cancellation.Evidence, removed.Citation.Quote);
    }

    [Fact]
    public void LegacyCancellationWithoutAScopeCannotRemoveAHeldSlotThroughGenericApproval()
    {
        var store = Open();
        store.Enable([Group], Start);
        store.SaveAdvancedOptions(AcademicAdvancedOptions.Default with { HeldItemChange = AcademicHeldItemChange.SuggestOnly });
        ApplyOfficial(store, Source("original", 1), Activity);
        var id = Original(store).Id;
        store.SetItemDisposition(id, AcademicItemDisposition.Held);
        ApplyOfficial(store, Source("legacy-review", 2), WholeCancellation(id) with { CancelsWholeSchedule = false });
        var snapshot = store.Snapshot().Items;
        var review = Assert.Single(snapshot, item => item.Status == AcademicItemStatus.Review);
        Assert.Single(Assert.Single(snapshot, item => item.Id == id).GetCalendarItems());

        store.Approve(review.Id);

        var retained = Assert.Single(Open().Snapshot().Items, item => item.Id == id);
        Assert.Equal(Activity.Date, Assert.Single(retained.GetCalendarItems()).Value.Date);
    }

    [Fact]
    public void CancellingOneSelectedSessionKeepsOtherSessionAndSignupDeadlineOnCalendar()
    {
        var store = Open();
        store.Enable([Group], Start);
        var announcement = Source("registration", 1);
        var first = new AcademicRegistrationSession(new(2026, 11, 23), new(9, 0), null, null, null,
            new(announcement, "城市鸟类记录上午场11月23日09:00开始。")) { Title = "上午场" };
        var second = first with { Title = "下午场", Time = new(15, 0),
            Evidence = new(announcement, "城市鸟类记录下午场11月23日15:00开始。") };
        var third = first with { Title = "晚场", Time = new(19, 0),
            Evidence = new(announcement, "城市鸟类记录晚场11月23日19:00开始。") };
        var signup = new AcademicCandidate("报名城市鸟类记录", AcademicItemKind.Task, "报名城市鸟类记录请在11月20日17:00前提交。",
            Date: new(2026, 11, 20), Time: new(17, 0), DateRole: AcademicDateRole.Deadline)
            { Registration = new("城市鸟类记录") { Sessions = [first, second, third] } };
        ApplyOfficial(store, announcement, signup);
        var id = Original(store).Id;
        store.SetParticipation(id, true);
        store.SetRegistrationSession(id, first, true);
        store.SetRegistrationSession(id, second, true);
        var chosen = Original(store);
        var calendar = chosen.GetCalendarItems().ToArray();
        Assert.Equal(3, calendar.Length);
        var firstId = chosen.RegistrationSessionId(first);
        var cancellation = new AcademicCandidate("取消上午场", AcademicItemKind.Event, "城市鸟类记录上午场取消，下午场照常。",
            Change: AcademicChange.Cancel) { SameSavedItemId = id, CancelledRegistrationSessionIds = [firstId] };
        ApplyOfficial(store, Source("unselected-cancel", 2), cancellation with
        {
            Title = "取消晚场", Evidence = "城市鸟类记录晚场取消。", CancelledRegistrationSessionIds = [chosen.RegistrationSessionId(third)]
        });
        Assert.Empty(Original(store).CalendarCancellations ?? []);
        Assert.Equal(calendar.Select(item => item.Id), Original(store).GetCalendarItems().Select(item => item.Id));
        ApplyOfficial(store, Source("session-cancel", 3), cancellation);

        var reminder = Assert.Single(Original(store).CalendarCancellations ?? []);
        Assert.Equal(firstId, reminder.SessionId);
        store.AcknowledgeCalendarCancellation(id, reminder.Key);
        Assert.Equal(calendar.Select(item => item.Id), Original(store).GetCalendarItems().Select(item => item.Id));
        store.RemoveCancelledCalendarItem(id, reminder.Key);
        store = Open();
        ApplyOfficial(store, Source("session-cancel-repeated", 4), cancellation);
        var retained = Original(store);
        Assert.Equal(AcademicParticipationDecision.Participating, retained.Participation);
        Assert.True(retained.IsRegistrationSessionSelected(second));
        Assert.Equal(3, retained.GetRegistrationSessions().Count);
        var expected = calendar.Where(row => row.Value.Time != first.Time).Select(row => row.Id);
        Assert.Equal(expected, retained.GetCalendarItems().Select(row => row.Id));
        Assert.True(Assert.Single(retained.CalendarCancellations ?? []).Removed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SingleSessionRegistrationThatUsesTheParentCalendarIdCanBeRemoved(bool manuallyPlaced)
    {
        var store = Open();
        store.Enable([Group], Start);
        var source = Source("single-registration", 1);
        ApplyOfficial(store, source, Activity with
        {
            Registration = new(Activity.Title), ScheduleEvidence = new(source, Activity.Evidence), DateRole = AcademicDateRole.Start
        });
        var id = Original(store).Id;
        if (manuallyPlaced)
        {
            store.SetItemDisposition(id, AcademicItemDisposition.Held);
            store.PlaceHeldItem(id, Activity.Date!.Value, new TimeOnly(18, 0));
        }
        store.SetParticipation(id, true);
        var sourceSession = Assert.Single(Original(store).GetRegistrationSessions());
        store.SetRegistrationSession(id, sourceSession, true);
        var chosen = Original(store);
        var row = Assert.Single(chosen.GetCalendarItems());
        Assert.Equal(id, row.Id);
        var sessionId = chosen.RegistrationSessionId(sourceSession);
        ApplyOfficial(store, Source("single-session-cancel", 2), WholeCancellation(id) with
        {
            CancelsWholeSchedule = false, CancelledRegistrationSessionIds = [sessionId]
        });
        var reminder = Assert.Single(Original(store).CalendarCancellations ?? []);
        store.AcknowledgeCalendarCancellation(id, reminder.Key);
        Assert.Equal(row.Value.Time, Assert.Single(Original(store).GetCalendarItems()).Value.Time);
        store.RemoveCancelledCalendarItem(id, reminder.Key);
        var retained = Original(Open());
        Assert.Equal(AcademicParticipationDecision.Participating, retained.Participation);
        Assert.Equal(sourceSession.Date, Assert.Single(retained.GetRegistrationSessions()).Date);
        Assert.Empty(retained.GetCalendarItems());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OrdinaryGroupCancellationRequiresOriginalPublisher(bool originalPublisher)
    {
        var store = Open();
        store.Enable([Group], Start);
        store.SetCommunityScope([OtherGroup], Start);
        var original = Source("community-original", 1, OtherGroup) with { IsCommunity = true };
        ApplyCommunity(store, original, Activity);
        var id = Original(store).Id;
        store.SetItemDisposition(id, AcademicItemDisposition.Held);
        var notice = Source("community-cancel", 2, OtherGroup) with
        {
            IsCommunity = true, PublisherKey = originalPublisher ? original.PublisherKey : new string('B', 64)
        };
        ApplyCommunity(store, notice, WholeCancellation(id) with { TargetItemId = null, SameSavedItemId = id });
        var saved = Assert.Single(Open().Snapshot().Items, item => item.Id == id);
        Assert.Single(saved.GetCalendarItems());
        if (originalPublisher)
            Assert.Equal(notice, Assert.Single(saved.CalendarCancellations ?? []).Citation.Source);
        else
            Assert.Empty(saved.CalendarCancellations ?? []);
    }

    [Fact]
    public void AStaleCancellationButtonCannotRemoveTheUsersNewCalendarPlacement()
    {
        var store = Open();
        store.Enable([Group], Start);
        ApplyOfficial(store, Source("original", 1), Activity);
        var id = Original(store).Id;
        store.SetItemDisposition(id, AcademicItemDisposition.Held);
        ApplyOfficial(store, Source("cancel", 2), WholeCancellation(id));
        var reminder = Assert.Single(Original(store).CalendarCancellations ?? []);
        var newDate = new DateOnly(2026, 11, 24);
        var newTime = new TimeOnly(17, 0);
        store.PlaceHeldItem(id, newDate, newTime);

        Assert.Throws<InvalidOperationException>(() => store.RemoveCancelledCalendarItem(id, reminder.Key));
        var slot = Assert.Single(Original(Open()).GetCalendarItems());
        Assert.Equal(newDate, slot.Value.Date);
        Assert.Equal(newTime, slot.Value.Time);
    }

    [Fact]
    public void HiddenCancellationCitationCannotOfferOrExecuteCalendarRemoval()
    {
        var store = Open();
        store.Enable([Group, OtherGroup], Start);
        ApplyOfficial(store, Source("original", 1), Activity);
        var id = Original(store).Id;
        store.SetItemDisposition(id, AcademicItemDisposition.Held);
        ApplyOfficial(store, Source("cancel-other", 2, OtherGroup),
            WholeCancellation(id) with { TargetItemId = null, SameSavedItemId = id });
        var reminder = Assert.Single(Original(store).CalendarCancellations ?? []);
        var visible = new HashSet<string> { Group };
        var scoped = Assert.Single(store.Snapshot(availableGroupIds: visible).Items);
        Assert.Empty(scoped.CalendarCancellations ?? []);
        Assert.Throws<InvalidOperationException>(() => store.RemoveCancelledCalendarItem(id, reminder.Key, visible));
        Assert.Throws<InvalidOperationException>(() => store.AcknowledgeCalendarCancellation(id, reminder.Key, visible));
        store = Open();
        var retained = Original(store);
        Assert.True(Assert.Single(retained.CalendarCancellations ?? []).ReminderPending);
        Assert.Single(retained.GetCalendarItems());
        store.RemoveCancelledCalendarItem(id, reminder.Key, new HashSet<string> { Group, OtherGroup });
        var hiddenAfterRemoval = Assert.Single(Open().Snapshot(availableGroupIds: visible).Items);
        Assert.Empty(hiddenAfterRemoval.CalendarCancellations ?? []);
        Assert.Empty(hiddenAfterRemoval.GetCalendarItems());
    }

    private static AcademicCandidate WholeCancellation(string id) =>
        new(Activity.Title, AcademicItemKind.Event, "城市夜间观测取消。", Change: AcademicChange.Cancel)
            { TargetItemId = id, CancelsWholeSchedule = true };

    private static AcademicItem Original(AcademicWorkflowStore store) => Assert.Single(store.Snapshot().Items);

    private static AcademicSource Source(string id, int minute, string group = Group) =>
        new(id, group, "测试群", Start.AddMinutes(minute)) { PublisherKey = new string('A', 64) };

    private static void ApplyOfficial(AcademicWorkflowStore store, AcademicSource source, AcademicCandidate candidate)
    {
        Assert.True(store.Enqueue(source));
        ApplyNextOfficial(store, source.SentAtUtc, candidate);
    }

    private static void ApplyNextOfficial(AcademicWorkflowStore store, DateTimeOffset now, AcademicCandidate candidate)
    {
        var job = Assert.Single(store.GetDueJobs(now, 1));
        var captured = store.GetModelContextItems(job, new HashSet<string>(), 12);
        var context = new Dictionary<string, IReadOnlyList<AcademicItem>> { [job.Source.MessageId] = captured };
        Assert.Single(store.ApplyBatch([(job, [candidate])], now, context));
    }

    private static void ApplyCommunity(AcademicWorkflowStore store, AcademicSource source, AcademicCandidate candidate)
    {
        var state = store.Snapshot();
        Assert.True(store.TryApplyCommunityBatch(state.CommunityAuthorizationVersion, state.CommunityThroughUtc!.Value,
            source.SentAtUtc.AddSeconds(1), [(source, [candidate])], [new AcademicNotice(source, candidate.Evidence)]));
    }

    private AcademicWorkflowStore Open()
    {
        _archive?.Dispose();
        _archive = EncryptedMessageArchive.OpenForTests(_path, _key);
        _archive.BindAccount("10001");
        return new(_archive, "10001");
    }

    public void Dispose()
    {
        _archive?.Dispose();
        CryptographicOperations.ZeroMemory(_key);
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(_path + suffix);
    }
}
