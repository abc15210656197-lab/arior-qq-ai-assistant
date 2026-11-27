using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed record AcademicUserTime(DateOnly? Date, TimeOnly? Time, TimeOnly? EndTime);

public sealed partial record AcademicItem
{
    // Null predates field-level provenance; false is an explicit return to the notice's time.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? UserSetPrimaryTime { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? UserSetPlacementTime { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImmutableArray<string>? UserTimedSessionIds { get; init; }

    [JsonIgnore]
    internal bool HasUnattributedCalendarPlacement => UserSetPlacementTime is null &&
        CalendarPlacement is { PreserveSourceTiming: false } placed && (Value.Date != placed.Date || Value.Time != placed.Time);

    internal AcademicUserTime? UserTimeFor(string? sessionId = null)
    {
        if (sessionId is not null)
        {
            if (UserTimedSessionIds?.Contains(sessionId) != true) return null;
            var slot = GetRegistrationSessions().FirstOrDefault(slot => RegistrationSessionId(slot) == sessionId);
            return slot is null ? null : new(slot.Date, slot.Time, slot.EndTime);
        }

        if (CalendarPlacement is { PreserveSourceTiming: false } placed && UserSetPlacementTime == true)
        {
            // Use the same one-day projection that the calendar displays, including while the card is filed as read.
            var projected = (this with { Disposition = AcademicItemDisposition.Held }).GetCalendarItem()?.Value;
            return new(placed.Date, placed.Time, projected?.EndTime);
        }
        return UserSetPrimaryTime == true && Value.Date is not null ? new(Value.Date, Value.Time, Value.EndTime) : null;
    }

    internal AcademicItem ClearUserTime(string? sessionId = null) =>
        sessionId is null ? this with { UserSetPrimaryTime = false, UserSetPlacementTime = false } : WithSessionUserTime(sessionId, false);

    internal AcademicItem WithSessionUserTime(string id, bool manual)
    {
        var ids = UserTimedSessionIds ?? [];
        if (ids.Contains(id) == manual) return this;
        var updated = manual ? ids.Add(id) : ids.Remove(id);
        return this with { UserTimedSessionIds = updated.IsEmpty ? null : updated };
    }
}

public sealed partial class AcademicWorkflowStore
{
    private static AcademicItem[] RestoreLegacyUserTimes(AcademicWorkflowState state, AcademicItem[] items)
    {
        // Older feedback stores the exact before/after fields of a user edit. Titles, folders,
        // generic revision snapshots, and approving a model suggestion do not identify a time edit.
        var edits = (state.Feedback ?? []).Where(entry => entry is { Action: AcademicFeedbackAction.Edited, After: { } after } &&
                (entry.Before.Date, entry.Before.Time, entry.Before.EndTime) != (after.Date, after.Time, after.EndTime))
            .DistinctBy(entry => entry.ItemId).ToDictionary(entry => entry.ItemId);
        return items.Select(item =>
        {
            if (item.UserSetPrimaryTime is not null || !item.IsManual || item.Value.Date is null ||
                item.Value.ScheduleEvidence is not null) return item;
            // Dated entries created in the manual form had no QQ sources and an empty evidence field.
            // The chat import records the material it read even when no QQ source is attached.
            var enteredInForm = item.Sources.Count == 0 && item.Value.Evidence == string.Empty;
            var matchesEdit = edits.TryGetValue(item.Id, out var edit) && edit.After is { } last &&
                (item.Value.Date, item.Value.Time, item.Value.EndTime) == (last.Date, last.Time, last.EndTime);
            return enteredInForm || matchesEdit ? item with { UserSetPrimaryTime = true } : item;
        }).ToArray();
    }
}
