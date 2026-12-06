using System.Collections.Immutable;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicWorkflowStoreTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 8, 4, 0, 0, TimeSpan.Zero);
    private const string Group = "10002";
    private const string OtherGroup = "10003";

    [Fact]
    public void SavedComparisonCanCrossAuthorizedGroupsButNeverIncludesHiddenGroups()
    {
        const string hidden = "10004";
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group, OtherGroup, hidden], Start);
        Process(store, "visible-comparison", Start.AddMinutes(1), Assignment("校园古籍工作坊报名") with
        {
            Date = new(2026, 11, 14), Time = new(16, 30), DateRole = AcademicDateRole.Deadline, Audience = "本科生"
        }, OtherGroup);
        Process(store, "hidden-comparison", Start.AddMinutes(2), Assignment("校园古籍工作坊隐藏场次") with
        {
            Date = new(2026, 11, 15), Time = new(11, 0), DateRole = AcademicDateRole.Deadline, Audience = "校友"
        }, hidden);
        var rows = new List<AcademicNotice>
        {
            new(Source("new-notice", Start.AddMinutes(3)), "校园古籍工作坊请按通知参加。")
        };

        store.AttachSavedItemComparisons(rows, new HashSet<string> { Group, OtherGroup });
        var item = Assert.Single(Assert.Single(rows).SavedItemsForComparison);
        Assert.Equal("校园古籍工作坊报名", item.Title);
        Assert.Null(item.Audience);
        Assert.Equal(AcademicDateRole.Deadline, item.DateRole);
        Assert.Equal(new TimeOnly(16, 30), item.Time);
        var expanded = Assert.Single(store.ResolveSavedItemDetails(rows[0], [item.WireId ?? item.ItemId!],
            new HashSet<string> { Group, OtherGroup }, out var rejected));
        Assert.Equal(0, rejected);
        Assert.Equal("本科生", expanded.Audience);
        var hiddenId = Assert.Single(store.Snapshot().Items, saved => saved.Value.Title == "校园古籍工作坊隐藏场次").Id;
        Assert.Empty(store.ResolveSavedItemDetails(rows[0], [hiddenId],
            new HashSet<string> { Group, OtherGroup }, out var hiddenRejected));
        Assert.Equal(1, hiddenRejected);

        store.AttachSavedItemComparisons(rows, new HashSet<string> { Group });
        Assert.Empty(Assert.Single(rows).SavedItemsForComparison);
    }

    [Fact]
    public void RegistrationAndSingleSessionDecisionsPersistSeparatelyWithOneInboxItem()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var source = Source("activity-1", Start.AddMinutes(1));
        var registration = OptionalRegistration(source);
        Process(store, source.MessageId, source.SentAtUtc, registration);
        var pending = Assert.Single(store.Snapshot().Items);
        Assert.Equal(AcademicItemDisposition.Pending, pending.GetDisposition());
        Assert.Empty(pending.GetCalendarItems());

        store.SetParticipation(pending.Id, participate: true);
        store.SetParticipation(pending.Id, participate: true);
        store = fixture.Open();
        var held = Assert.Single(store.Snapshot().Items);
        Assert.Equal(AcademicParticipationDecision.Participating, held.Participation);
        Assert.Equal(AcademicItemDisposition.Held, held.GetDisposition());
        Assert.Equal(held.Id, Assert.Single(held.GetCalendarItems()).Id);
        var session = Assert.Single(held.GetRegistrationSessions());
        Assert.False(held.IsRegistrationSessionSelected(session));
        var scope = new QueryScope([Group], Start, Start.AddDays(7));
        var deadlinePrompt = store.BuildQuestionSchedulePrompt(scope, Start, 8192);
        Assert.NotNull(deadlinePrompt);
        Assert.Contains("2026-11-12", deadlinePrompt);
        Assert.DoesNotContain("2026-11-14", deadlinePrompt);

        store.SetRegistrationSession(held.Id, session, true);
        store = fixture.Open();
        held = Assert.Single(store.Snapshot().Items);
        Assert.True(held.IsRegistrationSessionSelected(session));
        var calendar = held.GetCalendarItems().ToArray();
        Assert.Equal(2, calendar.Length);
        Assert.Equal(pending.Id, calendar[0].Id);
        Assert.Equal(AcademicDateRole.Deadline, calendar[0].Value.DateRole);
        Assert.Equal(new DateOnly(2026, 11, 12), calendar[0].Value.Date);
        Assert.Equal(held.Id, calendar[1].RegistrationItemId);
        Assert.Equal(AcademicDateRole.Start, calendar[1].Value.DateRole);
        Assert.Equal(new DateOnly(2026, 11, 14), calendar[1].Value.Date);
        Assert.Equal(new TimeOnly(14, 30), calendar[1].Value.Time);
        Assert.Equal(new TimeOnly(16, 0), calendar[1].Value.EndTime);
        Assert.Equal(registration.Registration!.Session!.Evidence, calendar[1].Value.ScheduleEvidence);

        store.SetCompleted(held.Id, true);
        calendar = Assert.Single(store.Snapshot().Items).GetCalendarItems().ToArray();
        Assert.True(calendar[0].IsCompleted);
        Assert.False(calendar[1].IsCompleted);
        Assert.Empty(store.ReadFeedback());
        var prompt = store.BuildQuestionSchedulePrompt(scope, Start, 8192);
        Assert.NotNull(prompt);
        Assert.Contains("2026-11-12", prompt);
        Assert.Contains("2026-11-14", prompt);
        Assert.Contains("有意报名", prompt);

        store.SetItemDisposition(held.Id, AcademicItemDisposition.Read);
        Assert.Empty(Assert.Single(store.Snapshot().Items).GetCalendarItems());
        store.RestoreReadItem(held.Id);
        Assert.Equal(calendar.Select(item => item.Id), Assert.Single(store.Snapshot().Items).GetCalendarItems().Select(item => item.Id));
    }

    [Theory]
    [InlineData(true, true, true, true)]
    [InlineData(false, true, true, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, false, false)]
    public void SavedWebQuoteRequiresAnAuthorizedReplyChainToItsOriginalCarrier(bool web, bool sameGroup,
        bool hasChain, bool expected)
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group, OtherGroup], Start);
        var cardSource = Source("article-card", Start.AddMinutes(1), sameGroup ? Group : OtherGroup);
        var article = new AcademicLinkedScheduleMaterial("https://example.org/physics", "校园开放日", false);
        var original = OptionalRegistration(cardSource);
        var session = original.Registration!.Session!;
        session = session with { Evidence = session.Evidence with { LinkedMaterial = article } };
        Process(store, "saved-invitation", Start.AddMinutes(2), original with { Registration = new("实验室开放日", session) },
            cardSource.GroupId);
        var reminder = Source("reminder", Start.AddMinutes(5));
        var parent = new AcademicNotice(Source("intermediate", Start.AddMinutes(3)), "入选人员见群通知。", IsExplicitReplyContext: true)
        { ArchiveReplyIds = hasChain ? [cardSource.MessageId] : ["another-unrelated-card"] };
        var ancestor = new AcademicNotice(cardSource, "原网页卡片", IsBackgroundOnlyContext: true)
        { IsReplyAncestorContext = true, LinkedMaterialAnchorId = reminder.MessageId };
        var notices = new List<AcademicNotice> { new(reminder, "请到场。", Context: [parent, ancestor]) { ReadsWebLinks = web } };
        store = fixture.Open();
        store.AttachSavedItemComparisons(notices, new HashSet<string> { Group, OtherGroup });
        if (!expected)
        {
            Assert.Empty(notices[0].AttachedMaterials);
            return;
        }
        var retrieved = Assert.Single(notices[0].AttachedMaterials);
        Assert.Equal(session.Evidence.Quote, retrieved.Text);
        Assert.Equal(cardSource, retrieved.Source);
        Assert.Equal(article, retrieved.LinkedMaterial);
        Assert.True(retrieved.IsExcerpt);
        store.AttachSavedItemComparisons(notices, new HashSet<string> { OtherGroup });
        Assert.Empty(notices[0].AttachedMaterials);
    }

    [Fact]
    public void RegistrationDeclineIsReversibleAndAddsNoBehaviorFeedback()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var source = Source("activity-2", Start.AddMinutes(1));
        Process(store, source.MessageId, source.SentAtUtc, OptionalRegistration(source));
        var id = Assert.Single(store.Snapshot().Items).Id;
        store.SetParticipation(id, participate: false);
        store = fixture.Open();
        var declined = Assert.Single(store.Snapshot().Items);
        Assert.Equal(AcademicParticipationDecision.Declined, declined.Participation);
        Assert.Equal(AcademicItemDisposition.Unrelated, declined.GetDisposition());
        Assert.Empty(declined.GetCalendarItems());
        Assert.Empty(store.ReadFeedback());
        Assert.Null(store.GetLearningBatch(new HashSet<string> { Group }));

        store.SetItemDisposition(id, AcademicItemDisposition.Pending);
        var pending = Assert.Single(store.Snapshot().Items);
        Assert.Null(pending.Participation);
        Assert.Equal(AcademicItemDisposition.Pending, pending.GetDisposition());
        Assert.Empty(store.ReadFeedback());
        Assert.Null(store.GetLearningBatch(new HashSet<string> { Group }));
        store.SetParticipation(id, participate: true);
        Assert.Equal(id, Assert.Single(Assert.Single(store.Snapshot().Items).GetCalendarItems()).Id);
    }

    [Fact]
    public void RegistrationRecheckOffersNewlyVerifiedSessionWithoutAddingItToCalendar()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var source = Source("activity-3", Start.AddMinutes(1));
        var complete = OptionalRegistration(source);
        var incomplete = complete with { Registration = complete.Registration! with { Session = null } };
        Process(store, source.MessageId, source.SentAtUtc, incomplete);
        var id = Assert.Single(store.Snapshot().Items).Id;
        store.SetParticipation(id, participate: true);
        Assert.Single(Assert.Single(store.Snapshot().Items).GetCalendarItems());

        IReadOnlySet<string> groups = new HashSet<string> { Group };
        var batch = store.GetItemRecheckBatch(id, groups, Start.AddMinutes(2))!;
        var result = store.ApplyItemRecheckBatch(batch, [(Assert.Single(batch.Targets), complete)], groups, Start.AddMinutes(2));
        Assert.Equal(1, result!.Updated);
        var verified = Assert.Single(fixture.Open().Snapshot().Items);
        Assert.Equal(id, verified.Id);
        Assert.Equal(AcademicParticipationDecision.Participating, verified.Participation);
        Assert.False(verified.IsRegistrationSessionSelected(Assert.Single(verified.GetRegistrationSessions())));
        Assert.Equal(id, Assert.Single(verified.GetCalendarItems()).Id);
    }

    [Theory]
    [InlineData(AcademicItemDisposition.Pending, AcademicItemDisposition.Unrelated)]
    [InlineData(AcademicItemDisposition.Held, AcademicItemDisposition.Unrelated)]
    [InlineData(AcademicItemDisposition.Unrelated, AcademicItemDisposition.Read)]
    public void LegacyDeclineRestoresTheCorrectFolderWithoutOverridingALaterMove(
        AcademicItemDisposition previous, AcademicItemDisposition expected)
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var source = Source("old-decision", Start.AddMinutes(1));
        Process(store, source.MessageId, source.SentAtUtc, OptionalRegistration(source));
        var (payload, _) = fixture.Archive.ReadAcademicWorkflowState("10001");
        var state = JsonNode.Parse(payload!)!.AsObject();
        var record = Assert.Single(state["Items"]!.AsArray())!.AsObject();
        record["Participation"] = (int)AcademicParticipationDecision.Declined;
        record["Disposition"] = (int)AcademicItemDisposition.Read;
        record["ReadReturnDisposition"] = (int)previous;
        if (previous == AcademicItemDisposition.Held)
            record["CalendarPlacement"] = JsonSerializer.SerializeToNode(new AcademicCalendarPlacement(new(2026, 11, 11), new(19, 30)));
        fixture.Archive.WriteAcademicWorkflowState("10001", payload, state.ToJsonString(), [], []);

        var item = Assert.Single(fixture.Open().Snapshot().Items);
        Assert.Equal(expected, item.GetDisposition());
        Assert.Equal(AcademicParticipationDecision.Declined, item.Participation);
        Assert.Empty(item.GetCalendarItems());
        Assert.Empty(fixture.Open().ReadFeedback());
    }

    [Fact]
    public void LegacyHeldRegistrationCanChooseAfterRecheckAndRetainsManualPlacement()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var source = Source("legacy-held-activity", Start.AddMinutes(1));
        var complete = OptionalRegistration(source);
        Process(store, source.MessageId, source.SentAtUtc, complete with { Registration = null });
        var id = Assert.Single(store.Snapshot().Items).Id;
        var plannedDate = new DateOnly(2026, 11, 11);
        var plannedTime = new TimeOnly(19, 30);
        store.SetItemDisposition(id, AcademicItemDisposition.Held);
        store.PlaceHeldItem(id, plannedDate, plannedTime);

        IReadOnlySet<string> groups = new HashSet<string> { Group };
        var batch = store.GetItemRecheckBatch(id, groups, Start.AddMinutes(2))!;
        Assert.Equal(1, store.ApplyItemRecheckBatch(batch, [(Assert.Single(batch.Targets), complete)], groups, Start.AddMinutes(2))!.Updated);
        var oldPlacement = Assert.Single(Assert.Single(store.Snapshot().Items).GetCalendarItems()).CalendarPlacement;
        Assert.Equal(new AcademicCalendarPlacement(plannedDate, plannedTime), oldPlacement);

        store.SetParticipation(id, participate: false);
        Assert.Empty(Assert.Single(store.Snapshot().Items).GetCalendarItems());
        store = fixture.Open();
        Assert.Equal(AcademicItemDisposition.Unrelated, Assert.Single(store.Snapshot().Items).GetDisposition());
        store.SetItemDisposition(id, AcademicItemDisposition.Pending);
        var restored = Assert.Single(store.Snapshot().Items);
        Assert.Equal(AcademicItemDisposition.Pending, restored.GetDisposition());
        Assert.Empty(restored.GetCalendarItems());
        Assert.Null(restored.Participation);

        store.SetParticipation(id, participate: true);
        Assert.Equal(complete.Date, Assert.Single(Assert.Single(store.Snapshot().Items).GetCalendarItems()).Value.Date);
        store.SetRegistrationSession(id, complete.Registration!.Session!, true);
        var projected = Assert.Single(fixture.Open().Snapshot().Items).GetCalendarItems().ToArray();
        Assert.Equal(2, projected.Length);
        Assert.Equal(complete.Date, projected[0].Value.Date);
        Assert.Equal(complete.Time, projected[0].Value.Time);
        Assert.Equal(complete.Registration!.Session!.Date, projected[1].Value.Date);
    }

    [Fact]
    public void RegistrationRecheckEnrichesDateOnlySessionWithoutDiscardingVerifiedVenue()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var source = Source("activity-date-only", Start.AddMinutes(1));
        var complete = OptionalRegistration(source);
        var registration = complete.Registration!;
        var session = registration.Session!;
        var incomplete = complete with { Registration = registration with { Session = session with
        {
            Time = null, EndTime = null, Evidence = new(source, "开放日时间11月14日，地点工程实验中心。")
        } } };
        Process(store, source.MessageId, source.SentAtUtc, incomplete);
        var id = Assert.Single(store.Snapshot().Items).Id;
        store.SetParticipation(id, participate: true);

        IReadOnlySet<string> groups = new HashSet<string> { Group };
        var batch = store.GetItemRecheckBatch(id, groups, Start.AddMinutes(2))!;
        var newEvidence = new AcademicScheduleEvidence(source, "开放日时间11月14日14:30至16:00。")
        {
            LinkedMaterial = new("https://example.org/agenda", "开放日海报", true)
        };
        var refreshed = complete with { Registration = registration with { Session = session with
        {
            Location = null, Evidence = newEvidence
        } } };
        var result = store.ApplyItemRecheckBatch(batch, [(Assert.Single(batch.Targets), refreshed)], groups, Start.AddMinutes(2));
        Assert.Equal(1, result!.Updated);
        Assert.Equal(0, result.Conflicted);

        var item = Assert.Single(fixture.Open().Snapshot().Items);
        var enriched = item.Value.Registration!.Session!;
        Assert.Equal(session.Time, enriched.Time);
        Assert.Equal(session.EndTime, enriched.EndTime);
        Assert.Equal(session.Location, enriched.Location);
        Assert.Equal(newEvidence, enriched.Evidence);
        Assert.Equal(incomplete.Registration!.Session!.Evidence, Assert.Single(item.PreviousValues!).Value.Registration!.Session!.Evidence);
    }

    [Fact]
    public void ASeparateEventForASessionTheRegistrationAlreadyListsJoinsItInsteadOfDuplicating()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var notice = Source("open-day-signup", Start.AddMinutes(1));
        Process(store, notice.MessageId, notice.SentAtUtc, OptionalRegistration(notice));
        // A later reminder written as the activity itself, for the listed 11-14 14:30 session.
        Process(store, "open-day-reminder", Start.AddMinutes(2), new AcademicCandidate("实验室开放日", AcademicItemKind.Event,
            "实验室开放日11月14日14:30开始。", Date: new(2026, 11, 14), Time: new(14, 30), DateRole: AcademicDateRole.Start));
        var item = Assert.Single(store.Snapshot().Items);
        Assert.Equal(["open-day-reminder", "open-day-signup"], item.Sources.Select(source => source.MessageId).Order());
        // Another day is a different arrangement and stays separate.
        Process(store, "open-day-other", Start.AddMinutes(3), new AcademicCandidate("实验室开放日", AcademicItemKind.Event,
            "实验室开放日11月21日14:30开始。", Date: new(2026, 11, 21), Time: new(14, 30), DateRole: AcademicDateRole.Start));
        Assert.Equal(2, store.Snapshot().Items.Count);
    }

    [Fact]
    public void DistinctRegistrationsWithSameSignupTitleAndDeadlineStaySeparate()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var first = Source("optical-event", Start.AddMinutes(1));
        var second = Source("robot-event", Start.AddMinutes(2));
        var baseItem = OptionalRegistration(first) with { Title = "活动报名" };
        var secondItem = OptionalRegistration(second) with { Title = "活动报名", Registration = new("机器人实验体验") };
        Process(store, first.MessageId, first.SentAtUtc, baseItem);
        Process(store, second.MessageId, second.SentAtUtc, secondItem);
        var items = store.Snapshot().Items;
        Assert.Equal(2, items.Count);
        var selected = Assert.Single(items, item => item.Value.Registration!.ActivityTitle == "机器人实验体验");
        store.SetParticipation(selected.Id, participate: true);
        Assert.Equal(AcademicItemDisposition.Pending, Assert.Single(store.Snapshot().Items, item => item.Id != selected.Id).GetDisposition());

        var duplicate = Source("robot-activity-repost", Start.AddMinutes(3));
        Process(store, duplicate.MessageId, duplicate.SentAtUtc, secondItem with { Title = "开放机器人实验体验报名" });
        var repeated = store.Snapshot().Items;
        Assert.Equal(2, repeated.Count);
        var held = Assert.Single(repeated, item => item.Id == selected.Id);
        Assert.Equal(AcademicParticipationDecision.Participating, held.Participation);
        Assert.Equal(2, held.Sources.Count);
    }

    [Fact]
    public void SeparateSessionChoicesSurviveReorderingAndCanBeRemovedIndividually()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var source = Source("two-session-activity", Start.AddMinutes(1));
        var complete = OptionalRegistration(source);
        var sessions = WorkshopSessions(source);
        var current = complete with { Registration = new(complete.Registration!.ActivityTitle) { Sessions = sessions } };
        Process(store, source.MessageId, source.SentAtUtc, current);
        var item = Assert.Single(store.Snapshot().Items);
        Assert.Empty(item.GetCalendarItems());
        Assert.Throws<InvalidOperationException>(() => store.SetRegistrationSession(item.Id, sessions[0], true));
        store.SetParticipation(item.Id, participate: true);
        Assert.Equal(item.Id, Assert.Single(Assert.Single(store.Snapshot().Items).GetCalendarItems()).Id);

        store.SetRegistrationSession(item.Id, sessions[1], true);
        store.SetRegistrationSession(item.Id, sessions[1], true);
        store = fixture.Open();
        var restored = Assert.Single(store.Snapshot().Items);
        Assert.False(restored.IsRegistrationSessionSelected(sessions[0]));
        Assert.True(restored.IsRegistrationSessionSelected(sessions[1]));
        var chosen = Assert.Single(restored.GetCalendarItems(), card => card.RegistrationItemId == item.Id);
        Assert.Equal(sessions[1].Date, chosen.Value.Date);
        var reordered = restored with { Value = restored.Value with
        {
            Registration = restored.Value.Registration! with { Sessions = sessions.Reverse().ToImmutableArray() }
        } };
        Assert.Equal(chosen.Id, Assert.Single(reordered.GetCalendarItems(), card => card.RegistrationItemId == item.Id).Id);

        store.SetRegistrationSession(item.Id, sessions[0], true);
        restored = Assert.Single(store.Snapshot().Items);
        var cards = restored.GetCalendarItems().ToArray();
        Assert.Equal(3, cards.Length);
        Assert.Equal(3, cards.Select(card => card.Id).Distinct().Count());
        Assert.Equal(new[] { new DateOnly(2026, 11, 12), sessions[0].Date, sessions[1].Date },
            cards.Select(card => card.Value.Date!.Value));
        foreach (var session in sessions)
        {
            var projected = Assert.Single(cards, card => card.Value.Title == session.Title);
            Assert.Equal(item.Id, projected.RegistrationItemId);
            Assert.Equal(session.Location, projected.Value.Location);
            Assert.Equal(session.Evidence, projected.Value.ScheduleEvidence);
        }
        store.SetCompleted(item.Id, true);
        Assert.Equal(2, Assert.Single(store.Snapshot().Items).GetCalendarItems().Count(card => !card.IsCompleted));
        store.SetRegistrationSession(item.Id, sessions[0], false);
        store.SetRegistrationSession(item.Id, sessions[0], false);
        var remaining = Assert.Single(fixture.Open().Snapshot().Items);
        Assert.False(remaining.IsRegistrationSessionSelected(sessions[0]));
        Assert.Equal(new[] { item.Id, chosen.Id }, remaining.GetCalendarItems().Select(card => card.Id));
    }

    [Fact]
    public void RecheckUpgradesLegacySessionWithoutReplacingItsCalendarIdentity()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var source = Source("legacy-session", Start.AddMinutes(1));
        var legacy = OptionalRegistration(source);
        Process(store, source.MessageId, source.SentAtUtc, legacy);
        var id = Assert.Single(store.Snapshot().Items).Id;
        store.SetParticipation(id, participate: true);
        store.SetRegistrationSession(id, legacy.Registration!.Session!, true);
        var priorId = Assert.Single(Assert.Single(store.Snapshot().Items).GetCalendarItems(), card => card.RegistrationItemId == id).Id;

        var refreshed = legacy with { Registration = new(legacy.Registration!.ActivityTitle) { Sessions = WorkshopSessions(source) } };
        IReadOnlySet<string> groups = new HashSet<string> { Group };
        var batch = store.GetItemRecheckBatch(id, groups, Start.AddMinutes(2))!;
        Assert.Equal(1, store.ApplyItemRecheckBatch(batch, [(Assert.Single(batch.Targets), refreshed)], groups, Start.AddMinutes(2))!.Updated);

        var updated = Assert.Single(fixture.Open().Snapshot().Items);
        Assert.Equal(2, updated.Value.Registration!.GetSessions().Count);
        var cards = updated.GetCalendarItems().ToArray();
        Assert.Equal(2, cards.Length);
        Assert.Equal(priorId, Assert.Single(cards, card => card.Value.Title == "观测站参观").Id);
    }

    [Fact]
    public void OldParticipatingRecordWithoutSessionSelectionsShowsOnlyItsDeadline()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var source = Source("legacy-registration-choice", Start.AddMinutes(1));
        Process(store, source.MessageId, source.SentAtUtc, OptionalRegistration(source));
        var item = Assert.Single(store.Snapshot().Items);
        store.SetParticipation(item.Id, participate: true);
        store.SetRegistrationSession(item.Id, Assert.Single(item.GetRegistrationSessions()), true);
        var (payload, _) = fixture.Archive.ReadAcademicWorkflowState("10001");
        var legacy = JsonNode.Parse(payload!)!.AsObject();
        Assert.True(Assert.Single(legacy["Items"]!.AsArray())!.AsObject().Remove("ConfirmedRegistrationSessionIds"));
        fixture.Archive.WriteAcademicWorkflowState("10001", payload, legacy.ToJsonString(), [], []);

        var reopened = Assert.Single(fixture.Open().Snapshot().Items);
        Assert.Equal(AcademicParticipationDecision.Participating, reopened.Participation);
        Assert.False(reopened.IsRegistrationSessionSelected(Assert.Single(reopened.GetRegistrationSessions())));
        Assert.Equal(item.Id, Assert.Single(reopened.GetCalendarItems()).Id);
    }

    [Fact]
    public void DirectRegistrationEventRequiresConfirmationAndKeepsItsExistingCalendarId()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var source = Source("single-lecture", Start.AddMinutes(1));
        var lecture = new AcademicCandidate("可选专题讲座", AcademicItemKind.Event, "可选专题讲座11月14日14:30在报告厅举行。",
            Date: new(2026, 11, 14), Time: new(14, 30), DateRole: AcademicDateRole.Start, Location: "报告厅",
            ScheduleEvidence: new(source, "11月14日14:30在报告厅举行。")) { Registration = new("可选专题讲座") };
        Process(store, source.MessageId, source.SentAtUtc, lecture);
        var id = Assert.Single(store.Snapshot().Items).Id;
        store.SetParticipation(id, participate: true);
        var item = Assert.Single(store.Snapshot().Items);
        Assert.Empty(item.GetCalendarItems());
        var session = Assert.Single(item.GetRegistrationSessions());
        Assert.Equal(lecture.Date, session.Date);
        store.SetRegistrationSession(id, session, true);
        store = fixture.Open();
        var card = Assert.Single(Assert.Single(store.Snapshot().Items).GetCalendarItems());
        Assert.Equal(id, card.Id);
        Assert.Equal(lecture.Time, card.Value.Time);
        Assert.Equal(lecture.ScheduleEvidence, card.Value.ScheduleEvidence);
        store.SetRegistrationSession(id, session, false);
        Assert.Empty(Assert.Single(fixture.Open().Snapshot().Items).GetCalendarItems());
    }

    [Fact]
    public void ReschedulingAConfirmedSessionKeepsItsSelectionSiblingAndRegistrationDeadline()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var publisher = new string('A', 64);
        var source = Source("original-workshop", Start.AddMinutes(1)) with { PublisherKey = publisher };
        var sessions = WorkshopSessions(source);
        var candidate = OptionalRegistration(source) with { Registration = new("实验室开放日") { Sessions = sessions } };
        Process(store, source.MessageId, source.SentAtUtc, candidate, publisher: publisher);
        var id = Assert.Single(store.Snapshot().Items).Id;
        store.SetParticipation(id, participate: true);
        foreach (var session in sessions) store.SetRegistrationSession(id, session, true);

        var change = Source("revised-workshop", Start.AddMinutes(2)) with { PublisherKey = publisher };
        var moved = sessions[0] with { Date = sessions[0].Date.AddDays(1), Evidence = new(change, "观测站参观改在11月15日14:30举行。") };
        Process(store, change.MessageId, change.SentAtUtc, candidate with
        {
            Change = AcademicChange.Update, Evidence = moved.Evidence.Quote,
            Registration = new("实验室开放日") { Sessions = [moved] }
        }, publisher: publisher);
        store = fixture.Open();
        var refreshed = Assert.Single(store.Snapshot().Items);
        Assert.Contains(moved, refreshed.GetRegistrationSessions());
        Assert.True(refreshed.IsRegistrationSessionSelected(moved));
        Assert.True(refreshed.IsRegistrationSessionSelected(sessions[1]));
        Assert.Collection(refreshed.GetCalendarItems().Where(card => card.RegistrationItemId == id).OrderBy(card => card.Value.Date),
            card => Assert.Equal((moved.Date, moved.Time), (card.Value.Date, card.Value.Time)),
            card => Assert.Equal((sessions[1].Date, sessions[1].Time), (card.Value.Date, card.Value.Time)));
        Assert.Equal(candidate.Date, Assert.Single(refreshed.GetCalendarItems(), card => card.Id == id).Value.Date);
        Assert.Throws<InvalidOperationException>(() => store.SetRegistrationSession(id, sessions[0], true));

        var reversal = Source("restored-workshop", Start.AddMinutes(3)) with { PublisherKey = publisher };
        var originalTime = sessions[0] with { Evidence = new(reversal, "观测站参观恢复至11月14日14:30。") };
        Process(store, reversal.MessageId, reversal.SentAtUtc, candidate with
        {
            Change = AcademicChange.Update, Evidence = originalTime.Evidence.Quote,
            Registration = new("实验室开放日") { Sessions = [originalTime] }
        }, publisher: publisher);
        store = fixture.Open();
        var reverted = Assert.Single(store.Snapshot().Items);
        Assert.Contains(originalTime, reverted.GetRegistrationSessions());
        Assert.True(reverted.IsRegistrationSessionSelected(originalTime));
        Assert.True(reverted.IsRegistrationSessionSelected(sessions[1]));
        Assert.Collection(reverted.GetCalendarItems().Where(card => card.RegistrationItemId == id).OrderBy(card => card.Value.Date),
            card => Assert.Equal((originalTime.Date, originalTime.Time), (card.Value.Date, card.Value.Time)),
            card => Assert.Equal((sessions[1].Date, sessions[1].Time), (card.Value.Date, card.Value.Time)));
        Assert.Equal(candidate.Date, Assert.Single(reverted.GetCalendarItems(), card => card.Id == id).Value.Date);
    }

    [Fact]
    public void AddingASecondOccurrenceWithTheSameTitleKeepsOnlyTheOriginalSelection()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var source = Source("repeat-workshop", Start.AddMinutes(1));
        var sessions = WorkshopSessions(source);
        var initial = OptionalRegistration(source) with { Registration = new("实验室开放日") { Sessions = [sessions[0]] } };
        Process(store, source.MessageId, source.SentAtUtc, initial);
        var id = Assert.Single(store.Snapshot().Items).Id;
        store.SetParticipation(id, participate: true);
        store.SetRegistrationSession(id, sessions[0], true);

        var repeat = sessions[1] with { Title = sessions[0].Title };
        var verified = initial with { Registration = initial.Registration! with { Sessions = [repeat, sessions[0]] } };
        IReadOnlySet<string> groups = new HashSet<string> { Group };
        var batch = store.GetItemRecheckBatch(id, groups, Start.AddMinutes(2))!;
        Assert.Equal(1, store.ApplyItemRecheckBatch(batch, [(Assert.Single(batch.Targets), verified)], groups, Start.AddMinutes(2))!.Updated);
        var item = Assert.Single(fixture.Open().Snapshot().Items);
        Assert.Equal(2, item.GetRegistrationSessions().Count);
        Assert.True(item.IsRegistrationSessionSelected(sessions[0]));
        Assert.False(item.IsRegistrationSessionSelected(repeat));
        Assert.Equal(sessions[0].Date, Assert.Single(item.GetCalendarItems(), card => card.RegistrationItemId == id).Value.Date);
    }

    [Theory]
    [InlineData("实验室开放日")]
    [InlineData("潮汐观测")]
    public void RecheckCompletesSessionTitleAndPreservesOnlyTheChosenOccurrence(string oldTitle)
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var source = Source("field-lab-programme", Start.AddMinutes(1));
        var programme = OptionalRegistration(source);
        var proof = new AcademicScheduleEvidence(source,
            "潮汐观测：从取样到绘图。11月14日在工程实验中心开两场，09:00至10:30、14:30至16:00，任选一场。")
        {
            LinkedMaterial = new("https://example.org/lab/programme", "实验室开放日场次安排", true)
        };
        var prior = WorkshopSessions(source)[0] with { Title = oldTitle, Evidence = proof };
        var full = prior with { Title = "潮汐观测：从取样到绘图" };
        var morning = full with { Time = new(9, 0), EndTime = new(10, 30) };
        var sibling = WorkshopSessions(source)[1];
        var initial = programme with { Registration = new("实验室开放日") { Sessions = [prior, sibling] } };
        Process(store, source.MessageId, source.SentAtUtc, initial);
        var id = Assert.Single(store.Snapshot().Items).Id;
        store.SetParticipation(id, participate: true);
        store.SetRegistrationSession(id, prior, true);

        var rechecked = initial with { Registration = new("实验室开放日") { Sessions = [morning, sibling, full] } };
        IReadOnlySet<string> groups = new HashSet<string> { Group };
        var batch = store.GetItemRecheckBatch(id, groups, Start.AddMinutes(2))!;
        Assert.Equal(1, store.ApplyItemRecheckBatch(batch, [(Assert.Single(batch.Targets), rechecked)], groups, Start.AddMinutes(2))!.Updated);

        var item = Assert.Single(fixture.Open().Snapshot().Items);
        var sessions = item.GetRegistrationSessions();
        Assert.Equal(3, sessions.Count);
        Assert.Equal(2, sessions.Count(session => session.Title == full.Title));
        Assert.True(item.IsRegistrationSessionSelected(full));
        Assert.False(item.IsRegistrationSessionSelected(morning));
        Assert.False(item.IsRegistrationSessionSelected(sibling));
        var calendar = Assert.Single(item.GetCalendarItems(), card => card.RegistrationItemId == id);
        Assert.Equal(full.Title, calendar.Value.Title);
        Assert.Equal(full.Time, calendar.Value.Time);
    }

    [Fact]
    public void RecheckRecognizesTheSameSlotWhenBothCaptionsAreDifferentFormsOfTheParentTitle()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var source = Source("returning-lab-programme", Start.AddMinutes(1));
        var sessions = WorkshopSessions(source);
        var prior = sessions[0] with { Title = "实验室开放日" };
        var initial = OptionalRegistration(source) with { Registration = new(prior.Title!) { Sessions = [prior] } };
        Process(store, source.MessageId, source.SentAtUtc, initial);
        var id = Assert.Single(store.Snapshot().Items).Id;
        store.SetParticipation(id, participate: true);
        store.SetRegistrationSession(id, prior, true);

        var reworded = prior with { Title = "第六届实验室开放日" };
        var rechecked = initial with { Registration = new(reworded.Title!) { Sessions = [reworded, sessions[1]] } };
        IReadOnlySet<string> groups = new HashSet<string> { Group };
        var batch = store.GetItemRecheckBatch(id, groups, Start.AddMinutes(2))!;
        Assert.Equal(0, store.ApplyItemRecheckBatch(batch, [(Assert.Single(batch.Targets), rechecked)], groups, Start.AddMinutes(2))!.Conflicted);

        var item = Assert.Single(fixture.Open().Snapshot().Items);
        Assert.Equal(2, item.GetRegistrationSessions().Count);
        Assert.Contains(item.GetRegistrationSessions(), session => session.Title == sessions[1].Title);
        Assert.False(item.IsRegistrationSessionSelected(sessions[1]));
        var chosen = Assert.Single(item.GetCalendarItems(), card => card.RegistrationItemId == id);
        Assert.Equal(prior.Date, chosen.Value.Date);
        Assert.Equal(prior.Time, chosen.Value.Time);
        Assert.Equal(prior.Location, chosen.Value.Location);
    }

    [Theory]
    [InlineData("植物标本制作")]
    [InlineData("实验室开放日")]
    public void RecheckDoesNotTransferASelectionToAnUnrelatedOrAmbiguousTitle(string oldTitle)
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var source = Source("parallel-lab-stations", Start.AddMinutes(1));
        var prior = WorkshopSessions(source)[0] with { Title = oldTitle };
        var initial = OptionalRegistration(source) with { Registration = new("实验室开放日") { Sessions = [prior] } };
        Process(store, source.MessageId, source.SentAtUtc, initial);
        var id = Assert.Single(store.Snapshot().Items).Id;
        store.SetParticipation(id, participate: true);
        store.SetRegistrationSession(id, prior, true);

        var geology = prior with { Title = "矿物鉴定" };
        var optics = prior with { Title = "光谱演示" };
        var rechecked = initial with { Registration = new("实验室开放日") { Sessions = [geology, optics] } };
        IReadOnlySet<string> groups = new HashSet<string> { Group };
        var batch = store.GetItemRecheckBatch(id, groups, Start.AddMinutes(2))!;
        Assert.Equal(1, store.ApplyItemRecheckBatch(batch, [(Assert.Single(batch.Targets), rechecked)], groups, Start.AddMinutes(2))!.Updated);

        var item = Assert.Single(fixture.Open().Snapshot().Items);
        foreach (var session in new[] { geology, optics })
        {
            Assert.Contains(item.GetRegistrationSessions(), actual => actual.Title == session.Title);
            Assert.False(item.IsRegistrationSessionSelected(session));
            Assert.DoesNotContain(item.GetCalendarItems(), card => card.Value.Title == session.Title);
        }
    }

    [Fact]
    public void RecheckCannotReplaceARegistrationWithPreparationFromTheSameNotice()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var source = Source("campus-programme", Start.AddMinutes(1));
        var registration = OptionalRegistration(source);
        Process(store, source.MessageId, source.SentAtUtc, registration);
        var id = Assert.Single(store.Snapshot().Items).Id;
        store.SetParticipation(id, participate: true);
        var chosen = registration.Registration!.Session!;
        store.SetRegistrationSession(id, chosen, true);
        var before = Assert.Single(store.Snapshot().Items);
        var preparation = Assignment("阅读实验安全手册") with
        {
            Evidence = "已报名参观的同学请先阅读实验安全手册。", Details = "入场前完成阅读。",
            SubjectEvidence = new(source, "已报名参观的同学请先阅读实验安全手册。")
        };

        IReadOnlySet<string> groups = new HashSet<string> { Group };
        var batch = store.GetItemRecheckBatch(id, groups, Start.AddMinutes(2))!;
        var result = store.ApplyItemRecheckBatch(batch, [(Assert.Single(batch.Targets), preparation)], groups, Start.AddMinutes(2));

        Assert.Equal(0, result!.Updated);
        var after = Assert.Single(fixture.Open().Snapshot().Items);
        Assert.Equal(before.Value.DisplayTitle ?? before.Value.Title, after.Value.DisplayTitle ?? after.Value.Title);
        Assert.Equal(before.Value.Evidence, after.Value.Evidence);
        Assert.Equal(before.Value.Details, after.Value.Details);
        Assert.Equal(before.Status, after.Status);
        Assert.Equal(AcademicItemDisposition.Held, after.GetDisposition());
        Assert.Equal(AcademicParticipationDecision.Participating, after.Participation);
        Assert.True(after.IsRegistrationSessionSelected(Assert.Single(after.GetRegistrationSessions())));
        Assert.Equal(chosen.Time, Assert.Single(after.GetCalendarItems(), card => card.RegistrationItemId == id).Value.Time);
    }

    [Fact]
    public void RecheckCanRepairAStalePreparationCaptionWithVerifiedRegistrationAndSessionDetails()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var source = Source("archived-programme", Start.AddMinutes(1));
        var registration = OptionalRegistration(source);
        var archived = registration with { DisplayTitle = "阅读实验安全手册", Details = "入场前完成阅读。" };
        Process(store, source.MessageId, source.SentAtUtc, archived);
        var id = Assert.Single(store.Snapshot().Items).Id;
        store.SetParticipation(id, participate: true);
        store.SetRegistrationSession(id, registration.Registration!.Session!, true);
        var corrected = registration with
        {
            DisplayTitle = "报名实验室开放日", SubjectEvidence = new(source, registration.Evidence),
            Registration = new(registration.Registration.ActivityTitle) { Sessions = WorkshopSessions(source) }
        };

        IReadOnlySet<string> groups = new HashSet<string> { Group };
        var batch = store.GetItemRecheckBatch(id, groups, Start.AddMinutes(2))!;
        var result = store.ApplyItemRecheckBatch(batch, [(Assert.Single(batch.Targets), corrected)], groups, Start.AddMinutes(2));

        Assert.Equal(1, result!.Updated);
        var after = Assert.Single(fixture.Open().Snapshot().Items);
        Assert.Equal(corrected.DisplayTitle, after.Value.DisplayTitle ?? after.Value.Title);
        Assert.Equal(corrected.Evidence, after.Value.Evidence);
        Assert.Null(after.Value.Details);
        Assert.Equal(2, after.GetRegistrationSessions().Count);
        Assert.Equal(AcademicItemDisposition.Held, after.GetDisposition());
        var scheduled = Assert.Single(after.GetCalendarItems(), card => card.RegistrationItemId == id);
        Assert.Equal(WorkshopSessions(source)[0].Title, scheduled.Value.Title);
    }

    [Fact]
    public void RecheckUsesTheVerifiedRegistrationSubjectWhenNoSpecificCaptionIsSupplied()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var source = Source("generic-registration-caption", Start.AddMinutes(1));
        var registration = OptionalRegistration(source);
        const string priorDetail = "预先阅读安全手册";
        var sessions = WorkshopSessions(source);
        var archived = registration with
        {
            Title = "报名参加", DisplayTitle = "提前完成预习", Evidence = $"入场前请{priorDetail}。",
            Details = priorDetail, Registration = new(registration.Registration!.ActivityTitle) { Sessions = sessions }
        };
        Process(store, source.MessageId, source.SentAtUtc, archived);
        var id = Assert.Single(store.Snapshot().Items).Id;
        store.SetParticipation(id, participate: true);
        store.SetRegistrationSession(id, sessions[1], true);
        var verified = archived with
        {
            DisplayTitle = null, Details = null, Evidence = registration.Evidence,
            SubjectEvidence = new(source, registration.Evidence)
        };

        IReadOnlySet<string> groups = new HashSet<string> { Group };
        var batch = store.GetItemRecheckBatch(id, groups, Start.AddMinutes(2))!;
        Assert.Equal(1, store.ApplyItemRecheckBatch(batch, [(Assert.Single(batch.Targets), verified)], groups, Start.AddMinutes(2))!.Updated);

        var after = Assert.Single(fixture.Open().Snapshot().Items);
        var caption = after.Value.DisplayTitle ?? after.Value.Title;
        Assert.Contains(registration.Registration.ActivityTitle, caption);
        Assert.Contains("报名", caption);
        Assert.Null(after.Value.Details);
        Assert.Equal(registration.Evidence, after.Value.Evidence);
        Assert.Equal(AcademicParticipationDecision.Participating, after.Participation);
        Assert.Equal(2, after.GetRegistrationSessions().Count);
        Assert.False(after.IsRegistrationSessionSelected(sessions[0]));
        Assert.True(after.IsRegistrationSessionSelected(sessions[1]));
    }

    private static ImmutableArray<AcademicRegistrationSession> WorkshopSessions(AcademicSource source) =>
    [
        OptionalRegistration(source).Registration!.Session! with { Title = "观测站参观" },
        new(new(2026, 11, 20), new(10, 0), new(11, 30), "地质馆", null,
            new(source, "地质标本讲解11月20日10:00至11:30，地点地质馆。")) { Title = "地质标本讲解" }
    ];

    private static AcademicCandidate OptionalRegistration(AcademicSource source) => new("报名实验室开放日", AcademicItemKind.Task,
        "实验室开放日报名11月12日17:00截止。", Date: new(2026, 11, 12), Time: new(17, 0), DateRole: AcademicDateRole.Deadline)
    {
        Registration = new("实验室开放日", new(new(2026, 11, 14), new(14, 30), new(16, 0), "工程实验中心", null,
            new(source, "开放日时间11月14日14:30至16:00，地点工程实验中心。")))
    };

    [Fact]
    public void StandaloneReviewRecordsOnlyCurrentReadItemsAndKeepsTheCalendarAndFoldersUntouched()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group, OtherGroup], Start);
        Process(store, "visible-read", Start.AddMinutes(1), Assignment("查看展览通知"));
        Process(store, "still-pending", Start.AddMinutes(2), Assignment("提交课程作业"));
        Process(store, "hidden-read", Start.AddMinutes(3), Assignment("查看其他群通知"), OtherGroup);
        foreach (var item in store.Snapshot().Items.Where(item => item.Sources.Any(source => source.MessageId.EndsWith("-read"))))
            store.SetItemDisposition(item.Id, AcademicItemDisposition.Read);

        IReadOnlySet<string> scope = new HashSet<string> { Group };
        var snapshot = store.ReadStandaloneReview(scope);
        var selected = Assert.Single(snapshot.Items);
        var revision = AcademicStandaloneReview.Revision(selected);
        Assert.Equal("visible-read", Assert.Single(selected.Sources).MessageId);
        Assert.Null(store.RecordStandaloneReviewChoice(scope, snapshot.Context, selected.Id, new string('0', 64),
            AcademicStandaloneReviewDecision.Ignore, "不适用"));
        Assert.Null(store.RecordStandaloneReviewChoice(new HashSet<string> { OtherGroup }, snapshot.Context, selected.Id, revision,
            AcademicStandaloneReviewDecision.Ignore, "不适用"));

        var ignored = store.RecordStandaloneReviewChoice(scope, snapshot.Context, selected.Id, revision,
            AcademicStandaloneReviewDecision.Ignore, " 仅供浏览 ");
        Assert.NotNull(ignored);
        Assert.True(ignored.LearningEvidence);
        Assert.Equal("仅供浏览", ignored.Reason);
        Assert.Equal(selected.Id, Assert.Single(store.GetLearningBatch(scope)!.Records).FeedbackItemId);
        Assert.Empty(store.ReadActiveRelevanceRules(scope));

        store = fixture.Open();
        var reopened = store.ReadStandaloneReview(scope);
        Assert.Equal(snapshot.Context, reopened.Context);
        Assert.Equal(ignored, AcademicStandaloneReview.CurrentLabel(Assert.Single(reopened.Items), revision));
        Assert.Equal(ignored, store.RecordStandaloneReviewChoice(scope, reopened.Context, selected.Id, revision,
            AcademicStandaloneReviewDecision.Ignore, "仅供浏览"));
        var held = store.RecordStandaloneReviewChoice(scope, reopened.Context, selected.Id, revision,
            AcademicStandaloneReviewDecision.Hold, null);
        Assert.NotNull(held);
        Assert.True(held.LearningEvidence);
        Assert.Null(store.GetLearningBatch(scope));

        store = fixture.Open();
        var final = Assert.Single(store.ReadStandaloneReview(scope).Items);
        Assert.Equal(held, AcademicStandaloneReview.CurrentLabel(final, revision));
        Assert.Equal(AcademicItemDisposition.Read, final.GetDisposition());
        Assert.Equal(selected.CalendarPlacement, final.CalendarPlacement);
        Assert.Equal(selected.Value, final.Value);
        Assert.Empty(store.ReadFeedback());

        store.ClearLearnedMemory();
        var cleared = Assert.Single(fixture.Open().ReadStandaloneReview(scope).Items);
        Assert.Null(AcademicStandaloneReview.CurrentLabel(cleared, revision));
        Assert.Equal(AcademicItemDisposition.Read, cleared.GetDisposition());
    }

    [Fact]
    public void StandaloneReviewReplayRequeuesOnlyItsSavedIgnoreEvidenceAndPreservesProposalAndProgress()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        store.SaveLearningAutoApply(false);
        Process(store, "exhibit-a", Start.AddMinutes(1), Assignment("查看图书展公告"));
        Process(store, "exhibit-b", Start.AddMinutes(2), Assignment("查看摄影展公告"));
        Process(store, "class-work", Start.AddMinutes(3), Assignment("准备小组课程作业"));
        IReadOnlySet<string> scope = new HashSet<string> { Group };
        foreach (var item in store.Snapshot().Items) store.SetItemDisposition(item.Id, AcademicItemDisposition.Read);
        var review = store.ReadStandaloneReview(scope);
        foreach (var item in review.Items)
            Assert.NotNull(store.RecordStandaloneReviewChoice(scope, review.Context, item.Id, AcademicStandaloneReview.Revision(item),
                item.Sources[0].MessageId == "class-work" ? AcademicStandaloneReviewDecision.Hold : AcademicStandaloneReviewDecision.Ignore, null));

        var oldBatch = store.GetLearningBatch(scope)!;
        Assert.Equal(2, oldBatch.Records.Count);
        var proposal = new AcademicLearnedMemory("exhibit-rule", "展览公告", "仅供浏览的展览公告可归入与我无关。", "relevance_rule",
            oldBatch.Records.Select(record => new AcademicLearningCitation(record.Id, "用户操作")).ToArray(), [Group], Start.AddDays(2));
        Assert.True(store.TryApplyLearning(oldBatch, [proposal], Start.AddDays(2)));
        Assert.Null(store.GetLearningBatch(scope));
        Assert.Throws<AcademicStandaloneRelearnException>(() => store.RequeueStandaloneReviewLearning(scope, review.Context));
        store.SaveLearningSettings(oldBatch.Settings with { ModelId = "gpt-6-astra", ReasoningEffort = "xhigh" });

        Assert.Null(store.RequeueStandaloneReviewLearning(scope, new string('0', 64)));
        var replay = store.RequeueStandaloneReviewLearning(scope, review.Context)!;
        Assert.Equal(2, replay.EligibleCount);
        Assert.Equal(2, replay.RequeuedCount);
        Assert.Equal(2, replay.PendingCount);
        Assert.False(replay.AlreadyRequested);
        store = fixture.Open();
        Assert.True(store.ReadLearningSnapshot(scope).HasPendingStandaloneReplay);
        Assert.Equal(proposal.Id, Assert.Single(store.ReadLearningSnapshot(scope).PendingProposals).Id);
        Assert.True(store.RequeueStandaloneReviewLearning(scope, review.Context)!.AlreadyRequested);

        var newBatch = store.GetLearningBatch(scope)!;
        Assert.Equal("xhigh", newBatch.Settings.ReasoningEffort);
        Assert.Equal(oldBatch.Records.Select(record => record.Id), newBatch.Records.Select(record => record.Id));
        Assert.True(store.TryApplyLearning(newBatch, [], Start.AddDays(3)));
        store = fixture.Open();
        Assert.False(store.ReadLearningSnapshot(scope).HasPendingStandaloneReplay);
        var duplicate = store.RequeueStandaloneReviewLearning(scope, review.Context)!;
        Assert.True(duplicate.AlreadyRequested);
        Assert.Equal(replay.RequestedAtUtc, duplicate.RequestedAtUtc);
        Assert.Equal(0, duplicate.PendingCount);
        Assert.Equal(proposal.Id, Assert.Single(store.ReadLearningSnapshot(scope).PendingProposals).Id);
        Assert.Null(store.GetLearningBatch(scope));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StandaloneJointLearningConsolidatesOnlyThePriorDraftWave(bool synthesisAddsRule)
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group, OtherGroup], Start);
        store.SaveLearningAutoApply(false);
        IReadOnlySet<string> scope = new HashSet<string> { Group, OtherGroup };
        for (var index = 0; index < 14; index++)
            Process(store, "exhibit-" + index, Start.AddMinutes(index + 1), Assignment("查看展览通知 " + index));
        var common = Assignment("等待读书活动通知") with { Course = "校园阅读" };
        Process(store, "multi-a", Start.AddMinutes(20), common);
        Process(store, "multi-b", Start.AddMinutes(21), common, OtherGroup);
        foreach (var item in store.Snapshot().Items) store.SetItemDisposition(item.Id, AcademicItemDisposition.Read);
        var review = store.ReadStandaloneReview(scope);
        foreach (var item in review.Items)
        {
            var selected = item.Sources.Count == 2 ? AcademicStandaloneReviewDecision.Hold : AcademicStandaloneReviewDecision.Ignore;
            Assert.NotNull(store.RecordStandaloneReviewChoice(scope, review.Context, item.Id, AcademicStandaloneReview.Revision(item),
                selected, null));
        }

        var first = store.GetLearningBatch(scope)!;
        Assert.Equal(12, first.Records.Count);
        var citations = first.Records.Take(2).Select(record => new AcademicLearningCitation(record.Id, "用户操作")).ToArray();
        var confirmed = new AcademicLearnedMemory("confirmed-previous", "图书展", "仅浏览的图书展转发可归入与我无关。", "relevance_rule",
            citations, [Group], Start.AddDays(1));
        var oldDraft = confirmed with { Id = "sequential-draft", Topic = "展览转发", Summary = "不需响应的展览转发可归入与我无关。" };
        var reportedSingle = oldDraft with { Citations = [citations[0]], IsJointReviewRule = true };
        Assert.Throws<ArgumentException>(() => store.TryApplyLearning(first, [reportedSingle], Start.AddDays(1)));
        Assert.True(store.TryApplyLearning(first, [confirmed, oldDraft], Start.AddDays(1)));
        Assert.True(store.ResolveLearningProposal(confirmed.Id, approve: true, scope));
        store.SaveLearningSettings(first.Settings with { Enabled = false, ModelId = "gpt-6-astra", ReasoningEffort = "xhigh" });
        Assert.Null(store.GetLearningBatch(scope));

        var request = store.QueueStandaloneJointLearning(scope, review.Context)!;
        Assert.Equal(14, request.PendingCount);
        Assert.Equal(1, request.ComparisonCount);
        Assert.False(request.AlreadyRequested);
        store = fixture.Open();
        var before = store.ReadLearningSnapshot(scope);
        Assert.True(before.Settings.Enabled);
        Assert.True(before.HasPendingStandaloneReplay);
        Assert.Equal(oldDraft.Id, Assert.Single(before.PendingProposals).Id);

        var joint = store.GetLearningBatch(scope)!;
        Assert.True(joint.IsStandaloneReviewCorpus);
        Assert.Equal(14, joint.Records.Count);
        Assert.Equal(oldDraft.Id, Assert.Single(joint.ExistingPendingProposals).Id);
        Assert.Equal(confirmed.Id, Assert.Single(joint.ExistingMemory).Id);
        var comparison = Assert.Single(joint.PriorFeedback);
        Assert.True(comparison.IsStandaloneComparison);
        Assert.Equal(new[] { Group, OtherGroup }, comparison.Sources.Select(source => source.GroupId).Order(StringComparer.Ordinal));
        Assert.False(store.TryApplyLearning(joint with { Records = joint.Records.Take(12).ToArray() }, [], Start.AddDays(2), scope));
        Assert.Equal(oldDraft.Id, Assert.Single(store.ReadLearningSnapshot(scope).PendingProposals).Id);

        var newDraft = oldDraft with
        {
            Id = "joint-draft", Topic = "展览简介", Summary = "仅供浏览的展览简介可归入与我无关。", Citations = [citations[0]]
        };
        Assert.Throws<ArgumentException>(() => store.TryApplyLearning(joint,
            [newDraft with { Citations = [new(comparison.Id, "用户审阅标签")] }], Start.AddDays(2), scope));
        var duplicateDraft = oldDraft with { Id = "duplicate-draft" };
        var olderWaveDraft = newDraft with { Id = "another-joint-draft", Topic = "社团展览", Summary = "社团展览的纯宣传可放入与我无关。" };
        Assert.True(store.TryApplyLearning(joint, [newDraft, duplicateDraft, olderWaveDraft], Start.AddDays(2), scope));
        store = fixture.Open();
        var after = store.ReadLearningSnapshot(scope);
        Assert.Equal(3, after.PendingProposals.Count);
        Assert.Contains(after.PendingProposals, rule => rule.Id == oldDraft.Id);
        var pending = Assert.Single(after.PendingProposals, rule => rule.Id == newDraft.Id);
        Assert.True(pending.IsJointReviewRule);
        Assert.Equal(confirmed.Id, Assert.Single(after.Memories).Id);
        Assert.False(after.HasPendingStandaloneReplay);
        Assert.Null(store.GetLearningBatch(scope));
        var completed = store.QueueStandaloneJointLearning(scope, review.Context)!;
        Assert.True(completed.AlreadyRequested);
        Assert.NotNull(completed.CompletedAtUtc);
        Assert.Equal(0, completed.PendingCount);

        Assert.True(store.ResolveLearningProposal(newDraft.Id, approve: true, scope));
        const string account = "10001";
        var (payload, _) = fixture.Archive.ReadAcademicWorkflowState(account);
        var legacy = JsonNode.Parse(payload!)!.AsObject();
        legacy["Learning"]!["StandaloneJointReplay"]!["JointPromptVersion"] = 2;
        fixture.Archive.WriteAcademicWorkflowState(account, payload, legacy.ToJsonString(), [], []);
        store = fixture.Open();
        Assert.Contains(store.ReadActiveRelevanceRules(scope).Values, rule => rule.Id == newDraft.Id && rule.IsJointReviewRule);
        var revised = store.QueueStandaloneJointLearning(scope, review.Context)!;
        Assert.False(revised.AlreadyRequested);
        Assert.Null(revised.CompletedAtUtc);
        Assert.Equal(14, revised.PendingCount);
        Assert.True(store.QueueStandaloneJointLearning(scope, review.Context)!.AlreadyRequested);
        Assert.Equal(2, store.ReadActiveRelevanceRules(scope).Count);

        store = fixture.Open();
        Assert.Equal(2, store.ReadLearningSnapshot(scope).PendingProposals.Count);
        var synthesis = store.GetLearningBatch(scope)!;
        Assert.Equal(oldDraft.Id, Assert.Single(synthesis.ExistingPendingProposals).Id);
        Assert.Equal(2, synthesis.ExistingMemory.Count);
        var consolidated = newDraft with
        {
            Id = "consolidated-rule", Topic = "活动宣传",
            Summary = "同群纯宣传且无已报名义务的外部活动转发可归入与我无关。"
        };
        AcademicLearnedMemory[] response = synthesisAddsRule ? [consolidated] : [duplicateDraft];
        Assert.True(store.TryApplyLearning(synthesis, response, Start.AddDays(3), scope));
        store = fixture.Open();
        var remaining = store.ReadLearningSnapshot(scope);
        Assert.Equal(2, remaining.Memories.Count);
        Assert.Contains(remaining.PendingProposals, rule => rule.Id == oldDraft.Id);
        Assert.Contains(remaining.PendingProposals, rule => rule.Id == (synthesisAddsRule ? consolidated.Id : olderWaveDraft.Id));
        Assert.DoesNotContain(remaining.PendingProposals, rule => rule.Id == (synthesisAddsRule ? olderWaveDraft.Id : consolidated.Id));
        Assert.Equal(2, remaining.PendingProposals.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NewExtractedItemsStartInAQueueAndReadRestoresTheirOriginalQueue(bool autoUnrelated)
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var notice = new AcademicCandidate("校内展览", AcademicItemKind.Event, "本活动仅面向志愿组。周三 15:00 开始展览",
            Date: new(2026, 11, 11), Time: new(15, 0), Audience: "志愿组");
        // The model, not the profile, marks a notice that is not addressed to the user.
        Process(store, "exhibition", Start.AddDays(1), autoUnrelated
            ? notice.RequireReview("需要核对活动对象。") with { ModelUnrelated = new("本活动仅面向志愿组", "通知仅面向志愿组。") }
            : notice);
        var snapshot = store.Snapshot();
        var item = Assert.Single(snapshot.Items);
        var sourceFolder = autoUnrelated ? AcademicItemDisposition.Unrelated : AcademicItemDisposition.Pending;
        var profile = new AcademicProfile(null, null, null, null, null, []);
        var unrelatedReason = AcademicNoticeRelevance.Classify(snapshot, profile, new HashSet<string>()).GetValueOrDefault(item.Id);

        Assert.Null(item.Disposition);
        Assert.Equal(autoUnrelated, unrelatedReason is not null);
        Assert.Equal(sourceFolder, item.GetDisposition(unrelatedReason is not null));
        Assert.Null(item.GetCalendarItem());
        Assert.Throws<InvalidOperationException>(() => store.PlaceHeldItem(item.Id, notice.Date!.Value, notice.Time));
        store.SetItemDisposition(item.Id, AcademicItemDisposition.Read, unrelatedReason);
        Process(store, "exhibition-reminder", Start.AddDays(2), notice);

        store = fixture.Open();
        var read = Assert.Single(store.Snapshot().Items);
        Assert.Equal(item.Id, read.Id);
        Assert.Contains(read.Sources, source => source.MessageId == "exhibition-reminder");
        Assert.Equal(AcademicItemDisposition.Read, read.GetDisposition(autoUnrelated));
        Assert.Equal(sourceFolder, read.ReadReturnDisposition);
        store.RestoreReadItem(item.Id);

        store = fixture.Open();
        var restored = Assert.Single(store.Snapshot().Items);
        Assert.Equal(sourceFolder, restored.GetDisposition(autoUnrelated));
        Assert.Null(restored.ReadReturnDisposition);
        Assert.Null(restored.GetCalendarItem());

        store.SetItemDisposition(item.Id, AcademicItemDisposition.Held, unrelatedReason);
        var held = Assert.Single(store.Snapshot().Items);
        Assert.Equal(AcademicItemDisposition.Held, held.GetDisposition(autoUnrelated));
        Assert.Equal((notice.Date, notice.Time), (held.GetCalendarItem()!.Value.Date, held.GetCalendarItem()!.Value.Time));
        Assert.Empty(store.ReadFeedback());
        Assert.Null(store.GetLearningBatch());
    }

    [Fact]
    public void RestoringALegacyReadItemUsesItsOriginalCalendarTime()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        const string quote = "周三 15:00 至 16:30 在展厅开始校内展览。";
        var sent = Start.AddDays(1);
        var source = Source("legacy-gallery", sent);
        var notice = new AcademicCandidate("校内展览", AcademicItemKind.Event, quote,
            Date: new(2026, 11, 11), Time: new(15, 0), EndTime: new(16, 30), ScheduleEvidence: new(source, quote));
        Process(store, source.MessageId, sent, notice);
        var id = Assert.Single(store.Snapshot().Items).Id;
        store.Dismiss(id);
        store = fixture.Open();
        Assert.Null(Assert.Single(store.Snapshot().Items).ReadReturnDisposition);

        store.RestoreReadItem(id);
        store = fixture.Open();
        var restored = Assert.Single(store.Snapshot().Items);
        Assert.Equal(AcademicItemDisposition.Held, restored.GetDisposition());
        var calendar = Assert.IsType<AcademicItem>(restored.GetCalendarItem());
        Assert.Equal(notice.Date, calendar.Value.Date);
        Assert.Equal(notice.Time, calendar.Value.Time);
        Assert.Equal(notice.EndTime, calendar.Value.EndTime);
        Assert.Equal(notice.ScheduleEvidence, calendar.Value.ScheduleEvidence);
    }

    [Fact]
    public void HeldItemsFollowTheirSourceScheduleUntilManuallyPlacedAndPreserveTheOverrideThroughReadAndRestore()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var sent = Start.AddDays(1);
        var source = Source("exhibition", sent);
        var notice = new AcademicCandidate("校内公开展览", AcademicItemKind.Event, "周三 15:00 至 16:30 在展厅",
            Date: new(2026, 11, 11), Time: new(15, 0), EndTime: new(16, 30),
            ScheduleEvidence: new(source, "周三 15:00 至 16:30 在展厅"));
        Process(store, source.MessageId, sent, notice);
        var item = Assert.Single(store.Snapshot().Items);

        store.SetItemDisposition(item.Id, AcademicItemDisposition.Held);
        store = fixture.Open();
        var held = Assert.Single(store.Snapshot().Items);
        Assert.Equal(AcademicItemDisposition.Held, held.GetDisposition());
        Assert.Null(held.CalendarPlacement);
        Assert.Equal(held.Value, Assert.IsType<AcademicItem>(held.GetCalendarItem()).Value);

        var placedDate = new DateOnly(2026, 11, 13);
        var placedTime = new TimeOnly(10, 15);
        store.PlaceHeldItem(item.Id, placedDate, placedTime);
        var placed = Assert.Single(store.Snapshot().Items);
        Assert.Equal(new AcademicCalendarPlacement(placedDate, placedTime), placed.CalendarPlacement);
        var calendarItem = Assert.IsType<AcademicItem>(placed.GetCalendarItem());
        Assert.Equal(placedDate, calendarItem.Value.Date);
        Assert.Equal(placedTime, calendarItem.Value.Time);
        Assert.Equal(new TimeOnly(11, 45), calendarItem.Value.EndTime);

        store.SetItemDisposition(item.Id, AcademicItemDisposition.Read);
        store = fixture.Open();
        var read = Assert.Single(store.Snapshot().Items);
        Assert.Null(read.GetCalendarItem());
        Assert.Equal(AcademicItemDisposition.Held, read.ReadReturnDisposition);
        store.RestoreReadItem(item.Id);

        store = fixture.Open();
        var restored = Assert.Single(store.Snapshot().Items);
        Assert.Equal(AcademicItemDisposition.Held, restored.GetDisposition());
        Assert.Equal(placed.CalendarPlacement, restored.CalendarPlacement);
        Assert.Equal(item.Value, restored.Value);
        Assert.Equal(source, Assert.Single(restored.Sources));
        Assert.Equal(item.Value.ScheduleEvidence, restored.Value.ScheduleEvidence);
        Assert.Equal(placedTime, restored.GetCalendarItem()!.Value.Time);

        store.PlaceHeldItem(item.Id, item.Value.Date!.Value, null);
        store = fixture.Open();
        var allDay = Assert.IsType<AcademicItem>(Assert.Single(store.Snapshot().Items).GetCalendarItem());
        Assert.Equal(item.Value.Date, allDay.Value.Date);
        Assert.Null(allDay.Value.Time);
        Assert.Null(allDay.Value.EndTime);
        Assert.Equal("全天", allDay.Value.ScheduleWording);
        Assert.Empty(store.ReadFeedback());
        Assert.Null(store.GetLearningBatch());
    }

    [Fact]
    public void OrdinaryReadAndHoldSupplyOnlyCurrentSameGroupComparisons()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group, OtherGroup], Start);
        Process(store, "normal-read", Start.AddMinutes(1), Assignment("阅读图书通知"));
        Process(store, "normal-hold", Start.AddMinutes(2), Assignment("等待读书活动"));
        Process(store, "already-unrelated", Start.AddMinutes(3), Assignment("查看外校通知"));
        Process(store, "other-group", Start.AddMinutes(4), Assignment("阅读另一群的通知"), OtherGroup);
        var ids = store.Snapshot().Items.ToDictionary(item => item.Sources.Single().MessageId, item => item.Id);
        store.SetItemDisposition(ids["normal-read"], AcademicItemDisposition.Read);
        store.SetItemDisposition(ids["normal-hold"], AcademicItemDisposition.Held);
        store.SetItemDisposition(ids["already-unrelated"], AcademicItemDisposition.Read, "自动判为与我无关");
        store.SetItemDisposition(ids["other-group"], AcademicItemDisposition.Read);
        Assert.Null(store.GetLearningBatch());
        Assert.Empty(store.ReadFeedback());

        Process(store, "explicit-ignore", Start.AddMinutes(5), Assignment("查阅外校展会宣传"));
        var ignored = Assert.Single(store.Snapshot().Items, item => item.Sources.Any(source => source.MessageId == "explicit-ignore"));
        store.SetItemDisposition(ignored.Id, AcademicItemDisposition.Unrelated);
        store = fixture.Open();
        var batch = Assert.IsType<AcademicLearningBatch>(store.GetLearningBatch());
        Assert.Equal(ignored.Id, Assert.Single(batch.Records).FeedbackItemId);
        Assert.Equal(2, batch.PriorFeedback.Count);
        var read = Assert.Single(batch.PriorFeedback, record => record.FeedbackItemId == ids["normal-read"]);
        var held = Assert.Single(batch.PriorFeedback, record => record.FeedbackItemId == ids["normal-hold"]);
        Assert.Equal(AcademicStandaloneReviewDecision.Read, read.ComparisonDecision);
        Assert.Equal(AcademicStandaloneReviewDecision.Hold, held.ComparisonDecision);
        Assert.All(batch.PriorFeedback, record =>
        {
            Assert.True(record.IsComparison);
            Assert.False(record.IsStandaloneComparison);
            Assert.False(record.MarkedUnrelated);
        });
        Assert.True(store.TryApplyLearning(batch, [], Start.AddDays(1)));
        Assert.Null(store.GetLearningBatch());
    }

    [Fact]
    public void ReturningAnIgnoredItemToPendingRecordsOneCorrectionAndRevokesThePriorLearnedRule()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        Process(store, "exhibition", Start.AddDays(1), Assignment("报名参观建筑展"));
        var first = Assert.Single(store.Snapshot().Items);
        Process(store, "concert", Start.AddDays(2), Assignment("报名参加声乐会"));
        var second = Assert.Single(store.Snapshot().Items, item => item.Id != first.Id);
        store.SetItemDisposition(first.Id, AcademicItemDisposition.Unrelated);
        store.SetItemDisposition(second.Id, AcademicItemDisposition.Unrelated);
        Assert.All(store.ReadFeedback(), feedback =>
        {
            Assert.Equal(AcademicFeedbackAction.Ignored, feedback.Action);
            Assert.True(feedback.MarkedUnrelated);
        });
        var batch = Assert.IsType<AcademicLearningBatch>(store.GetLearningBatch());
        Assert.Equal(2, batch.Records.Count);
        var rule = new AcademicLearnedMemory("optional-public-events", "可选公开活动", "公开活动报名可放入与我无关。",
            "relevance_rule", batch.Records.Select(record => new AcademicLearningCitation(record.Id, "用户操作")).ToArray(),
            [Group], Start.AddDays(2));
        var groups = new HashSet<string> { Group };
        Assert.True(store.TryApplyLearning(batch, [rule], Start.AddDays(2)));
        Assert.Empty(store.ReadLearningSnapshot(groups).PendingProposals);
        Assert.Equal(rule.Id, Assert.Single(store.ReadActiveRelevanceRules(groups)).Key);

        store.SetItemDisposition(first.Id, AcademicItemDisposition.Pending);
        store.SetItemDisposition(first.Id, AcademicItemDisposition.Pending, "过期的自动分流理由");
        store = fixture.Open();

        var returned = Assert.Single(store.Snapshot().Items, item => item.Id == first.Id);
        Assert.Equal(AcademicItemDisposition.Pending, returned.GetDisposition(autoUnrelated: true));
        Assert.False(returned.MarkedUnrelated);
        var corrections = store.ReadFeedback().Where(feedback => feedback.ItemId == first.Id);
        var corrected = Assert.Single(corrections, feedback => feedback.Action == AcademicFeedbackAction.Accepted);
        Assert.False(corrected.MarkedUnrelated);
        Assert.Single(corrections, feedback => feedback.Action == AcademicFeedbackAction.Ignored);
        Assert.Empty(store.ReadActiveRelevanceRules(groups));
    }

    [Fact]
    public void ConfirmedRelocationUpdatesOriginalAndKeepsLaterReminderOnSameCard()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var (announcement, correction, reminder) = RelocatedLecture();
        var publisher = new string('A', 64);
        Process(store, "old", Start.AddDays(1), announcement, publisher: publisher);
        var original = Assert.Single(store.Snapshot().Items);

        Process(store, "relocation", Start.AddDays(2), correction, publisher: publisher);
        Process(store, "reminder", Start.AddDays(3), reminder, publisher: publisher);

        var result = Assert.Single(fixture.Open().Snapshot().Items);
        Assert.Equal(original.Id, result.Id);
        Assert.Equal("田家炳报告厅", result.Value.Location);
        Assert.Equal(new TimeOnly(16, 10), result.Value.Time);
        Assert.Equal("新教107", Assert.Single(result.PreviousValues!).Value.Location);
        Assert.Equal("relocation", result.Sources[0].MessageId);
        Assert.Equal(new[] { "old", "relocation", "reminder" },
            result.Sources.Select(source => source.MessageId).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SavedRelocationMergesOnlyMatchingSamePublisherNoticesOnRepair(bool distinctPublisher)
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var (announcement, correction, reminder) = RelocatedLecture();
        var publisher = new string('A', 64);
        // This reproduces old state whose correction was processed after both active entries.
        Process(store, "old", Start.AddDays(1), announcement, publisher: publisher);
        var id = Assert.Single(store.Snapshot().Items).Id;
        Process(store, "reminder", Start.AddDays(3), reminder, publisher: distinctPublisher ? new string('B', 64) : publisher);
        // Older builds left the correction in review. An explicitly supplied reason in this
        // setup keeps it there even with the realtime repair enabled.
        Process(store, "relocation", Start.AddDays(2), correction with { ReviewReasonOrigin = AcademicReviewReasonOrigin.Model }, publisher: publisher);
        Assert.Equal(2, store.Snapshot().Items.Count(item => item.Status == AcademicItemStatus.Active));
        Assert.Single(store.Snapshot().Items, item => item.Status == AcademicItemStatus.Review);

        Assert.Equal(!distinctPublisher, store.ApplyScheduleRepairs([Group], []));
        var active = fixture.Open().Snapshot().Items.Where(item => item.Status == AcademicItemStatus.Active).ToArray();
        if (distinctPublisher)
        {
            Assert.Equal(2, active.Length);
            return;
        }
        var current = Assert.Single(active);
        Assert.Equal(id, current.Id);
        Assert.Equal("田家炳报告厅", current.Value.Location);
        Assert.Equal(new TimeOnly(16, 10), current.Value.Time);
        Assert.Contains(current.Sources, source => source.MessageId == "relocation");
        Assert.Contains(current.Sources, source => source.MessageId == "old");
        Assert.Contains(current.Sources, source => source.MessageId == "reminder");
        Assert.Equal("新教107", Assert.Single(current.PreviousValues!).Value.Location);
    }

    [Fact]
    public void SeparatelyNumberedLecturesKeepIndependentCards()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var (announcement, correction, reminder) = RelocatedLecture();
        var publisher = new string('A', 64);
        Process(store, "old", Start.AddDays(1), announcement, publisher: publisher);
        Process(store, "relocation", Start.AddDays(2), correction, publisher: publisher);
        Process(store, "third", Start.AddDays(3), reminder with
        {
            Title = "第三期健问前沿讲座", Evidence = "第三期健问前沿讲座于今天下午4点10分在田家炳报告厅举行"
        }, publisher: publisher);

        Assert.Equal(2, store.Snapshot().Items.Count(item => item.Status == AcademicItemStatus.Active));
    }

    private static (AcademicCandidate Announcement, AcademicCandidate Correction, AcademicCandidate Reminder) RelocatedLecture()
    {
        var date = new DateOnly(2026, 11, 11);
        var time = new TimeOnly(16, 10);
        return (
            new("健问前沿", AcademicItemKind.Event, "健问前沿第二期将于本周三下午4点10分在新教107举行",
                Date: date, Time: time, Location: "新教107", DateRole: AcademicDateRole.Start),
            new AcademicCandidate("第二期“健问前沿”讲座", AcademicItemKind.Event,
                "各位同学，明天下午第二期“健问前沿”讲座地点更改至田家炳报告厅，已报名同学均可参与",
                Date: date, Location: "田家炳报告厅") { ScheduleWording = "下午" }
                .RequireReview(AcademicCandidate.UnresolvedScheduleChangeReviewReason),
            new("“健问前沿”讲座", AcademicItemKind.Event, "今天下午4点10分在【田家炳报告厅】的“健问前沿”讲座",
                Date: date, Time: time, Location: "田家炳报告厅", DateRole: AcademicDateRole.Unspecified));
    }

    [Fact]
    public void HiddenGroupsLeaveTheScheduleViewWithoutDeletingStoredItemsOrPendingJobs()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group, OtherGroup], Start);
        Process(store, "visible-item", Start.AddMinutes(1), Assignment("提交可见群作业"));
        Process(store, "hidden-item", Start.AddMinutes(2), Assignment("参加隐藏群活动"), OtherGroup);
        store.SaveManual(null, new("手动安排", AcademicItemKind.Event, ""));
        var course = new AcademicCourseOccurrence("线性代数", new(2026, 11, 9), new(8, 0), new(9, 40));
        store.ReplaceTimetable("2026-1", "秋季学期", "https://ehall.nju.edu.cn/", [course], Start);
        Assert.True(store.Enqueue(Source("hidden-pending", Start.AddMinutes(3), OtherGroup)));
        Assert.True(store.Enqueue(Source("visible-pending", Start.AddMinutes(4))));
        var visibleGroups = new HashSet<string>(StringComparer.Ordinal) { Group };

        var visible = store.Snapshot(availableGroupIds: visibleGroups);
        Assert.Equal(3, visible.Items.Count);
        Assert.Contains(visible.Items, item => item.Value.Title == "提交可见群作业");
        Assert.Contains(visible.Items, item => item.IsManual);
        Assert.Contains(visible.Items, item => item.Timetable is not null);
        Assert.DoesNotContain(visible.Items, item => item.Value.Title == "参加隐藏群活动");
        Assert.Equal(1, visible.Pending);
        var due = Assert.Single(store.GetDueJobs(Start.AddHours(1), 1, visibleGroups));
        Assert.Equal("visible-pending", due.Source.MessageId);
        store.Apply(due, [], Start.AddHours(1));
        Assert.Empty(store.GetDueJobs(Start.AddHours(1), 1, visibleGroups));
        Assert.Empty(store.GetDueJobs(Start.AddHours(1), 1, new HashSet<string>()));

        store = fixture.Open();
        Assert.Equal(4, store.Snapshot().Items.Count);
        Assert.Equal(1, store.Snapshot().Pending);
        Assert.Equal("hidden-pending", Assert.Single(store.GetDueJobs(Start.AddHours(1), 1)).Source.MessageId);
        Assert.Equal(2, store.Snapshot(availableGroupIds: new HashSet<string>()).Items.Count);
        visibleGroups.Add(OtherGroup);
        Assert.Equal(4, store.Snapshot(availableGroupIds: visibleGroups).Items.Count);
        Assert.Equal("hidden-pending", Assert.Single(store.GetDueJobs(Start.AddHours(1), 1, visibleGroups)).Source.MessageId);
    }

    [Fact]
    public void QuestionsReceiveTheWholeTermTimetableAsWeeklyPatternsAndOnlyTheirGroupsLiveItems()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group, OtherGroup], Start);
        Process(store, "visible-item", Start.AddMinutes(1),
            Assignment("提交线代作业") with { Date = new DateOnly(2026, 11, 12), Time = new TimeOnly(23, 59) });
        Process(store, "hidden-item", Start.AddMinutes(2), Assignment("参加隐藏群活动"), OtherGroup);
        Process(store, "dismissed-item", Start.AddMinutes(3), Assignment("已忽略的事项"));
        store.Dismiss(store.Snapshot().Items.Single(item => item.Value.Title == "已忽略的事项").Id);
        // Two weeks of the same Monday class, plus a class in week 20, far beyond any short window.
        store.ReplaceTimetable("2026-1", "秋季学期", "https://ehall.nju.edu.cn/",
        [
            new("线性代数", new(2026, 11, 9), new(8, 0), new(9, 40), "仙Ⅱ-101", "合成老师", TeachingWeek: 10),
            new("线性代数", new(2026, 11, 16), new(8, 0), new(9, 40), "仙Ⅱ-101", "合成老师", TeachingWeek: 11),
            new("微积分", new(2027, 1, 4), new(10, 10), new(12, 0), "仙Ⅰ-202", TeachingWeek: 18)
        ], Start);

        var prompt = store.BuildQuestionSchedulePrompt(new QueryScope([Group], Start, Start.AddDays(1)),
            Start.AddDays(1), 24 * 1024)!;

        Assert.Contains("user_academic_schedule", prompt, StringComparison.Ordinal);
        Assert.Single(prompt.Split('\n'), line => line.Contains("\"线性代数\"", StringComparison.Ordinal));
        Assert.Contains("\"weeks\":[10,11]", prompt, StringComparison.Ordinal);
        Assert.Contains("微积分", prompt, StringComparison.Ordinal);
        Assert.Contains("提交线代作业", prompt, StringComparison.Ordinal);
        Assert.Contains("2026-11-12", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("参加隐藏群活动", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("已忽略的事项", prompt, StringComparison.Ordinal);
        // Rows that do not fit are counted instead of being dropped silently.
        var tight = store.BuildQuestionSchedulePrompt(new QueryScope([Group], Start, Start.AddDays(1)), Start.AddDays(1),
            Encoding.UTF8.GetByteCount(AcademicWorkflowStore.ScheduleHeading) + 400);
        Assert.Contains("因本轮容量未放入", tight, StringComparison.Ordinal);
    }

    [Fact]
    public void PreviouslySummarizedCommunitySchedulesRespectTheCurrentVisibleGroups()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        store.SetCommunityScope([OtherGroup], Start);
        var scope = store.Snapshot();
        Assert.True(store.TryApplyCommunityBatch(scope.CommunityAuthorizationVersion, scope.CommunityThroughUtc!.Value, Start,
            [(Source("community-arrangement", Start.AddMinutes(-1), OtherGroup), [Assignment("周末活动报名")])]));
        Assert.True(Assert.Single(Assert.Single(store.Snapshot().Items).Sources).IsCommunity);

        Assert.Empty(store.Snapshot(availableGroupIds: new HashSet<string> { Group }).Items);
        store = fixture.Open();
        Assert.Single(store.Snapshot(availableGroupIds: new HashSet<string> { Group, OtherGroup }).Items);
        Assert.Equal(new[] { OtherGroup }, store.Snapshot().CommunityGroupIds);
    }

    [Fact]
    public void AcademicFeedbackRecordsExplicitActionsAndEditBeforeAfterWithoutLearningAnIdentity()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group, OtherGroup], Start);
        Process(store, "accept", Start.AddMinutes(1), Assignment("交线代作业") with { NeedsReview = true, Course = "线代" });
        var accepted = Assert.Single(store.Snapshot().Items);
        store.Approve(accepted.Id);
        store.Approve(accepted.Id);
        Process(store, "ignore", Start.AddMinutes(2), Assignment("物理实验报名") with
        { NeedsReview = true, Course = "物理", ReviewReason = "模型理由不属于用户反馈", ReviewReasonOrigin = AcademicReviewReasonOrigin.Model }, OtherGroup);
        var ignored = Assert.Single(store.Snapshot().Items, item => item.Status == AcademicItemStatus.Review);
        store.Dismiss(ignored.Id, userReason: "这一次我已经报名");
        store.Dismiss(ignored.Id);
        Process(store, "edit", Start.AddMinutes(3), Assignment("交章节作业") with { NeedsReview = true, Course = "线代" });
        var edited = Assert.Single(store.Snapshot().Items, item => item.Status == AcademicItemStatus.Review);
        store.SaveManual(edited.Id, new("交线代第三章作业", AcademicItemKind.Task, "", Course: "线代",
            Date: new DateOnly(2026, 11, 11), Details: "用户修正说明"));
        store.SaveManual(null, new("手动新建", AcademicItemKind.Task, ""));

        store = fixture.Open();
        var feedback = store.ReadFeedback();
        Assert.Equal(new[] { AcademicFeedbackAction.Edited, AcademicFeedbackAction.Ignored, AcademicFeedbackAction.Accepted },
            feedback.Select(entry => entry.Action));
        Assert.Equal("交章节作业", feedback[0].Before.Title);
        Assert.Equal("交线代第三章作业", feedback[0].After?.Title);
        Assert.Equal("用户修正说明", feedback[0].After?.Details);
        Assert.Null(feedback[0].Reason);
        Assert.Equal("这一次我已经报名", feedback[1].Reason);
        Assert.Null(feedback[2].Reason);

        var ordinary = store.BuildFeedbackPrompt(new QueryScope([Group], Start, Start.AddHours(1)), "线代作业怎么做");
        Assert.NotNull(ordinary);
        Assert.Contains("交线代第三章作业", ordinary);
        Assert.Contains("不可推断用户身份", ordinary);
        Assert.DoesNotContain("物理实验报名", ordinary);
        Assert.DoesNotContain("模型理由", ordinary);
        Assert.Null(store.BuildFeedbackPrompt(new QueryScope([Group], Start.AddMinutes(4), Start.AddHours(1)), "线代"));
        Assert.Null(store.BuildFeedbackPrompt(new QueryScope([Group], Start, Start.AddHours(1)), "天气"));
        var background = store.BuildFeedbackPrompt(new HashSet<string>(StringComparer.Ordinal) { Group, OtherGroup },
            [new(Source("next", Start.AddDays(1), OtherGroup), "本次实验报名开始")]);
        Assert.NotNull(background);
        Assert.Contains("物理实验报名", background);
        Assert.DoesNotContain("交线代第三章作业", background);
        store.ClearFeedback();
        store = fixture.Open();
        Assert.Empty(store.ReadFeedback());
        Assert.Contains(store.Snapshot().Items, item => item.Id == ignored.Id && item.Status == AcademicItemStatus.Dismissed);
    }

    [Fact]
    public void CommunityCursorPersistsAndRejectsStaleOrUnauthorizedWork()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        Assert.Throws<InvalidOperationException>(() => store.SetCommunityScope([Group], Start));
        Assert.Throws<ArgumentException>(() => store.SetCommunityScope(["qqdm:10004"], Start));
        store.SetCommunityScope([OtherGroup], Start);
        var original = store.Snapshot();
        var first = Start.AddDays(-7);
        var through = Start;
        var candidate = Assignment("提交报告");

        Assert.Throws<ArgumentException>(() => store.TryApplyCommunityBatch(original.CommunityAuthorizationVersion, first, through,
            [(Source("outside", first, Group), [candidate])]));
        Assert.Equal(first, store.Snapshot().CommunityThroughUtc);
        Assert.Throws<ArgumentException>(() => store.TryApplyCommunityBatch(original.CommunityAuthorizationVersion, first, through,
            [(Source("right-edge", through, OtherGroup), [candidate])]));
        Assert.True(store.TryApplyCommunityBatch(original.CommunityAuthorizationVersion, first, through,
            [(Source("within", first, OtherGroup), [candidate])]));

        store = fixture.Open();
        var snapshot = store.Snapshot();
        Assert.Equal(new[] { OtherGroup }, snapshot.CommunityGroupIds);
        Assert.Equal(through, snapshot.CommunityThroughUtc);
        var item = Assert.Single(snapshot.Items);
        // An other-group lead without a concrete doubt is shown directly, marked by its community source.
        Assert.Equal(AcademicItemStatus.Active, item.Status);
        Assert.False(item.Value.NeedsReview);
        Assert.False(item.IsAdopted);
        Assert.Null(item.Value.ReviewReason);
        Assert.True(Assert.Single(item.Sources).IsCommunity);
        Assert.False(store.TryApplyCommunityBatch(original.CommunityAuthorizationVersion, first, through, []));
        store.Enable([Group, OtherGroup], through);
        Assert.Empty(store.Snapshot().CommunityGroupIds);
        Assert.False(store.TryApplyCommunityBatch(original.CommunityAuthorizationVersion, through, through.AddHours(3), []));
    }

    [Fact]
    public void CommunityWindowStartsAtPersistedCursorAfterSixHoursOffline()
    {
        Assert.Null(AcademicWorkflowController.CommunityReadStart(Start, Start.AddHours(2).AddMinutes(59)));
        Assert.Equal(Start, AcademicWorkflowController.CommunityReadStart(Start, Start.AddHours(3)));
        Assert.Equal(Start, AcademicWorkflowController.CommunityReadStart(Start, Start.AddHours(6)));
    }

    [Fact]
    public void LegacyCommunityGapReplaysSevenDaysOnceWithoutDuplicatingAdoptedOrIgnoredItems()
    {
        using var fixture = new Fixture();
        const string account = "10001";
        var store = fixture.Open();
        store.Enable([Group], Start);
        store.SetCommunityScope([OtherGroup], Start);
        var before = store.Snapshot();
        var oldCursor = Start.AddHours(-1);
        var adopted = Assignment("提交实验记录") with { Evidence = "请把本周实验记录整理到课程平台后完成提交。" };
        var ignored = Assignment("报名校园活动") with { Evidence = "有意参加校园活动的同学请先填写活动报名表。" };
        var adoptedSource = Source("adopted", Start.AddHours(-2), OtherGroup);
        var ignoredSource = Source("ignored", Start.AddHours(-2).AddMinutes(1), OtherGroup);
        Assert.True(store.TryApplyCommunityBatch(before.CommunityAuthorizationVersion, before.CommunityThroughUtc!.Value, oldCursor,
            [(adoptedSource, [adopted]), (ignoredSource, [ignored])]));
        var previousItems = store.Snapshot().Items;
        var adoptedId = Assert.Single(previousItems, item => item.Value.Title == adopted.Title).Id;
        var ignoredId = Assert.Single(previousItems, item => item.Value.Title == ignored.Title).Id;
        store.Approve(adoptedId);
        store.SetCompleted(adoptedId, true);
        store.Dismiss(ignoredId);

        var (payload, _) = fixture.Archive.ReadAcademicWorkflowState(account);
        var legacy = JsonNode.Parse(payload!)!.AsObject();
        Assert.True(legacy.Remove("CommunityCoverageVersion"));
        fixture.Archive.WriteAcademicWorkflowState(account, payload, legacy.ToJsonString(), [], []);
        store = fixture.Open();
        Assert.Equal(oldCursor, store.Snapshot().CommunityThroughUtc);
        Assert.Equal(Start.AddDays(-7), store.PrepareCommunityCursor(Start));
        var migrated = store.Snapshot();
        Assert.True(migrated.CommunityAuthorizationVersion > before.CommunityAuthorizationVersion);
        Assert.False(store.TryApplyCommunityBatch(before.CommunityAuthorizationVersion, oldCursor, Start, []));

        var newlyCovered = Source("in-missed-interval", Start.AddDays(-6), OtherGroup);
        var crossSourceRepost = Source("ignored-repost", Start.AddMinutes(-5), OtherGroup);
        var adoptedRepost = Source("adopted-repost", Start.AddMinutes(-4), OtherGroup);
        Assert.True(store.TryApplyCommunityBatch(migrated.CommunityAuthorizationVersion, migrated.CommunityThroughUtc!.Value,
            Start, [(adoptedSource, [adopted]), (ignoredSource, [ignored]), (crossSourceRepost, [ignored]),
                (adoptedRepost, [adopted]), (newlyCovered, [Assignment("领取选课资料")])]));

        store = fixture.Open();
        Assert.Equal(Start, store.PrepareCommunityCursor(Start.AddHours(6)));
        var reopened = store.Snapshot();
        Assert.Equal(migrated.CommunityAuthorizationVersion, reopened.CommunityAuthorizationVersion);
        Assert.Equal(3, reopened.Items.Count);
        var completed = Assert.Single(reopened.Items, item => item.Id == adoptedId);
        Assert.True(completed.IsCompleted);
        Assert.Equal(AcademicItemStatus.Active, completed.Status);
        Assert.Equal(AcademicItemStatus.Dismissed, Assert.Single(reopened.Items, item => item.Id == ignoredId).Status);
        Assert.Contains(reopened.Items, item => item.Status == AcademicItemStatus.Active &&
            item.Sources.Any(source => source.MessageId == newlyCovered.MessageId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CommunityBackfillDoesNotReviveCompletedOrIgnoredOfficialItems(bool completed)
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        store.SetCommunityScope([OtherGroup], Start);
        var original = new AcademicCandidate("实验报告", AcademicItemKind.Task,
            "11月9日20:00前请提交本次智能程序设计课程实验报告。", Course: "智能程序设计",
            Date: new(2026, 11, 9), Time: new(20, 0));
        Process(store, "official", Start, original);
        var originalId = Assert.Single(store.Snapshot().Items).Id;
        if (completed) store.SetCompleted(originalId, true);
        else store.Dismiss(originalId);

        var anotherAssignment = original with
        {
            Date = new(2026, 11, 16),
            Evidence = "11月16日20:00前请提交下次智能程序设计课程实验报告。"
        };
        var snapshot = store.Snapshot();
        Assert.True(store.TryApplyCommunityBatch(snapshot.CommunityAuthorizationVersion, Start.AddDays(-7), Start.AddMinutes(1),
            [(Source("exact-repost", Start.AddDays(-1), OtherGroup), [original]),
                (Source("another-assignment", Start, OtherGroup), [anotherAssignment])]));

        var items = fixture.Open().Snapshot().Items;
        var originalItem = Assert.Single(items, item => item.Id == originalId);
        Assert.Equal(completed, originalItem.IsCompleted);
        Assert.Equal(completed ? AcademicItemStatus.Active : AcademicItemStatus.Dismissed, originalItem.Status);
        var newItem = Assert.Single(items, item => item.Id != originalId);
        Assert.Equal(AcademicItemStatus.Active, newItem.Status);
        Assert.Equal(anotherAssignment.Date, newItem.Value.Date);
        Assert.Equal("another-assignment", Assert.Single(newItem.Sources).MessageId);
    }

    [Fact]
    public void ThePostForwardedToTwoGroupsStaysOneItemWhenOneReadingQuotesOnlyItsCutoffLine()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        const string thirdGroup = "10004";
        store.SetCommunityScope([OtherGroup, thirdGroup], Start);
        const string cutoffLine = "欢迎有意向报名的同学联系总监【ddl：最晚本周日11.22中午】";
        const string wholePost = "合成社团打算在11.28晚举行音乐会，现诚邀社员在中场表演一首曲子。\n" + cutoffLine;
        var lineOnly = new AcademicCandidate("音乐会中场表演报名", AcademicItemKind.Task, cutoffLine,
            Date: new(2026, 11, 22), DateRole: AcademicDateRole.Deadline).RequireReview("合成待核实原因。");
        var whole = lineOnly with { Evidence = wholePost };
        var unrelated = lineOnly with { Title = "合唱团招新报名", Evidence = wholePost };

        var snapshot = store.Snapshot();
        Assert.True(store.TryApplyCommunityBatch(snapshot.CommunityAuthorizationVersion, Start.AddDays(-7), Start.AddMinutes(1),
            [(Source("in-other", Start.AddMinutes(-3), OtherGroup), [lineOnly]),
                (Source("in-third", Start.AddMinutes(-2), thirdGroup), [whole, unrelated])]));

        var items = fixture.Open().Snapshot().Items;
        Assert.Equal(2, items.Count);
        var merged = Assert.Single(items, item => item.Value.Title == lineOnly.Title);
        Assert.Equal(["in-other", "in-third"], merged.Sources.Select(source => source.MessageId).Order());
        Assert.Equal("in-third", Assert.Single(Assert.Single(items, item => item.Value.Title == unrelated.Title).Sources).MessageId);
    }

    [Fact]
    public void ModelReviewReasonPersistsAndIsClearedOnApproval()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        const string reason = "通知未说明补交哪一次报告。";
        var value = Assignment("补交报告") with
        {
            NeedsReview = true,
            ReviewReason = reason,
            ReviewReasonOrigin = AcademicReviewReasonOrigin.Model
        };
        Process(store, "review", Start, value);

        store = fixture.Open();
        var pending = Assert.Single(store.Snapshot().Items);
        Assert.Equal(AcademicItemStatus.Review, pending.Status);
        Assert.Equal(reason, pending.Value.ReviewReason);
        Assert.Equal(AcademicReviewReasonOrigin.Model, pending.Value.ReviewReasonOrigin);
        store.Approve(pending.Id);

        var approved = Assert.Single(store.Snapshot().Items);
        Assert.Equal(AcademicItemStatus.Active, approved.Status);
        Assert.Null(approved.Value.ReviewReason);
        Assert.Null(approved.Value.ReviewReasonOrigin);
    }

    [Fact]
    public void CommunityCorroboratesOfficialWithoutReplacingContentOrBlockingLaterOfficialUpdates()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        store.SetCommunityScope([OtherGroup], Start);
        var date = new DateOnly(2026, 11, 13);
        var source = new AcademicCandidate("线性代数期中考试", AcademicItemKind.Event, "线性代数期中考试安排于11月13日上午九点正式举行。",
            Course: "线性代数", Date: date, Time: new(9, 0), Details: "正式安排");
        var publisher = new string('A', 64);
        Process(store, "official", Start.AddMinutes(1), source, publisher: publisher);
        var official = Assert.Single(store.Snapshot().Items);
        var snapshot = store.Snapshot();

        Assert.True(store.TryApplyCommunityBatch(snapshot.CommunityAuthorizationVersion, snapshot.CommunityThroughUtc!.Value, Start.AddHours(3),
            [(Source("community", Start.AddMinutes(3), OtherGroup),
                [source with { Details = "第三方转述", Evidence = "听说线性代数期中考试也是这个时间。" }])]));
        var joined = Assert.Single(store.Snapshot().Items);
        Assert.Equal(official.Id, joined.Id);
        Assert.Equal(source, joined.Value);
        Assert.Equal(AcademicItemStatus.Active, joined.Status);
        Assert.Equal(new[] { "official", "community" }, joined.Sources.Select(citation => citation.MessageId));
        Assert.Equal(new[] { false, true }, joined.Sources.Select(citation => citation.IsCommunity));

        Process(store, "official-change", Start.AddMinutes(2),
            source with { Change = AcademicChange.Update, Date = date.AddDays(1), Evidence = "线性代数期中考试改到11月14日上午九点。" },
            publisher: publisher);
        var changed = Assert.Single(store.Snapshot().Items);
        Assert.Equal(official.Id, changed.Id);
        Assert.Equal(date.AddDays(1), changed.Value.Date);
        Assert.False(changed.Sources[0].IsCommunity);
    }

    [Fact]
    public void OfficialArrivalReusesMatchingPendingCommunityIdAndPromotesOfficialEvidence()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        store.SetCommunityScope([OtherGroup], Start);
        var source = new AcademicCandidate("实验报告", AcademicItemKind.Task,
            "请大家完成并提交本周智能程序设计的课程实验报告。", Details: "转述说明");
        var snapshot = store.Snapshot();
        Assert.True(store.TryApplyCommunityBatch(snapshot.CommunityAuthorizationVersion, snapshot.CommunityThroughUtc!.Value, Start.AddHours(3),
            [(Source("community-first", Start, OtherGroup), [source])]));
        var oldId = Assert.Single(store.Snapshot().Items).Id;

        var confirmed = source with { Details = "老师说明" };
        Process(store, "official-later", Start.AddMinutes(1), confirmed);

        var item = Assert.Single(fixture.Open().Snapshot().Items);
        Assert.Equal(oldId, item.Id);
        Assert.Equal(AcademicItemStatus.Active, item.Status);
        Assert.Equal(confirmed, item.Value);
        Assert.Equal(new[] { "official-later", "community-first" }, item.Sources.Select(citation => citation.MessageId));
    }

    [Theory]
    [InlineData(AcademicChange.Update)]
    [InlineData(AcademicChange.Cancel)]
    public void CommunitySuggestionNeverChangesOfficialItemEvenWhenAdopted(AcademicChange change)
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        store.SetCommunityScope([OtherGroup], Start);
        var official = new AcademicCandidate("线性代数期中考试", AcademicItemKind.Event, "老师通知考试安排",
            Course: "线性代数", Date: new(2026, 11, 13), Time: new(9, 0));
        Process(store, "official", Start, official);
        var id = Assert.Single(store.Snapshot().Items).Id;
        var snapshot = store.Snapshot();
        Assert.True(store.TryApplyCommunityBatch(snapshot.CommunityAuthorizationVersion, snapshot.CommunityThroughUtc!.Value, Start.AddHours(3),
            [(Source("third-party-change", Start.AddMinutes(1), OtherGroup),
                [official with { Change = change, Evidence = "另有第三方消息", TargetItemId = id }])]));
        var suggestion = Assert.Single(store.Snapshot().Items, item => item.Id != id);
        Assert.Equal(AcademicItemStatus.Review, suggestion.Status);
        Assert.Equal(AcademicWorkflowStore.CommunityChangeReviewReason, suggestion.Value.ReviewReason);
        Assert.Null(suggestion.TargetItemId);

        store.Approve(suggestion.Id);

        var retained = Assert.Single(store.Snapshot().Items, item => item.Id == id);
        Assert.Equal(official, retained.Value);
        Assert.Equal(AcademicItemStatus.Active, retained.Status);
        Assert.False(Assert.Single(retained.Sources).IsCommunity);
    }

    [Fact]
    public void ModelChosenPhotoItemStaysVisibleAndAvailableForLaterContextAndReview()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var optional = new AcademicCandidate("空白照片", AcademicItemKind.Task, "找不到就上传一幅空白照片。", NeedsReview: true);
        Process(store, "legacy-photo", Start, optional);
        Process(store, "required-link", Start.AddSeconds(1),
            new AcademicCandidate("内部链接", AcademicItemKind.Task, "没用AI的同学去第五章做一下内部链接。", NeedsReview: true));

        Assert.Equal(2, store.Snapshot().Items.Count);
        var archived = Assert.Single(store.Snapshot(includeTimetableItems: false).Items,
            item => item.Sources.Any(source => source.MessageId == "legacy-photo"));
        Assert.Equal(optional.Title, archived.Value.Title);
        Assert.Equal(optional.Evidence, archived.Value.Evidence);
        Assert.Equal(AcademicItemStatus.Review, archived.Status);
        store.Enqueue(Source("later-trigger", Start.AddSeconds(2)));
        var context = store.GetModelContextItems(Assert.Single(store.GetDueJobs(Start.AddSeconds(2), 1)),
            new HashSet<string> { "legacy-photo" }, 5);
        Assert.Contains(context, item => item.Id == archived.Id);
        store.StartResummary(store.Snapshot().AuthorizationVersion);
        Assert.Contains(store.GetResummaryBatch(new HashSet<string> { Group }, store.Snapshot().AuthorizationVersion, 6).Targets,
            target => target.Original.Id == archived.Id);
        store.Approve(archived.Id);
        Assert.Contains(store.Snapshot().Items, item => item.Id == archived.Id && item.Status == AcademicItemStatus.Active);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ExplicitAudienceBranchesRemainIndependentWhenCreatedAndApproved(bool firstNeedsReview, bool secondNeedsReview)
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var first = new AcademicCandidate("完成第五章练习", AcademicItemKind.Task,
            "上次用过AI的同学填写问卷完成第五章练习。", Date: new DateOnly(2026, 11, 10), Time: new TimeOnly(12, 0),
            Course: "悦读平台", Audience: "上次用过AI的同学", NeedsReview: firstNeedsReview);
        var second = first with { Evidence = "上次未用AI的同学在平台完成第五章练习。",
            Audience = "上次未用AI的同学", NeedsReview = secondNeedsReview };
        Process(store, "used-ai-branch", Start, first);
        Process(store, "unused-ai-branch", Start.AddSeconds(1), second);
        var items = store.Snapshot().Items;
        Assert.Equal(2, items.Count);
        var one = Assert.Single(items, item => item.Value.Audience == first.Audience);
        var two = Assert.Single(items, item => item.Value.Audience == second.Audience);
        Assert.Equal(firstNeedsReview ? AcademicItemStatus.Review : AcademicItemStatus.Active, one.Status);
        Assert.Equal(secondNeedsReview ? AcademicItemStatus.Review : AcademicItemStatus.Active, two.Status);
        Assert.Null(one.TargetItemId);
        Assert.Null(two.TargetItemId);
        if (one.Status == AcademicItemStatus.Review) store.Approve(one.Id);
        if (two.Status == AcademicItemStatus.Review) store.Approve(two.Id);
        items = fixture.Open().Snapshot().Items;
        Assert.Equal(2, items.Count);
        Assert.All(items, item => Assert.Equal(AcademicItemStatus.Active, item.Status));
        Assert.Contains(items, item => item.Id == one.Id && item.Value.Audience == first.Audience);
        Assert.Contains(items, item => item.Id == two.Id && item.Value.Audience == second.Audience);
    }

    [Fact]
    public void ModelChosenPhotoItemCanBeConfirmedFromImportPreviewWithoutKeywordFiltering()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var source = Source("legacy-preview", Start.AddMinutes(-1));
        var optional = new AcademicCandidate("空白照片", AcademicItemKind.Task, "没有原图时可上传空白照片。");
        Assert.True(store.SeedPreview([source], store.Snapshot().AuthorizationVersion));
        var job = Assert.Single(store.GetDueJobs(Start, 1));
        store.Apply(job, [optional], Start);

        Assert.Equal(AcademicItemStatus.Preview, Assert.Single(store.Snapshot().Items).Status);
        store.ConfirmPreview();
        var imported = Assert.Single(store.Snapshot().Items);
        Assert.Equal(AcademicItemStatus.Active, imported.Status);
        Assert.Equal(optional.Title, imported.Value.Title);
        Assert.Equal(optional.Evidence, imported.Value.Evidence);
        Assert.Equal(AcademicItemStatus.Active, Assert.Single(fixture.Open().Snapshot().Items).Status);
    }

    [Fact]
    public void RealtimeContextPrioritizesEarlierAuthorizedSameGroupItemsSeenInConversation()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group, OtherGroup], Start);
        Process(store, "referenced", Start, Assignment("交报告") with { NeedsReview = true });
        Process(store, "latest", Start.AddSeconds(1), Assignment("填问卷"));
        Process(store, "elsewhere", Start.AddSeconds(2), Assignment("领材料"), group: OtherGroup);
        Process(store, "done", Start.AddSeconds(3), Assignment("报名"));
        store.SetCompleted(Assert.Single(store.Snapshot().Items, item => item.Value.Title == "报名").Id, true);
        Process(store, "future", Start.AddSeconds(5), Assignment("订教材"));
        store.SaveManual(null, Assignment("手动事项"));
        store.Enqueue(Source("trigger", Start.AddSeconds(4)));
        var job = Assert.Single(store.GetDueJobs(Start.AddSeconds(4), 1));

        var items = store.GetModelContextItems(job, new HashSet<string> { "referenced", "elsewhere" }, 5);

        Assert.Equal(new[] { "交报告", "填问卷" }, items.Select(item => item.Value.Title).ToArray());
    }

    [Fact]
    public void RealtimeUpdateUsesCapturedAliasAndKeepsExistingReviewStatus()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var publisher = new string('A', 64);
        Process(store, "original", Start, Assignment("交报告") with { NeedsReview = true }, publisher: publisher);
        var original = Assert.Single(store.Snapshot().Items);
        var source = Source("update", Start.AddSeconds(1)) with { PublisherKey = publisher };
        store.Enqueue(source);
        var job = Assert.Single(store.GetDueJobs(source.SentAtUtc, 1));
        var captured = store.GetModelContextItems(job, new HashSet<string> { "original" }, 1);
        var date = new DateOnly(2026, 11, 13);
        var update = new AcademicCandidate("改到周五", AcademicItemKind.Task, "改到周五", Date: date,
            Change: AcademicChange.Update) { TargetItemId = original.Id };

        store.ApplyBatch([(job, [update])], source.SentAtUtc,
            modelContextItems: new Dictionary<string, IReadOnlyList<AcademicItem>> { [source.MessageId] = captured });

        var updated = Assert.Single(fixture.Open().Snapshot().Items);
        Assert.Equal(original.Id, updated.Id);
        Assert.Equal(original.Value.Title, updated.Value.Title);
        Assert.Equal(date, updated.Value.Date);
        Assert.Equal(AcademicItemStatus.Review, updated.Status);
        Assert.True(updated.Value.NeedsReview);
        Assert.Null(updated.Value.TargetItemId);
        Assert.Equal(new[] { "update", "original" }, updated.Sources.Select(item => item.MessageId).ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RealtimeAliasCannotChangeAnEditedItemOrBypassPublisherCheck(bool editedAfterCapture)
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        // The advanced option that keeps the original publisher rule; by default anyone in an official group may change.
        store.SaveAdvancedOptions(AcademicAdvancedOptions.Default with { ChangePublisher = AcademicChangePublisher.SamePublisher });
        var publisher = new string('A', 64);
        Process(store, "original", Start, Assignment("交报告"), publisher: publisher);
        var original = Assert.Single(store.Snapshot().Items);
        var source = Source("update", Start.AddSeconds(1)) with
        {
            PublisherKey = editedAfterCapture ? publisher : new string('B', 64)
        };
        store.Enqueue(source);
        var job = Assert.Single(store.GetDueJobs(source.SentAtUtc, 1));
        var captured = store.GetModelContextItems(job, new HashSet<string> { "original" }, 1);
        if (editedAfterCapture) store.SaveManual(original.Id, Assignment("手动交报告"));
        var date = new DateOnly(2026, 11, 13);
        var update = new AcademicCandidate("交报告", AcademicItemKind.Task, "交报告改到周五", Date: date,
            Change: AcademicChange.Update) { TargetItemId = original.Id };

        store.ApplyBatch([(job, [update])], source.SentAtUtc,
            modelContextItems: new Dictionary<string, IReadOnlyList<AcademicItem>> { [source.MessageId] = captured });

        var items = store.Snapshot().Items;
        Assert.Null(Assert.Single(items, item => item.Id == original.Id).Value.Date);
        var review = Assert.Single(items, item => item.Status == AcademicItemStatus.Review);
        Assert.Null(review.TargetItemId);
    }

    [Fact]
    public void ResummaryUpdatesTheOldItemInPlaceAndDoesNotRescheduleNewExtraction()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var dates = ImmutableArray.Create(new DateOnly(2026, 11, 13), new DateOnly(2026, 11, 14));
        const string quote = "时间：11月13日、11月14日。可选择服务半天或一天。";
        var legacy = new AcademicCandidate("时间：11月13日、11月14日。", AcademicItemKind.Event, quote,
            Date: dates[0], NeedsReview: true);
        Process(store, "old-volunteer", Start, legacy);
        var version = store.Snapshot().AuthorizationVersion;
        store.StartResummary(version);
        Process(store, "new-assignment", Start.AddSeconds(1), Assignment("提交报告"));

        var allowed = new HashSet<string>(StringComparer.Ordinal) { Group };
        var target = Assert.Single(store.GetResummaryBatch(allowed, version, maximumSources: 6).Targets);
        var replacement = legacy with { Title = "志愿服务", Date = null, DateRole = AcademicDateRole.Start,
            DateOptions = dates, DisplayTitle = "选择志愿服务时段", Details = "可选择半天或一天。" };
        store.ApplyResummaryBatch([(target, replacement)], version);

        store = fixture.Open();
        var stored = Assert.Single(store.Snapshot().Items, item => item.Id == target.Original.Id);
        Assert.Equal(legacy.Title, stored.Value.Title);
        Assert.Equal(replacement.DisplayTitle, stored.Value.DisplayTitle);
        Assert.Equal(replacement.Details, stored.Value.Details);
        Assert.Null(stored.Value.Date);
        Assert.Equal(dates.ToArray(), stored.Value.DateOptions!.Value.ToArray());
        Assert.Equal(quote, stored.Value.Evidence);
        Assert.Equal(target.Original.Sources, stored.Sources);
        Assert.Equal(AcademicItemStatus.Review, stored.Status);
        var progress = store.GetResummaryBatch(allowed, version, maximumSources: 6);
        Assert.Empty(progress.Targets);
        Assert.Equal(1, progress.Updated);
    }

    [Fact]
    public void ResummaryDoesNotOverwriteConcurrentManualEditOrRerunUnmatchedItem()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        Process(store, "edited", Start, Assignment("交报告"));
        Process(store, "unmatched", Start.AddSeconds(1), Assignment("填问卷"));
        var version = store.Snapshot().AuthorizationVersion;
        var allowed = new HashSet<string>(StringComparer.Ordinal) { Group };
        store.StartResummary(version);
        var targets = store.GetResummaryBatch(allowed, version, maximumSources: 6).Targets;
        var edited = Assert.Single(targets, target => target.Source.MessageId == "edited");
        var unmatched = Assert.Single(targets, target => target.Source.MessageId == "unmatched");
        store.SaveManual(edited.Original.Id, Assignment("用户修订的报告"));
        store.ApplyResummaryBatch([(edited, Assignment("交报告") with { DisplayTitle = "自动生成标题" }),
            (unmatched, null)], version);

        store = fixture.Open();
        Assert.Equal("用户修订的报告", Assert.Single(store.Snapshot().Items, item => item.Id == edited.Original.Id).Value.Title);
        var progress = store.GetResummaryBatch(allowed, version, maximumSources: 6);
        Assert.Empty(progress.Targets);
        Assert.Equal(2, progress.Skipped);
    }

    [Fact]
    public void LegacyResummaryRunsOnceAndKeepsOnlyGroundedMemoryJudgments()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var original = new AcademicCandidate("交物理作业", AcademicItemKind.Task, "物理作业仅限2班同学，周五提交。",
            Course: "物理学", Audience: "2班同学");
        Process(store, "grounded", Start, original);
        Process(store, "new-excerpt", Start.AddSeconds(1), Assignment("填问卷"));
        Process(store, "completed", Start.AddSeconds(2), Assignment("领取通知"));
        var completed = Assert.Single(store.Snapshot().Items, item => item.Value.Title == "领取通知");
        store.SetCompleted(completed.Id, true);
        store.SaveManual(null, Assignment("自建事项"));

        const string account = "10001";
        var (payload, _) = fixture.Archive.ReadAcademicWorkflowState(account);
        var legacy = JsonNode.Parse(payload!)!.AsObject();
        legacy["Resummary"] = JsonNode.Parse("""{"Remaining":[],"Updated":2,"Skipped":0}""");
        fixture.Archive.WriteAcademicWorkflowState(account, payload, legacy.ToJsonString(), [], []);

        var allowed = new HashSet<string>(StringComparer.Ordinal) { Group };
        store = fixture.Open();
        var authorization = store.Snapshot().AuthorizationVersion;
        Assert.Empty(store.GetResummaryBatch(allowed, authorization, maximumSources: 6).Targets);
        store.StartResummary(authorization);
        store = fixture.Open();
        store.StartResummary(authorization);
        var targets = store.GetResummaryBatch(allowed, authorization, maximumSources: 6).Targets;
        Assert.Equal(2, targets.Count);
        var grounded = Assert.Single(targets, target => target.Source.MessageId == "grounded");
        var newExcerpt = Assert.Single(targets, target => target.Source.MessageId == "new-excerpt");
        var hint = new AcademicModelUnrelated("2班同学", "只面向2班");
        store.ApplyResummaryBatch([(grounded, original with { ModelUnrelated = hint }),
            (newExcerpt, newExcerpt.Original.Value with { Evidence = "只面向2班同学，请填问卷。", ModelUnrelated = hint with { Reason = "第一行\n第二行" } })],
            authorization);

        store = fixture.Open();
        store.StartResummary(authorization);
        var updated = Assert.Single(store.Snapshot().Items, item => item.Id == grounded.Original.Id);
        Assert.Equal(original.Evidence, updated.Value.Evidence);
        Assert.Equal(grounded.Original.Status, updated.Status);
        Assert.Equal(hint, updated.Value.ModelUnrelated);
        // A mark whose reason is not one clean line is not carried into the saved card.
        Assert.Null(Assert.Single(store.Snapshot().Items, item => item.Id == newExcerpt.Original.Id).Value.ModelUnrelated);
        Assert.True(Assert.Single(store.Snapshot().Items, item => item.Id == completed.Id).IsCompleted);
        Assert.Empty(store.GetResummaryBatch(allowed, authorization, maximumSources: 6).Targets);
    }

    [Fact]
    public void MultipleNoticeDatesRoundTripAndCanBeResolvedByUserEdit()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var notice = Source("volunteer-options", Start.AddMinutes(1));
        store.Enqueue(notice);
        var options = ImmutableArray.Create(new DateOnly(2026, 11, 13), new DateOnly(2026, 11, 14));
        var candidate = new AcademicCandidate("志愿服务", AcademicItemKind.Event, "志愿服务安排：11月13日、11月14日。",
            NeedsReview: true, DisplayTitle: "志愿服务安排", DateRole: AcademicDateRole.Start, DateOptions: options);
        store.Apply(Assert.Single(store.GetDueJobs(Start.AddMinutes(1), 1)), [candidate], Start.AddMinutes(1));

        store = fixture.Open();
        var saved = Assert.Single(store.Snapshot().Items);
        Assert.Equal("志愿服务安排", saved.Value.DisplayTitle);
        Assert.Equal(AcademicDateRole.Start, saved.Value.DateRole);
        Assert.Equal(options.ToArray(), saved.Value.DateOptions!.Value.ToArray());
        Assert.Null(saved.Value.Date);
        store.Approve(saved.Id);
        store.SaveManual(saved.Id, new("志愿服务安排", AcademicItemKind.Event, "", Date: options[1]));
        var resolved = Assert.Single(fixture.Open().Snapshot().Items);
        Assert.Equal(saved.Id, resolved.Id);
        Assert.Equal(options[1], resolved.Value.Date);
        Assert.Null(resolved.Value.DateOptions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AModelUpdateRetainsItsSiblingAndRespectsAConcurrentUserEdit(bool edited)
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var publisher = new string('A', 64);
        var announcement = Source("announcement", Start.AddMinutes(1)) with { PublisherKey = publisher };
        store.Enqueue(announcement);
        var assignment = Assignment("提交报告") with { Date = null, Time = null };
        store.Apply(Assert.Single(store.GetDueJobs(Start.AddMinutes(1), 1)), [assignment], Start.AddMinutes(1));
        var reply = Source("reply", Start.AddMinutes(2)) with { PublisherKey = publisher };
        store.Enqueue(reply);
        var job = Assert.Single(store.GetDueJobs(Start.AddMinutes(2), 1));
        var captured = store.GetModelContextItems(job, new HashSet<string> { announcement.MessageId }, 1);
        var target = Assert.Single(captured);
        if (edited) store.SaveManual(target.Id, target.Value with { Title = "我编辑的报告" });

        var deadline = new DateOnly(2026, 11, 12);
        var dated = assignment with { Date = deadline, Time = new(18, 0), ScheduleEvidence = new(reply, "截止周四18:00"),
            Change = AcademicChange.Update, TargetItemId = target.Id };
        var sibling = Assignment("领取实验资料");
        store.ApplyBatch([(job, [dated, sibling])], reply.SentAtUtc,
            modelContextItems: new Dictionary<string, IReadOnlyList<AcademicItem>> { [reply.MessageId] = captured });

        var items = fixture.Open().Snapshot().Items;
        var actual = Assert.Single(items, item => item.Id == target.Id);
        Assert.Equal(edited ? "我编辑的报告" : assignment.Title, actual.Value.Title);
        Assert.Equal(edited ? (DateOnly?)null : deadline, actual.Value.Date);
        Assert.Equal(edited ? null : dated.ScheduleEvidence, actual.Value.ScheduleEvidence);
        Assert.Single(items, item => item.Value.Title == sibling.Title);
        if (edited)
        {
            var pending = Assert.Single(items, item => item.Status == AcademicItemStatus.Review);
            Assert.Equal(deadline, pending.Value.Date);
            Assert.Equal(dated.ScheduleEvidence, pending.Value.ScheduleEvidence);
        }
    }

    [Fact]
    public void TimetableImportIsIdempotentEncryptedAndReplacesOnlyItsTerm()
    {
        const string portal = "https://ehallapp.nju.edu.cn/jwapp/sys/wdkb/";
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.SaveManual(null, Assignment("手动待办"));
        var manualId = Assert.Single(store.Snapshot().Items).Id;
        store.SetCompleted(manualId, true);
        var lecture = new AcademicCourseOccurrence("线性代数", new(2026, 11, 9), new(8, 0), new(9, 40),
            "仙Ⅰ-101", "任课老师", "MATH-01", "01", 11, 1, 2);
        var nextLecture = lecture with { Date = lecture.Date.AddDays(7), TeachingWeek = 12 };
        var earlier = lecture with { Date = new(2026, 5, 4), Course = "微积分" };

        Assert.True(store.ReplaceTimetable("2026-1", "2026–2027 第一学期", portal + "?student=private#section",
            [lecture, nextLecture, lecture with { Course = " 线性代数 " }], Start));
        Assert.True(store.ReplaceTimetable("2025-2", "2025–2026 第二学期", portal, [earlier], Start));

        store = fixture.Open();
        Assert.False(store.ReplaceTimetable("2026-1", "2026–2027 第一学期", portal, [nextLecture, lecture], Start.AddHours(1)));
        var before = store.Snapshot();
        var projected = Assert.Single(before.Items, item => item.Timetable?.Occurrence == lecture);
        Assert.Equal(AcademicItemKind.Event, projected.Value.Kind);
        Assert.Equal(AcademicItemStatus.Active, projected.Status);
        Assert.Equal(lecture.Date, projected.Value.Date);
        Assert.Equal(lecture.StartTime, projected.Value.Time);
        Assert.Equal(lecture.EndTime, projected.Value.EndTime);
        Assert.Equal(portal, projected.Timetable!.SourceUrl);
        Assert.Equal(Start, projected.Timetable.ImportedAtUtc);
        Assert.Empty(projected.Sources);
        Assert.Null(store.Snapshot(includeTimetableItems: false).Timetables);
        Assert.Equal(manualId, Assert.Single(store.Snapshot(includeTimetableItems: false).Items).Id);

        Assert.True(store.ReplaceTimetable("2026-1", "2026–2027 第一学期", portal, [lecture], Start.AddHours(2)));
        Assert.Throws<ArgumentException>(() => store.ReplaceTimetable("2026-1", "2026–2027 第一学期", portal, [], Start));
        Assert.Throws<ArgumentException>(() => store.ReplaceTimetable("2026-1", "2026–2027 第一学期",
            "https://nju.edu.cn.example.org/", [lecture], Start));

        var after = fixture.Open().Snapshot();
        Assert.Equal(2, after.Timetables!.Count);
        Assert.Equal(projected.Id, Assert.Single(after.Items, item => item.Timetable?.Occurrence == lecture).Id);
        Assert.Contains(after.Items, item => item.Timetable?.Occurrence == earlier);
        Assert.DoesNotContain(after.Items, item => item.Timetable?.Occurrence == nextLecture);
        Assert.True(Assert.Single(after.Items, item => item.Id == manualId).IsCompleted);
    }

    [Fact]
    public void LegacyRepairMarkerAllowsOnePassUnderTheCurrentVersion()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.SaveManual(null, Assignment("手动保留"));
        Assert.False(store.ApplyScheduleRepairs([Group], []));
        Assert.Null(store.GetScheduleRepairItems([Group]));

        const string account = "10001";
        var (payload, _) = fixture.Archive.ReadAcademicWorkflowState(account);
        var legacy = JsonNode.Parse(payload!)!.AsObject();
        Assert.True(legacy.Remove("ScheduleRepairVersion"));
        fixture.Archive.WriteAcademicWorkflowState(account, payload, legacy.ToJsonString(), [], []);

        store = fixture.Open();
        Assert.Empty(store.GetScheduleRepairItems([Group])!);
        Assert.False(store.ApplyScheduleRepairs([Group], []));
        Assert.Null(fixture.Open().GetScheduleRepairItems([Group]));
        Assert.Equal("手动保留", Assert.Single(store.Snapshot().Items).Value.Title);
    }

    [Fact]
    public void AnAuthorizationChangeDoesNotRerunCompletedScheduleMigration()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        Assert.False(store.ApplyScheduleRepairs([Group], []));
        store.Enable([Group, OtherGroup], Start);
        const string evidence = "夜间观测时间为11月13日23:30至次日00:30。";
        var candidate = new AcademicCandidate("夜间观测", AcademicItemKind.Event, evidence,
            Date: new(2026, 11, 13), Time: new(23, 30));
        Process(store, "new-observation", Start.AddMinutes(1), candidate, OtherGroup);
        var saved = Assert.Single(store.Snapshot().Items);
        Assert.Null(store.GetScheduleRepairItems([Group, OtherGroup]));
        Assert.False(store.ApplyScheduleRepairs([Group, OtherGroup],
            [(saved, candidate with { Date = null, Time = null })]));
        Assert.Equal(candidate, Assert.Single(fixture.Open().Snapshot().Items).Value);
    }

    [Fact]
    public void PreviousRecipientNeedsNewConsentWithoutLosingQueuedOrImportedItems()
    {
        const string account = "10001";
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        store.SeedPreview([], store.Snapshot().AuthorizationVersion);
        store.ConfirmPreview();
        store.SaveManual(null, Assignment("本地事项"));
        store.Enqueue(Source("queued", Start.AddMinutes(1)));
        var (payload, _) = fixture.Archive.ReadAcademicWorkflowState(account);
        var legacy = JsonNode.Parse(payload!)!.AsObject();
        Assert.True(legacy.Remove("Recipient"));
        fixture.Archive.WriteAcademicWorkflowState(account, payload, legacy.ToJsonString(), [], []);

        var reopened = fixture.Open();
        Assert.True(reopened.Snapshot().RequiresProviderAuthorization);
        Assert.Empty(reopened.GetDueJobs(Start.AddHours(1), 12));
        Assert.Equal("本地事项", Assert.Single(reopened.Snapshot().Items).Value.Title);
        Assert.Equal(1, reopened.Snapshot().Pending);

        reopened.Enable([Group], Start.AddHours(1));
        Assert.False(reopened.Snapshot().RequiresProviderAuthorization);
        Assert.True(reopened.Snapshot().PreviewConfirmed);
        Assert.Equal("queued", Assert.Single(reopened.GetDueJobs(Start.AddHours(1), 12)).Source.MessageId);
    }

    [Fact]
    public void InitialPreviewIsDurableAndImportsOnceWhileLiveMessagesGoFirst()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        Assert.False(store.Snapshot().PreviewSeeded);
        Assert.Throws<InvalidOperationException>(store.ConfirmPreview);
        Assert.True(store.SeedPreview([Source("old", Start.AddDays(-1)), Source("too-old", Start.AddDays(-8)),
            Source("other", Start.AddDays(-1), OtherGroup), Source("future", Start.AddSeconds(1))],
            store.Snapshot().AuthorizationVersion));
        Assert.True(store.Enqueue(Source("live", Start.AddSeconds(1))));
        Assert.False(store.Enqueue(Source("live", Start.AddSeconds(1))));
        Assert.Equal(1, store.Snapshot().PreviewPending);
        Assert.Equal("live", store.GetDueJobs(Start.AddMinutes(1), 2)[0].Source.MessageId);

        store = fixture.Open();
        var jobs = store.GetDueJobs(Start.AddMinutes(1), 2);
        store.ApplyBatch([(jobs[0], [Assignment("阅读讲义")]), (jobs[1], [Assignment("提交习题")])], Start.AddMinutes(1));
        Assert.Equal(0, store.Snapshot().Pending);
        Assert.Contains(store.Snapshot().Items, item => item.Value.Title == "阅读讲义" && item.Status == AcademicItemStatus.Active);
        Assert.Contains(store.Snapshot().Items, item => item.Value.Title == "提交习题" && item.Status == AcademicItemStatus.Preview);

        store = fixture.Open();
        store.ConfirmPreview();
        store.ConfirmPreview();
        Assert.True(store.Snapshot().PreviewConfirmed);
        Assert.All(store.Snapshot().Items, item => Assert.Equal(AcademicItemStatus.Active, item.Status));
        Assert.Equal(2, store.Snapshot().Items.Count);
        Assert.False(store.Enqueue(Source("live", Start.AddSeconds(1))));
        Assert.Throws<InvalidOperationException>(() => new AcademicWorkflowStore(fixture.Archive, "10005"));
    }

    [Fact]
    public void StoredScheduleRepairPersistsWithoutImportingPreviewOrEditingManualItems()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        store.SeedPreview([Source("preview", Start.AddHours(-1))], store.Snapshot().AuthorizationVersion);
        var job = Assert.Single(store.GetDueJobs(Start, 2));
        store.Apply(job, [Assignment("填写报名表") with { NeedsReview = true }], Start);
        store.SaveManual(null, Assignment("手动待办"));

        var original = Assert.Single(store.GetScheduleRepairItems([Group])!);
        Assert.Equal("填写报名表", original.Value.Title);
        var date = new DateOnly(2026, 11, 10);
        Assert.True(store.ApplyScheduleRepairs([Group], [(original, original.Value with { Date = date })]));

        store = fixture.Open();
        var items = store.Snapshot().Items;
        var preview = Assert.Single(items, item => item.Status == AcademicItemStatus.Preview);
        Assert.Equal(date, preview.Value.Date);
        Assert.True(preview.Value.NeedsReview);
        Assert.Null(Assert.Single(items, item => item.IsManual).Value.Date);
        Assert.False(store.Snapshot().PreviewConfirmed);
        Assert.Null(store.GetScheduleRepairItems([Group]));
    }

    [Fact]
    public void RetryAndPauseSurviveReopeningAndRevokeInFlightJobs()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group, OtherGroup], Start);
        var generation = store.Snapshot().AuthorizationVersion;
        Assert.True(store.Enqueue(Source("retry", Start)));
        Assert.True(store.Enqueue(Source("removed", Start.AddSeconds(1), OtherGroup)));
        var started = store.GetDueJobs(Start, 2)[0];
        store.Retry(started, Start);
        store.Disable();
        store.Apply(started, [Assignment("不会写入")], Start);

        store = fixture.Open();
        Assert.False(store.Snapshot().Enabled);
        Assert.Empty(store.Snapshot().Items);
        Assert.Empty(store.GetDueJobs(Start.AddHours(1), 2));
        store.Enable([Group], Start.AddHours(1));
        Assert.Equal(Start, store.Snapshot().EnabledAtUtc);
        Assert.False(store.SeedPreview([], generation));
        Assert.True(store.SeedPreview([], store.Snapshot().AuthorizationVersion));
        Assert.Equal(1, store.Snapshot().Pending);
        Assert.Empty(store.GetDueJobs(Start.AddSeconds(1), 2));
        store.RetryPending(Start.AddSeconds(1));
        var resumed = Assert.Single(store.GetDueJobs(Start.AddSeconds(1), 2));
        Assert.Equal(1, resumed.Attempts);
        store.Apply(started, [Assignment("旧授权不会写入")], Start);
        store.Apply(resumed, [Assignment("读取课程讲义")], Start);
        Assert.Equal("读取课程讲义", Assert.Single(store.Snapshot().Items).Value.Title);
    }

    [Fact]
    public void TargetedRetryQueuesOnlyVisibleFailuresWaitingForManualRetry()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group, OtherGroup], Start);
        Assert.True(store.Enqueue(Source("visible-failed", Start)));
        Assert.True(store.Enqueue(Source("hidden-failed", Start, OtherGroup)));

        var now = Start;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            now = now.AddHours(1);
            var due = store.GetDueJobs(now, 5);
            Assert.Equal(2, due.Count);
            foreach (var job in due) store.Retry(job, now);
        }

        now = now.AddHours(1);
        Assert.True(store.Enqueue(Source("automatic-retry", now)));
        store.Retry(Assert.Single(store.GetDueJobs(now, 5)), now);
        Assert.True(store.Enqueue(Source("fresh", now)));

        Assert.Equal(1, store.QueueFailedNotificationRetries(new HashSet<string> { Group }, now));
        Assert.Equal(0, store.QueueFailedNotificationRetries(new HashSet<string> { Group }, now));
        Assert.Equal(0, store.Snapshot(availableGroupIds: new HashSet<string> { Group }).Failed);
        Assert.Equal(1, store.Snapshot(availableGroupIds: new HashSet<string> { OtherGroup }).Failed);

        var jobs = store.GetDueJobs(now, 5);
        Assert.Equal(2, jobs.Count);
        Assert.True(Assert.Single(jobs, job => job.Source.MessageId == "visible-failed").ManualRetryGranted);
        Assert.False(Assert.Single(jobs, job => job.Source.MessageId == "fresh").ManualRetryGranted);
    }

    [Fact]
    public void RepeatedFailuresStopAutomaticRetryUntilUserRestartsTheJob()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        Assert.True(store.SeedPreview([Source("failing", Start.AddMinutes(-1))], store.Snapshot().AuthorizationVersion));
        var now = Start;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var job = Assert.Single(store.GetDueJobs(now, 1));
            Assert.Equal(attempt, job.Attempts);
            store.Retry(job, now);
            now = now.AddMinutes(1);
        }
        var reopened = fixture.Open();
        Assert.Empty(reopened.GetDueJobs(now, 1));
        Assert.Equal(1, reopened.Snapshot().Failed);
        Assert.Equal(1, reopened.Snapshot().PreviewFailures);
        Assert.Null(reopened.Snapshot().NextAttemptUtc);
        reopened.RetryPending(now);
        Assert.Equal(0, reopened.Snapshot().Failed);
        var granted = Assert.Single(reopened.GetDueJobs(now, 1));
        Assert.Equal(3, granted.Attempts);
        var started = Assert.Single(reopened.BeginOfficialAttempts([granted], now));
        Assert.Empty(reopened.BeginOfficialAttempts([granted], now));
        reopened.RetryPending(now);
        reopened.FinishOfficialAttempts([started], now);
        Assert.Empty(fixture.Open().GetDueJobs(now.AddDays(1), 2));
    }

    [Fact]
    public void ExhaustedNoticeWaitsAcrossReopensWhileAnotherGroupAndOneManualAttemptCanComplete()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group, OtherGroup], Start);
        var failed = Source("exhausted", Start);
        Assert.True(store.Enqueue(failed));
        for (var count = 1; count <= 3; count++)
        {
            var now = Start.AddHours(count);
            var due = Assert.Single(store.GetDueJobs(now, 5));
            var inFlight = Assert.Single(store.BeginOfficialAttempts([due], now));
            Assert.Equal(count, inFlight.Attempts);
            Assert.Empty(store.GetDueJobs(now, 5));
            // Simulate closing the app after dispatch; the call was already made.
            store = fixture.Open();
        }
        var later = Start.AddDays(1);
        Assert.False(store.Enqueue(failed));
        Assert.True(store.Enqueue(Source("fresh", later, OtherGroup)));
        var fresh = Assert.Single(store.GetDueJobs(later, 5));
        Assert.Equal("fresh", fresh.Source.MessageId);
        store.Apply(Assert.Single(store.BeginOfficialAttempts([fresh], later)), [], later);
        var message = new[] { (failed.MessageId, failed.SentAtUtc) };
        Assert.Equal(1, store.ReenqueueOfficialMessagesForRetry(Group, "学业", message, later, failedRun: true));
        Assert.Equal(0, store.ReenqueueOfficialMessagesForRetry(Group, "学业", message, later, failedRun: true));
        var manual = Assert.Single(store.BeginOfficialAttempts(store.GetDueJobs(later, 1), later));
        Assert.Equal(0, store.ReenqueueOfficialMessagesForRetry(Group, "学业", message, later, failedRun: true));
        store.FinishOfficialAttempts([manual], later);
        Assert.Empty(fixture.Open().GetDueJobs(later.AddDays(1), 5));
        store = fixture.Open();
        store.RetryPending(later);
        var last = Assert.Single(store.BeginOfficialAttempts(store.GetDueJobs(later, 1), later));
        store.Apply(last, [], later);
        Assert.Equal(0, fixture.Open().Snapshot().Pending);
    }

    [Fact]
    public void EarlyManualRetryConsumesOneClickWithoutResettingOrSpendingRemainingAutomaticAttempts()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var source = Source("early-manual", Start);
        Assert.True(store.Enqueue(source));
        var first = Assert.Single(store.BeginOfficialAttempts(store.GetDueJobs(Start, 1), Start));
        store.FinishOfficialAttempts([first], Start);
        var later = Start.AddHours(1);
        var staleTimer = Assert.Single(store.GetDueJobs(later, 1));
        store.RetryPending(later);
        Assert.Empty(store.BeginOfficialAttempts([staleTimer], later));
        var manual = Assert.Single(store.BeginOfficialAttempts(store.GetDueJobs(later, 1), later));
        Assert.Equal(1, manual.Attempts);
        store.FinishOfficialAttempts([manual], later);
        store = fixture.Open();
        Assert.Empty(store.GetDueJobs(later.AddDays(1), 1));
        store.RetryPending(later);
        var again = Assert.Single(store.BeginOfficialAttempts(store.GetDueJobs(later, 1), later));
        Assert.Equal(1, again.Attempts);
        // Restart immediately after dispatch, before receiving a response.
        Assert.Empty(fixture.Open().GetDueJobs(later.AddDays(1), 1));
    }

    [Fact]
    public void SourceRetryBudgetAndManualOwnershipSurviveChangesBetweenOfficialAndCommunity()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group, OtherGroup], Start);
        var source = Source("mode-change", Start);
        Assert.True(store.Enqueue(source));
        var first = Assert.Single(store.BeginOfficialAttempts(store.GetDueJobs(Start, 1), Start));
        store.FinishOfficialAttempts([first], Start);
        store.Enable([OtherGroup], Start);
        store.SetCommunityScope([Group], Start);
        var later = Start.AddHours(1);
        var periodic = source with { IsCommunity = true };
        var communityVersion = store.Snapshot().CommunityAuthorizationVersion;
        Assert.True(store.TryBeginCommunityAttempt(communityVersion, [periodic], later));
        store.FailCommunityAttempt([periodic], later);
        Assert.Equal(2, store.ReadSourceAttemptState(source)!.AutomaticAttempts);
        store.Enable([Group, OtherGroup], later);
        Assert.True(store.Enqueue(source));
        later = later.AddHours(1);
        var resumed = Assert.Single(store.GetDueJobs(later, 1));
        Assert.Equal(2, resumed.Attempts);
        store.RetryPending(later);
        Assert.Empty(store.BeginOfficialAttempts([resumed], later));
        var manual = Assert.Single(store.BeginOfficialAttempts(store.GetDueJobs(later, 1), later));
        Assert.Equal(2, manual.Attempts);
        store.FinishOfficialAttempts([manual], later);
        store.Enable([OtherGroup], later);
        store.SetCommunityScope([Group], later);
        store = fixture.Open();
        Assert.Null(store.ReadDueCommunityAttempt(later.AddDays(1), new HashSet<string> { Group }));
        Assert.Equal(1, store.QueueCommunityManualRetry(Group, "通知", [(source.MessageId, source.SentAtUtc)], later));
        communityVersion = store.Snapshot().CommunityAuthorizationVersion;
        Assert.True(store.TryBeginCommunityAttempt(communityVersion, [periodic], later));
        Assert.True(store.TryApplyCommunityRetryBatch(communityVersion, Group, later, [(periodic, Array.Empty<AcademicCandidate>())]));
        store.Enable([Group, OtherGroup], later);
        Assert.False(store.Enqueue(source));
    }

    [Fact]
    public void RefreshCannotReadAnExhaustedSourceThroughAnEarlierSavedItem()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var source = Source("original", Start.AddMinutes(1));
        Process(store, source.MessageId, source.SentAtUtc, Assignment("第一次已生成的作业"));
        var initialVersion = store.Snapshot().AuthorizationVersion;
        store.StartResummary(initialVersion, force: true);
        Assert.Single(store.GetResummaryBatch(new HashSet<string> { Group }, initialVersion, 6).Targets);
        Assert.Equal(1, store.ReenqueueOfficialMessagesForRetry(Group, "通知", [(source.MessageId, source.SentAtUtc)], Start));
        var now = Start.AddHours(1);
        var sent = Assert.Single(store.BeginOfficialAttempts(store.GetDueJobs(now, 1), now));
        store.FinishOfficialAttempts([sent], now);
        var reopened = fixture.Open();
        var version = reopened.Snapshot().AuthorizationVersion;
        reopened.StartResummary(version, force: true);
        Assert.Empty(reopened.GetResummaryBatch(new HashSet<string> { Group }, version, 6).Targets);
        Assert.Equal(1, reopened.Snapshot().Failed);
    }

    [Fact]
    public void LegacyJobsRecoverCompletedAttemptsFromMatchingGroupAndStopAtThree()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group, OtherGroup], Start);
        foreach (var id in new[] { "limited", "succeeded", "other-group" }) Assert.True(store.Enqueue(Source(id, Start)));
        for (var number = 1; number <= 3; number++)
        {
            var time = Start.AddMinutes(number);
            var entries = new[] { "limited", "succeeded" }.Select(id => new AcademicProcessingRunEntry(id, Start, null,
                id, AcademicProcessingEntryOutcome.Failed, null, [])).ToArray();
            store.RecordProcessingRun(new($"failed-{number}", time, time, AcademicProcessingRunMode.Official,
                Group, "通知", null, AcademicProcessingRunStatus.Failed, 2, 0, 0, 0, 0, "失败", entries));
            store.RecordProcessingRun(new($"other-{number}", time, time, AcademicProcessingRunMode.Official,
                OtherGroup, "其他", null, AcademicProcessingRunStatus.Failed, 1, 0, 0, 0, 0, "失败",
                [new("other-group", Start, null, "", AcademicProcessingEntryOutcome.Failed, null, [])]));
        }
        var end = Start.AddHours(1);
        var done = Assert.Single(store.GetDueJobs(end, 4), job => job.Source.MessageId == "succeeded");
        store.Apply(done, [], end);
        var (payload, rows) = fixture.Archive.ReadAcademicWorkflowState("10001");
        var legacyRows = rows.Where(row => row.PendingPayload is not null).Select(row =>
        {
            var json = JsonNode.Parse(row.PendingPayload!)!.AsObject();
            json.Remove("TracksAttempts");
            return row with { PendingPayload = json.ToJsonString() };
        }).ToArray();
        fixture.Archive.WriteAcademicWorkflowState("10001", payload, payload!, legacyRows, []);
        var recovered = fixture.Open();
        Assert.Equal(1, recovered.Snapshot().Failed);
        Assert.Equal("other-group", Assert.Single(recovered.GetDueJobs(end, 5)).Source.MessageId);
        Assert.False(recovered.Enqueue(Source("succeeded", Start)));
    }

    [Fact]
    public void OneProviderWithDifferentAccountStampsResumesOnlyTheUnaffectedLogin()
    {
        using var fixture = new Fixture();
        var now = DateTimeOffset.UtcNow;
        var until = now.AddHours(4);
        var store = fixture.Open();
        store.Enable([Group], now);
        store.SelectAcademicAccountStamp(false, "AA11");
        Assert.True(store.Enqueue(Source("account-limited", now)));
        var sent = Assert.Single(store.BeginOfficialAttempts(store.GetDueJobs(now, 1), now));
        store.ObserveAcademicServiceHold(until);
        store.FinishOfficialAttempts([sent], now, waitingForAccount: true);
        Assert.Empty(store.GetDueJobs(now, 1));
        Assert.Equal(until, store.ReadAcademicServiceHoldUtc(now));
        store.SelectAcademicAccountStamp(false, "BB22");
        Assert.Null(store.ReadAcademicServiceHoldUtc(now));
        var restored = Assert.Single(store.GetDueJobs(now, 1));
        Assert.Equal(1, restored.Attempts);
        store.ObserveAcademicServiceHold(now.AddHours(1));
        store = fixture.Open();
        Assert.Equal(until, store.ReadAcademicServiceHoldUtc(now));
        store.SelectAcademicAccountStamp(false, "BB22");
        Assert.Equal(now.AddHours(1), store.ReadAcademicServiceHoldUtc(now));
        store.SelectAcademicAccountStamp(false, "AA11");
        Assert.Equal(until, store.ReadAcademicServiceHoldUtc(now));
        store.SelectProviderRecipient(true, true);
        store.SelectAcademicAccountStamp(true, "AA11");
        Assert.Null(store.ReadAcademicServiceHoldUtc(now));
    }

    [Fact]
    public void AccountCooldownRetainsIntakeAndExhaustedMessagesAndIsScopedToItsProvider()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var now = DateTimeOffset.UtcNow;
        var until = now.AddHours(2);
        store.Enable([Group, OtherGroup], now);
        var first = Source("first", now);
        Assert.True(store.Enqueue(first));
        var inFlight = Assert.Single(store.BeginOfficialAttempts(store.GetDueJobs(now, 10), now));
        store.ObserveAcademicServiceHold(until);
        store.FinishOfficialAttempts([inFlight], now, until);
        Assert.True(store.Enqueue(Source("other", now, OtherGroup)));
        store.RetryPending(now);
        store = fixture.Open();
        Assert.Equal(until, store.Snapshot().ServiceRetryAtUtc);
        Assert.Empty(store.GetDueJobs(until.AddSeconds(-1), 10));
        store.SelectProviderRecipient(useQwen: true, authorizeExistingScope: true);
        Assert.Null(store.ReadAcademicServiceHoldUtc(now));
        Assert.Contains(store.GetDueJobs(now, 10), job => job.Source.MessageId == "other" && job.Attempts == 0);
        store.SelectProviderRecipient(useQwen: false, authorizeExistingScope: true);
        Assert.Equal(until, store.ReadAcademicServiceHoldUtc(now));
        Assert.Null(store.ReadAcademicServiceHoldUtc(until));
        var ready = store.GetDueJobs(until, 10);
        Assert.Equal(2, ready.Count);
        Assert.Equal(1, Assert.Single(ready, job => job.Source.MessageId == "first").Attempts);
    }

    [Fact]
    public void RepostsMergeAndReviewProtectsManualEditsWhilePreservingOriginalEvidence()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group, OtherGroup], Start);
        var exam = new AcademicCandidate("期中考试", AcademicItemKind.Event, "本课程期中考试周四下午两点", Course: "线性代数",
            Date: new(2026, 11, 12), Time: new(14, 0));
        Process(store, "first", Start, exam);
        Process(store, "repost", Start.AddSeconds(1), exam, OtherGroup);
        var original = Assert.Single(store.Snapshot().Items);
        Assert.Equal(2, original.Sources.Count);
        store.SaveManual(original.Id, exam with { Location = "教 102" });
        Process(store, "possible", Start.AddSeconds(2), exam with
        {
            Date = new(2026, 11, 13), Change = AcademicChange.Update, NeedsReview = true, Evidence = "听说期中考试可能改期"
        });
        var review = Assert.Single(store.Snapshot().Items, item => item.Status == AcademicItemStatus.Review);
        Assert.Equal(original.Id, review.TargetItemId);
        Assert.Equal(exam.Date, Assert.Single(store.Snapshot().Items, item => item.Status == AcademicItemStatus.Active).Value.Date);
        store.Approve(review.Id);
        var confirmed = Assert.Single(store.Snapshot().Items);
        Assert.Equal(exam.Date, Assert.Single(confirmed.GetCalendarItems()).Value.Date);
        var scheduleChoice = Assert.Single(confirmed.UserScheduleUpdates ?? []);
        Assert.True(scheduleChoice.CanAdopt);
        Assert.Equal(review.Value.Date, scheduleChoice.Current.Date);
        store.AdoptUserScheduleUpdate(confirmed.Id, scheduleChoice.Key);
        var revised = Assert.Single(store.Snapshot().Items);
        Assert.Equal(original.Id, revised.Id);
        Assert.Equal(review.Value.Date, revised.Value.Date);
        Assert.Equal("教 102", revised.Value.Location);
        Assert.Contains(revised.PreviousValues!, revision => revision.Value.Date == exam.Date);
        Assert.Contains(revised.Sources, source => source.MessageId == "first");
        store.Dismiss(revised.Id);
        Assert.Equal(AcademicItemStatus.Dismissed, Assert.Single(fixture.Open().Snapshot().Items).Status);
    }

    [Fact]
    public void AmbiguousPreviewItemsRemainForReviewAndManualTasksCanComplete()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var source = Source("earlier", Start.AddHours(-1));
        Assert.True(store.SeedPreview([source], store.Snapshot().AuthorizationVersion));
        store.Apply(Assert.Single(store.GetDueJobs(Start, 5)),
            [Assignment("提交小队分工表"), Assignment("报名辅导") with { NeedsReview = true }], Start);
        store.ConfirmPreview();
        var active = Assert.Single(store.Snapshot().Items, item => item.Status == AcademicItemStatus.Active);
        Assert.Null(active.Value.Date);
        Assert.Equal("报名辅导", Assert.Single(store.Snapshot().Items, item => item.Status == AcademicItemStatus.Review).Value.Title);
        store.SetCompleted(active.Id, true);
        store.SaveManual(null, Assignment("整理课堂笔记") with { Evidence = "" });
        var reopened = fixture.Open().Snapshot();
        Assert.True(Assert.Single(reopened.Items, item => item.Id == active.Id).IsCompleted);
        Assert.Empty(Assert.Single(reopened.Items, item => item.IsManual).Sources);
    }

    [Fact]
    public void OnlyTheSameKnownPublisherInTheSameGroupCanAutomaticallyChangeAnExistingEvent()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group, OtherGroup], Start);
        store.SaveAdvancedOptions(AcademicAdvancedOptions.Default with { ChangePublisher = AcademicChangePublisher.SamePublisher });
        var publisher = new string('A', 64);
        var otherPublisher = new string('B', 64);
        var exam = new AcademicCandidate("期中考试", AcademicItemKind.Event, "期中考试在周四举行", Course: "线性代数",
            Date: new(2026, 11, 12));
        var update = exam with { Date = new(2026, 11, 13), Evidence = "期中考试改为周五", Change = AcademicChange.Update };
        Process(store, "original", Start, exam, publisher: publisher);
        var id = Assert.Single(store.Snapshot().Items).Id;
        Process(store, "other-publisher", Start.AddSeconds(1), update, publisher: otherPublisher);
        Process(store, "other-group", Start.AddSeconds(2), update, group: OtherGroup, publisher: publisher);
        Process(store, "unknown", Start.AddSeconds(3), update);
        var review = Assert.Single(store.Snapshot().Items, item => item.Status == AcademicItemStatus.Review);
        Assert.Equal(3, review.Sources.Count);
        Assert.Equal(exam.Date, Assert.Single(store.Snapshot().Items, item => item.Status == AcademicItemStatus.Active).Value.Date);

        Process(store, "confirmed", Start.AddSeconds(4), update, publisher: publisher);
        var revised = Assert.Single(store.Snapshot().Items, item => item.Status == AcademicItemStatus.Active);
        Assert.Equal(id, revised.Id);
        Assert.Equal(update.Date, revised.Value.Date);
        Assert.Equal("original", Assert.Single(revised.PreviousValues!).Source!.MessageId);
        Process(store, "cancelled", Start.AddSeconds(5),
            exam with { Evidence = "取消期中考试", Change = AcademicChange.Cancel }, publisher: publisher);
        Assert.Equal(id, Assert.Single(fixture.Open().Snapshot().Items, item => item.Status == AcademicItemStatus.Cancelled).Id);
    }

    [Fact]
    public void OfficialRepostReusesVerifiedActivityDespiteDifferentDisplayTextAndKeepsItsPlacement()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group, OtherGroup], Start);
        var original = OfficialLibraryNotice();
        Process(store, "library-direct", Start.AddMinutes(1), original);
        var first = Assert.Single(store.Snapshot().Items);
        store.SetItemDisposition(first.Id, AcademicItemDisposition.Held);
        store.PlaceHeldItem(first.Id, new(2026, 11, 24), new(9, 15));

        Process(store, "library-repost", Start.AddMinutes(2), OfficialLibraryRepost(), OtherGroup);
        var saved = Assert.Single(fixture.Open().Snapshot().Items);
        Assert.Equal(first.Id, saved.Id);
        Assert.Equal(original.Evidence, saved.Value.Evidence);
        Assert.Equal(AcademicItemDisposition.Held, saved.GetDisposition());
        Assert.Equal(new TimeOnly(9, 15), saved.GetCalendarItem()!.Value.Time);
        Assert.Equal(new[] { "library-direct", "library-repost" }, saved.Sources.Select(source => source.MessageId));
    }

    [Fact]
    public void OfficialRepostCanSupplyMissingVenueOnlyWhenBothShareItsGroundedClaim()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group, OtherGroup], Start);
        const string evidence = "11月24日（星期二）全天一楼古籍室面向本科生暂停图书外借。";
        var original = OfficialLibraryNotice() with { Evidence = evidence };
        var repost = OfficialLibraryRepost() with { Evidence = evidence, Location = "一楼古籍室" };
        Process(store, "library-direct", Start.AddMinutes(1), original);
        Process(store, "library-repost", Start.AddMinutes(2), repost, OtherGroup);
        var saved = Assert.Single(fixture.Open().Snapshot().Items);
        Assert.Equal("一楼古籍室", saved.Value.Location);
        Assert.Equal(2, saved.Sources.Count);
    }

    [Theory]
    [InlineData("audience")]
    [InlineData("venue")]
    [InlineData("phase")]
    [InlineData("action")]
    public void MatchingOfficialDateAndQuoteDoNotCollapseDistinctActivities(string difference)
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group, OtherGroup], Start);
        var first = OfficialLibraryNotice();
        var second = difference switch
        {
            "audience" => OfficialLibraryRepost() with { Audience = "教职工" },
            "venue" => OfficialLibraryRepost() with { Location = "北区图书馆" },
            "phase" => OfficialLibraryRepost() with { DateRole = AcademicDateRole.Deadline },
            _ => OfficialLibraryRepost() with { Title = "清理阅览室", DisplayTitle = null, Evidence = first.Evidence }
        };
        Process(store, "library-direct", Start.AddMinutes(1), first);
        Process(store, "separate-reading-room", Start.AddMinutes(2), second, OtherGroup);
        Assert.Equal(2, fixture.Open().Snapshot().Items.Count);
    }

    [Fact]
    public void LegacyRepairJoinsOnlyUntouchedOfficialDuplicatesAndKeepsExistingDecisions()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group, OtherGroup], Start);
        var original = OfficialLibraryNotice();
        var repost = OfficialLibraryRepost();
        Process(store, "library-direct", Start.AddMinutes(1), original);
        var originalId = Assert.Single(store.Snapshot().Items).Id;
        Process(store, "library-legacy-repost", Start.AddMinutes(2), repost with
        {
            Evidence = "11月24日上午调整借阅日程，全天向有关读者通知。"
        }, OtherGroup);
        Process(store, "library-protected", Start.AddMinutes(3), repost with
        {
            Title = "临时业务调整", DisplayTitle = null, Evidence = "11月24日全天仅提供馆内阅读。"
        }, OtherGroup);
        var protectedItem = Assert.Single(store.Snapshot().Items, item => item.Value.Title == "临时业务调整");
        store.SetItemDisposition(protectedItem.Id, AcademicItemDisposition.Read);

        const string account = "10001";
        var (payload, _) = fixture.Archive.ReadAcademicWorkflowState(account);
        var legacy = JsonNode.Parse(payload!)!.AsObject();
        legacy["ScheduleRepairVersion"] = 8;
        legacy["ScheduleRepairGroups"] = new JsonArray(JsonValue.Create(Group), JsonValue.Create(OtherGroup));
        foreach (var entry in legacy["Items"]!.AsArray().OfType<JsonObject>().Where(item => item["Id"]!.GetValue<string>() != originalId))
        {
            entry["Value"]!["Evidence"] = repost.Evidence;
            entry["Value"]!["Title"] = repost.Title;
        }
        fixture.Archive.WriteAcademicWorkflowState(account, payload, legacy.ToJsonString(), [], []);

        store = fixture.Open();
        Assert.Empty(store.GetScheduleRepairItems([Group, OtherGroup])!);
        Assert.True(store.ApplyScheduleRepairs([Group, OtherGroup], []));
        var repaired = fixture.Open().Snapshot().Items;
        Assert.Equal(2, repaired.Count);
        var joined = Assert.Single(repaired, item => item.Id == originalId);
        Assert.Equal(AcademicItemDisposition.Pending, joined.GetDisposition());
        Assert.Equal(new[] { "library-direct", "library-legacy-repost" }, joined.Sources.Select(source => source.MessageId));
        var decision = Assert.Single(repaired, item => item.Id == protectedItem.Id);
        Assert.Equal(AcademicItemDisposition.Read, decision.GetDisposition());
        Assert.Single(decision.Sources);
    }

    [Fact]
    public void SnapshotCachesVerifiedExamScheduleQuoteAcrossRepeatedCalls()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var conversation = new QqAiAssistant.Contracts.Messages.ConversationRef("10001", QqAiAssistant.Contracts.Messages.ConversationKind.Group, Group);
        var scopeKey = conversation.ScopeKey;
        store.Enable([scopeKey], Start);
        var examSent = Start.AddMinutes(1);
        var examIdentity = QqAiAssistant.Contracts.Messages.MessageIdentity.CreateStableNative(scopeKey, "exam-quote-1");
        var examQuote = "线性代数期中考试于11月12日14:30开始";
        var canonical = new QqAiAssistant.Contracts.Messages.CanonicalMessage(
            examIdentity, scopeKey, "学业测试群", "teacher", "任课老师", examSent, examSent, examSent,
            [new QqAiAssistant.Contracts.Messages.MessageElement(0, QqAiAssistant.Contracts.Messages.MessageElementKind.Text, examQuote)],
            conversation);
        var observation = new QqAiAssistant.Contracts.Messages.MessageObservation(
            "obs-exam-quote-1", canonical.MessageId, QqAiAssistant.Contracts.Messages.MessageSourceType.NapCatRealtime,
            "batch-exam-1", "exam-quote-1", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(examQuote))).ToLowerInvariant(),
            "synthetic/v1", "synthetic/1",
            new QqAiAssistant.Contracts.Messages.SourceTimestampMetadata(examSent.ToString("O"),
                QqAiAssistant.Contracts.Messages.SourceTimestampKind.Iso8601,
                QqAiAssistant.Contracts.Messages.SourceTimeZoneStatus.ExplicitOffset, 0, 7), [], examSent);
        fixture.Archive.Ingest([new(canonical, observation)]);

        Process(store, canonical.MessageId, examSent, new("线性代数期中考试", AcademicItemKind.Event, examQuote,
            Course: "线性代数", Date: new(2026, 11, 12), Time: new(14, 30), DateRole: AcademicDateRole.Start), scopeKey);
        Process(store, "exam-seat-task-1", Start.AddMinutes(2),
            new("查看考试安排", AcademicItemKind.Task, "请查看线性代数期中考试座位"), scopeKey);

        var first = Assert.Single(store.Snapshot().Items, item => item.Value.Title == "查看考试安排");
        Assert.Equal(AcademicDateRole.ExamStartCutoff, first.Value.DateRole);
        Assert.Equal(new DateOnly(2026, 11, 12), first.Value.Date);
        Assert.Equal(new TimeOnly(14, 30), first.Value.Time);

        var cacheField = typeof(AcademicWorkflowStore).GetField("_verifiedExamScheduleQuotes",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        var cache = Assert.IsType<HashSet<(string, string, long, string)>>(cacheField?.GetValue(store));
        Assert.Single(cache);

        // Second Snapshot() hits the verified quote cache and produces the exact same projection.
        var second = Assert.Single(store.Snapshot().Items, item => item.Value.Title == "查看考试安排");
        Assert.Equal(first.Value, second.Value);
        Assert.Single(cache);
    }

    private static AcademicCandidate OfficialLibraryNotice() => new("本科生暂停图书外借", AcademicItemKind.Event,
        "11月24日（星期二）全天面向本科生暂停图书外借。", Date: new(2026, 11, 24), Audience: "本科生")
        { ScheduleWording = "全天" };

    private static AcademicCandidate OfficialLibraryRepost() => OfficialLibraryNotice() with
    {
        Title = "图书馆维护期间暂停图书外借，请查阅续借说明",
        DisplayTitle = "图书馆维护期间暂停图书外借",
        DateRole = AcademicDateRole.Start,
        Evidence = "借阅系统将维护。2026年11月24日（周二）全天面向本科生暂停图书外借。"
    };

    private static void Process(AcademicWorkflowStore store, string id, DateTimeOffset sent, AcademicCandidate value,
        string group = Group, string? publisher = null)
    {
        Assert.True(store.Enqueue(Source(id, sent, group) with { PublisherKey = publisher }));
        store.Apply(Assert.Single(store.GetDueJobs(sent, 2)), [value], sent);
    }

    private static AcademicSource Source(string id, DateTimeOffset sent, string group = Group) => new(id, group, "学业测试群", sent);

    private static AcademicCandidate Assignment(string title) => new(title, AcademicItemKind.Task, "请" + title);

    [Fact]
    public void ConsecutiveRateLimitFailuresCollapseIntoOneLedgerRowWithoutEvictingValidRuns()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);

        // Seed an earlier succeeded run that must NOT be evicted by repeated rate-limit retries.
        var ok = new AcademicProcessingRunRecord(
            "run-ok-1", Start, Start.AddSeconds(12), AcademicProcessingRunMode.Official,
            Group, "通知群", "gpt-6.1-terra", AcademicProcessingRunStatus.Succeeded,
            1, 1, 0, 0, 0, null,
            [new AcademicProcessingRunEntry("m-ok", Start, "老师", "正常通知", AcademicProcessingEntryOutcome.Created, null, ["小测"])]);
        store.RecordProcessingRun(ok);

        // Record 5 consecutive identical rate-limit failures on the same pending batch.
        var entries = new[]
        {
            new AcademicProcessingRunEntry("m-rl-1", Start.AddMinutes(5), "老师", "通知A", AcademicProcessingEntryOutcome.Failed, "模型请求频率或额度受限，稍后自动重试。", []),
            new AcademicProcessingRunEntry("m-rl-2", Start.AddMinutes(6), "班长", "通知B", AcademicProcessingEntryOutcome.Failed, "模型请求频率或额度受限，稍后自动重试。", [])
        };
        for (var i = 1; i <= 5; i++)
        {
            var t = Start.AddMinutes(10 + i * 5);
            store.RecordProcessingRun(new AcademicProcessingRunRecord(
                $"run-rl-{i}", t, t.AddSeconds(30), AcademicProcessingRunMode.Official,
                Group, "通知群", "gpt-6.1-terra", AcademicProcessingRunStatus.Failed,
                2, 0, 0, 0, 0, "模型请求频率或额度受限，稍后自动重试。", entries));
        }

        // A non-rate-limit failure (e.g. timeout) stays distinct and is NOT collapsed into the rate-limit row.
        var tTimeout = Start.AddMinutes(50);
        store.RecordProcessingRun(new AcademicProcessingRunRecord(
            "run-timeout", tTimeout, tTimeout.AddSeconds(40), AcademicProcessingRunMode.Official,
            Group, "通知群", "gpt-6.1-terra", AcademicProcessingRunStatus.Failed,
            2, 0, 0, 0, 0, "模型响应超时，本批已保留待重试。", entries));

        var reopened = fixture.Open();
        var runs = reopened.ReadProcessingLedger();
        Assert.Equal(3, runs.Count);
        Assert.Equal("run-timeout", runs[0].Id);
        Assert.Equal(0, runs[0].ConsecutiveRepeatCount);

        var merged = runs[1];
        Assert.Equal("run-rl-5", merged.Id);
        Assert.Equal(5, merged.ConsecutiveRepeatCount);
        Assert.Equal(Start.AddMinutes(15), merged.StartedAtUtc);
        Assert.Equal(Start.AddMinutes(35).AddSeconds(30), merged.FinishedAtUtc);

        Assert.Equal("run-ok-1", runs[2].Id);
    }

    private sealed class Fixture : IDisposable
    {
        private const string AccountId = "10001";
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", "academic-workflow-test-" + Guid.NewGuid().ToString("N") + ".db");
        private EncryptedMessageArchive? _archive;
        public EncryptedMessageArchive Archive => _archive ?? throw new InvalidOperationException();

        public AcademicWorkflowStore Open()
        {
            _archive?.Dispose();
            _archive = EncryptedMessageArchive.OpenForTests(_path, _key);
            _archive.BindAccount(AccountId);
            return new(_archive, AccountId);
        }

        public void Dispose()
        {
            _archive?.Dispose();
            CryptographicOperations.ZeroMemory(_key);
            foreach (var suffix in new[] { string.Empty, "-wal", "-shm", "-journal" })
                File.Delete(_path + suffix);
        }
    }
}
