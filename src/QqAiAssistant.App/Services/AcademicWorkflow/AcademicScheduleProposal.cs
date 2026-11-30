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
