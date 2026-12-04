using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

/// <summary>A model suggestion awaiting a person's decision. It is separate from the accepted timetable.</summary>
public sealed record AcademicScheduleProposal(bool IsRegistrationSession, string Title, DateOnly? Date,
    TimeOnly? Time, TimeOnly? EndTime, string? Location, AcademicScheduleEvidence Evidence, string Reason)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AcademicDateRole? DateRole { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AcademicScheduleEvidence? LocationEvidence { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UnparsedModelTiming { get; init; }

    [JsonIgnore]
    internal bool LocallyVerifiedSession { get; init; }

    [JsonIgnore]
    public string Id
    {
        get
        {
            var identity = JsonSerializer.SerializeToUtf8Bytes(new
            {
                Evidence.Source.GroupId, Evidence.Source.MessageId, Material = Evidence.LinkedMaterial?.Url,
                IsRegistrationSession, Title, Date, Time, EndTime, Location, DateRole
            });
            if (UnparsedModelTiming is not null)
                identity = JsonSerializer.SerializeToUtf8Bytes(new { Original = identity, UnparsedModelTiming });
            return Convert.ToHexStringLower(SHA256.HashData(identity));
        }
    }
}

public sealed record AcademicScheduleProposalConflict(string OriginalItemId, string OriginalTitle,
    DateOnly? OriginalDate, TimeOnly? OriginalTime, TimeOnly? OriginalEndTime, string? OriginalLocation,
    IReadOnlyList<string> ChangedFields)
{
    internal static IReadOnlyList<string> Compare(DateOnly? date, TimeOnly? start, TimeOnly? end, string? location,
        DateOnly? nextDate, TimeOnly? nextStart, TimeOnly? nextEnd, string? nextLocation)
    {
        var fields = new List<string>(4);
        if (date is not null && nextDate is not null && date != nextDate) fields.Add("日期");
        if (start is not null && nextStart is not null && start != nextStart) fields.Add("开始时间");
        if (end is not null && nextEnd is not null && end != nextEnd) fields.Add("结束时间");
        if (!string.IsNullOrWhiteSpace(location) && !string.IsNullOrWhiteSpace(nextLocation) &&
            !string.Equals(location.Trim(), nextLocation.Trim(), StringComparison.Ordinal)) fields.Add("地点");
        return fields;
    }
}

public sealed partial record AcademicScheduleEvidence
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsUserCorrected { get; init; }
}

public sealed partial record AcademicCandidate
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImmutableArray<AcademicScheduleProposal>? ScheduleProposals { get; init; }
}

public sealed partial record AcademicItem
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImmutableArray<string>? ReviewedScheduleProposalIds { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AcademicSource? UserConfirmedScheduleSource { get; init; }

    public AcademicScheduleProposalConflict? GetScheduleProposalConflict(AcademicScheduleProposal proposal)
    {
        var stored = (Value.ScheduleProposals ?? []).FirstOrDefault(entry => entry.Id == proposal.Id);
        if (stored is null || !(stored.Reason.StartsWith("与已有安排的", StringComparison.Ordinal) ||
            stored.Reason is "这条安排和已有时间或地点不同，请核对。" or
                "同一事项有不同的日期或时段，请对照来源。" or "同一事项有不同的地点，请对照来源。"))
            return null;

        if (!stored.IsRegistrationSession)
            return Describe(Value.DisplayTitle ?? Value.Title, Value.Date, Value.Time, Value.EndTime, Value.Location);

        if (Value.Registration is not { } registration) return null;
        var sameTitle = registration.GetSessions().Where(session =>
            string.Equals((session.Title ?? registration.ActivityTitle).Trim(), stored.Title.Trim(),
                StringComparison.OrdinalIgnoreCase)).ToArray();
        var sameStart = sameTitle.Where(session => session.Date == stored.Date && session.Time == stored.Time).ToArray();
        var matches = sameStart.Length > 0 ? sameStart : sameTitle;
        return matches.Length == 1 ? Describe(matches[0].Title ?? registration.ActivityTitle,
            matches[0].Date, matches[0].Time, matches[0].EndTime, matches[0].Location) : null;

        AcademicScheduleProposalConflict Describe(string title, DateOnly? date, TimeOnly? start, TimeOnly? end,
            string? location) => new(Id, title, date, start, end, location,
                AcademicScheduleProposalConflict.Compare(date, start, end, location,
                    stored.Date, stored.Time, stored.EndTime, stored.Location));
    }

    [JsonIgnore]
    public IReadOnlyList<AcademicScheduleProposal> PendingScheduleProposals
    {
        get
        {
            if (Value.ScheduleProposals is not { IsDefaultOrEmpty: false } proposals) return [];
            var reviewed = ReviewedScheduleProposalIds ?? [];
            var selected = GetDisposition() == AcademicItemDisposition.Held && Value.Registration is not null
                ? GetRegistrationSessions().Where(IsRegistrationSessionSelected).ToArray() : [];
            if (reviewed.IsDefaultOrEmpty && selected.Length == 0) return proposals;
            return proposals.Where(proposal => !reviewed.Contains(proposal.Id, StringComparer.Ordinal) &&
                !selected.Any(slot => RepeatsSelectedSession(proposal, slot))).ToArray();
        }
    }

    private bool RepeatsSelectedSession(AcademicScheduleProposal proposal, AcademicRegistrationSession slot) =>
        proposal.IsRegistrationSession && proposal.UnparsedModelTiming is null &&
        proposal.DateRole is null or AcademicDateRole.Start &&
        proposal.Date == slot.Date && proposal.Time is not null && proposal.Time == slot.Time &&
        string.Equals(proposal.Title.Trim(), (slot.Title ?? Value.Registration?.ActivityTitle)?.Trim(), StringComparison.OrdinalIgnoreCase) &&
        (proposal.EndTime is null || proposal.EndTime == slot.EndTime) &&
        (string.IsNullOrWhiteSpace(proposal.Location) ||
            string.Equals(proposal.Location.Trim(), slot.Location?.Trim(), StringComparison.OrdinalIgnoreCase));
}
