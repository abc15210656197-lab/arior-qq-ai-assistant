using System.Collections.Immutable;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    private bool TryAttachConfirmedCalendarCancellation(List<AcademicItem> items, AcademicItem incoming)
    {
        var value = incoming.Value;
        if (value.Change != AcademicChange.Cancel ||
            (incoming.TargetItemId ?? value.CalendarCancellationTargetId ?? value.SameSavedItemId) is not { } id ||
            incoming.Sources.FirstOrDefault() is not { } source) return false;
        var index = items.FindIndex(item => item.Id == id);
        if (index < 0) return false;
        var target = items[index];
        if (!IsSavedComparisonItem(target, LearningGroups(_state)) || target.IsCompleted) return false;
        if (value.CancelsWholeSchedule == (value.CancelledRegistrationSessionIds is { IsDefaultOrEmpty: false }))
        {
            if (value.CalendarCancellationTargetId is null ||
                !target.GetCalendarItems().Any() && !(source.IsCommunity && IsCommunityOnly(target))) return false;
            AddReview(items, incoming with { Value = value.RequireReview(value.ReviewReason ?? "请核对被取消的活动或场次。") }, target.Id);
            return true;
        }
        if (target.IsManual ||
            value.NeedsReview && !(source.IsCommunity && value.ReviewReason == CommunityChangeReviewReason && value.ModelReason is null))
            return QueueCancellationReview(value.ReviewReason ?? "请核对这条取消通知。");

        var contentSources = target.ContentSources();
        var origin = contentSources.MinBy(prior => prior.SentAtUtc);
        // A community message never changes a card with an official source. On a community-only card it counts when it
        // comes from the card's own publisher, or when the independent review judged another sender's message authoritative.
        var authorized = source.IsCommunity
            ? IsCommunityOnly(target) && (value.ReviewedCommunityAuthority || origin?.GroupId == source.GroupId &&
                  source.PublisherKey is not null && source.PublisherKey == origin.PublisherKey)
            : IsCommunityOnly(target) || HasMatchingPublisher(target, incoming);
        if (!authorized) return QueueCancellationReview("无法核实取消通知来自有权变更原安排的来源。");
        if (target.CalendarCancellations is { IsDefaultOrEmpty: false } history)
        {
            var wholeKey = value.CancelsWholeSchedule ? target.WholeCalendarCancellationKey() : null;
            var matching = history.Where(notice => notice.IsPostponement == value.IsUndatedPostponement).ToArray();
            bool SameMessage(AcademicCalendarCancellation notice) => notice.Citation.Source.GroupId == source.GroupId &&
                notice.Citation.Source.MessageId == source.MessageId;
            var alreadyRecorded = value.CancelsWholeSchedule
                ? matching.Any(notice => (notice.SessionId is null || value.IsUndatedPostponement) && SameMessage(notice) ||
                    notice.SessionId is null && !notice.ReplacementAdopted && (notice.PrimaryScheduleKey ?? notice.Key) == wholeKey)
                : value.CancelledRegistrationSessionIds!.Value.All(id => matching.Any(notice => notice.SessionId == id &&
                    (SameMessage(notice) || !notice.ReplacementAdopted)));
            if (alreadyRecorded)
            {
                items[index] = target with { Sources = MergeSources(target.Sources, incoming.Sources) };
                return true;
            }
        }
        if (contentSources.Any(prior => prior.SentAtUtc > source.SentAtUtc))
            return QueueCancellationReview("原事项有更新的来源，请核对这条较早的取消通知。");

        if (value.CancelsWholeSchedule)
        {
            if (!target.GetCalendarItems().Any())
            {
                if (target.CalendarCancellations is not { IsDefaultOrEmpty: false })
                {
                    if (source.IsCommunity && IsCommunityOnly(target) && !value.IsUndatedPostponement)
                    {
                        var cancelledValue = target.Value.ClearReview() with
                        {
                            Evidence = value.Evidence,
                            Details = value.Details ?? target.Value.Details,
                            ModelUnrelated = null,
                            LearnedRelevance = null,
                            ScheduleWording = null
                        };
                        items[index] = UpdateValue(target, cancelledValue, MergeSources(target.Sources, incoming.Sources), source.SentAtUtc) with
                        {
                            Status = AcademicItemStatus.Cancelled
                        };
                        return true;
                    }
                    return false;
                }
                items[index] = !value.IsUndatedPostponement && RemovedPostponements(target, null).Length > 0
                    ? RecordCalendarCancellation(target, incoming, null)
                    : target with { Sources = MergeSources(target.Sources, incoming.Sources) };
                return true;
            }
            if (value.IsUndatedPostponement && (target.Value.Registration?.GetSessions().Count > 0 ||
                    target.Value.DateRole == AcademicDateRole.Deadline))
            {
                // A postponed activity does not move the deadline for signing up. Each selected
                // occurrence can receive and adopt its own new time.
                foreach (var session in target.GetRegistrationSessions().Where(target.IsRegistrationSessionSelected))
                    target = RecordCalendarCancellation(target, incoming, session);
                items[index] = target with { Sources = MergeSources(target.Sources, incoming.Sources) };
            }
            else
                items[index] = RecordCalendarCancellation(target, incoming, null);
            return true;
        }

        var sessions = target.GetRegistrationSessions().ToLookup(target.RegistrationSessionId, StringComparer.Ordinal);
        var ids = value.CancelledRegistrationSessionIds!.Value;
        if (ids.Any(key => sessions[key].Take(2).Count() != 1))
            return QueueCancellationReview("对应的场次已经变化，请核对当前安排。");
        // A cancelled unselected occurrence is still a source on the signup card, never a reason
        // to disturb the user's other choices or to manufacture a calendar entry.
        foreach (var key in ids.Distinct(StringComparer.Ordinal))
        {
            var session = sessions[key].Single();
            if (target.IsRegistrationSessionSelected(session) || target.CalendarCancellations?.Any(x => x.SessionId == key) == true)
                target = RecordCalendarCancellation(target, incoming, session);
        }
        items[index] = target with { Sources = MergeSources(target.Sources, incoming.Sources) };
        return true;

        bool QueueCancellationReview(string reason)
        {
            AddReview(items, incoming with { Value = value.RequireReview(reason) }, target.Id);
            return true;
        }
    }

    private bool ProtectCalendarFromLegacyCancellation(List<AcademicItem> items, AcademicItem target,
        AcademicItem incoming, bool approved)
    {
        if (!target.GetCalendarItems().Any() && target.CalendarCancellations is not { IsDefaultOrEmpty: false }) return false;
        if (!approved)
        {
            var reason = incoming.Value.ReviewReason ?? (KeepsHeldSchedule(target)
                ? "这项安排已放进周历；按高级选项的设置，取消也需要你确认。"
                : "请核对取消通知对应的周历安排。");
            AddReview(items, incoming with { Value = incoming.Value.RequireReview(reason) }, target.Id);
        }
        else if (incoming.Value.CancelledRegistrationSessionIds is { IsDefaultOrEmpty: false } ids)
        {
            var updated = target with { Sources = MergeSources(target.Sources, incoming.Sources) };
            foreach (var session in target.GetRegistrationSessions().Where(target.IsRegistrationSessionSelected))
                if (ids.Contains(target.RegistrationSessionId(session)))
                    updated = RecordCalendarCancellation(updated, incoming, session);
            items[items.IndexOf(target)] = updated;
        }
        else if ((incoming.Value.CancelsWholeSchedule || target.GetRegistrationSessions().Count <= 1) &&
                 target.GetCalendarItems().Any())
        {
            items[items.IndexOf(target)] = RecordCalendarCancellation(target, incoming, null);
        }
        else
        {
            // Older review rows did not record whether a multi-session cancellation covered the
            // entire event. Approval of that text supplies no authority to remove its siblings.
            items[items.IndexOf(target)] = target with { Sources = MergeSources(target.Sources, incoming.Sources) };
        }
        return true;
    }

    private static AcademicItem RecordCalendarCancellation(AcademicItem target, AcademicItem incoming,
        AcademicRegistrationSession? session)
    {
        var id = session is null ? null : target.RegistrationSessionId(session);
        var oldPrimaryKey = target.WholeCalendarCancellationKey();
        var key = incoming.Value.IsUndatedPostponement ? NewId() : id ?? oldPrimaryKey;
        var notices = target.CalendarCancellations ?? [];
        var sources = MergeSources(target.Sources, incoming.Sources);
        if (notices.Any(notice => notice.Key == key || incoming.Value.IsUndatedPostponement &&
            notice.IsPostponement && !notice.ReplacementAdopted && notice.SessionId == id &&
            (id is not null || notice.PrimaryScheduleKey == oldPrimaryKey))) return target with { Sources = sources };
        var source = incoming.Sources[0];
        var citation = new AcademicScheduleEvidence(source, incoming.Value.Evidence);
        var entries = target.GetCalendarItems().ToArray();
        var withdrawn = !incoming.Value.IsUndatedPostponement &&
            (session is null ? entries.Length == 0 : !target.IsRegistrationSessionSelected(session))
            ? RemovedPostponements(target, id) : [];
        var alreadyRemoved = withdrawn.Length > 0;
        var label = alreadyRemoved
            ? string.Join("、", withdrawn.Select(notice => notice.ScheduleLabel).Distinct())
            : session is null
            ? string.Join("、", entries.Select(row => Describe(row.Value.DisplayTitle ?? row.Value.Title, row.Value.Date, row.Value.Time)).Distinct())
            : Describe(session.Title ?? target.Value.Registration!.ActivityTitle, session.Date, session.Time);
        var groups = alreadyRemoved ? withdrawn.SelectMany(notice => notice.ScheduleGroupIds).Distinct(StringComparer.Ordinal).ToArray() :
            session is not null ? new[] { session.Evidence.Source.GroupId } :
            entries.Select(row => row.Value.ScheduleEvidence?.Source.GroupId ?? target.Sources.MinBy(s => s.SentAtUtc)?.GroupId)
                .OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        ImmutableArray<string> affected = id is not null ? [id] : alreadyRemoved
            ? [.. withdrawn.SelectMany(notice => notice.AffectedSessionIds).Distinct(StringComparer.Ordinal)]
            : target.ConfirmedRegistrationSessionIds ?? [];
        var primary = target.GetCalendarItem();
        var affectsPrimary = withdrawn.Any(notice => notice.IncludesPrimary) || primary is not null && (id is null || target.Value is
            { Kind: AcademicItemKind.Event, Registration: { } registration, DateRole: not AcademicDateRole.Deadline } &&
            registration.GetSessions().Count == 0);
        var notice = new AcademicCalendarCancellation(key, id, label, citation, [.. groups], affected,
            IncludesPrimary: affectsPrimary, ReminderPending: !alreadyRemoved, Removed: alreadyRemoved)
        {
            PrimaryScheduleKey = affectsPrimary ? oldPrimaryKey : null,
            IsPostponement = incoming.Value.IsUndatedPostponement
        };
        var scheduleUpdates = target.UserScheduleUpdates;
        if (scheduleUpdates is { IsDefaultOrEmpty: false } updates)
            scheduleUpdates = updates.Select(update => update.CurrentEvidence.Source.SentAtUtc < source.SentAtUtc &&
                (update.SessionId == id || id is null && update.SessionId is not null && affected.Contains(update.SessionId))
                ? update with { ReminderPending = false, CanAdopt = false } : update).ToImmutableArray();
        return target with { CalendarCancellations = notices.Add(notice), Sources = sources, UserScheduleUpdates = scheduleUpdates };

        static string Describe(string title, DateOnly? date, TimeOnly? time) =>
            string.Join(" ", new[] { title, date?.ToString("yyyy-MM-dd"), time?.ToString("HH:mm") }.Where(part => part is not null));
    }

    private static AcademicCalendarCancellation[] RemovedPostponements(AcademicItem item, string? sessionId) =>
        (item.CalendarCancellations ?? []).Where(notice => notice is { IsPostponement: true, Removed: true, ReplacementAdopted: false } &&
            (sessionId is null || notice.SessionId == sessionId) &&
            (!notice.IncludesPrimary || notice.PrimaryScheduleKey == item.WholeCalendarCancellationKey())).ToArray();

    private static AcademicItem ScopeCalendarCancellations(AcademicItem item, IReadOnlySet<string> groups)
    {
        if (item.CalendarCancellations is not { IsDefaultOrEmpty: false } notices) return item;
        var visible = notices.Where(notice => CanSeeCancellation(notice, groups)).ToImmutableArray();
        return visible.Length == notices.Length ? item : item with
        {
            CalendarCancellations = visible.IsEmpty ? null : visible,
            ScopedPrimaryCalendarRemoved = item.PrimaryCalendarCancellationRemoved()
        };
    }

    private static bool CanSeeCancellation(AcademicCalendarCancellation notice, IReadOnlySet<string>? groups) =>
        groups is null || groups.Contains(notice.Citation.Source.GroupId) && notice.ScheduleGroupIds.All(groups.Contains);

    internal void AcknowledgeCalendarCancellation(string itemId, string key, IReadOnlySet<string>? visibleGroups = null) =>
        ChangeCalendarCancellation(itemId, key, remove: false, visibleGroups);

    internal void RemoveCancelledCalendarItem(string itemId, string key, IReadOnlySet<string>? visibleGroups = null) =>
        ChangeCalendarCancellation(itemId, key, remove: true, visibleGroups);

    private void ChangeCalendarCancellation(string itemId, string key, bool remove, IReadOnlySet<string>? visibleGroups)
    {
        lock (_sync)
        {
            var (items, index) = FindDispositionItem(itemId);
            var item = items[index];
            var notices = item.CalendarCancellations ?? [];
            var notice = notices.FirstOrDefault(entry => entry.Key == key);
            if (notice is null || !CanSeeCancellation(notice, visibleGroups))
                throw new InvalidOperationException("这条取消通知已变化，请刷新后再操作。");
            if (notice.ReplacementAdopted || notice.Removed || !remove && !notice.ReminderPending) return;
            if (remove)
            {
                if (notice.IncludesPrimary && (notice.PrimaryScheduleKey ?? notice.Key) != item.WholeCalendarCancellationKey())
                    throw new InvalidOperationException("周历时间已经调整，请核对当前安排。");
                var selected = item.ConfirmedRegistrationSessionIds ?? [];
                selected = selected.RemoveRange(notice.AffectedSessionIds);
                item = item with { ConfirmedRegistrationSessionIds = selected.IsEmpty ? null : selected };
            }
            items[index] = item with { CalendarCancellations = notices.Replace(notice,
                notice with { ReminderPending = false, Removed = remove }) };
            Persist(_state with { Items = items });
        }
    }
}
