using System.IO;
using System.Text.Json;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    private const int MaximumProfileCourses = 128;
    private const int MaximumProfileMemberships = 100;

    public AcademicProfile ReadProfile(string? displayName = null)
    {
        lock (_sync)
            return ReadProfileState().State.Profile ?? AcademicProfileDiscoveryService.CreateDefault(displayName, _state.Timetables);
    }

    public bool HasSavedProfile()
    {
        lock (_sync) return ReadProfileState().State.Profile is not null;
    }

    public void SaveProfile(AcademicProfile profile)
    {
        var normalized = NormalizeProfile(profile);
        lock (_sync)
        {
            var (previous, state) = ReadProfileState();
            WriteProfileState(previous, state with { Profile = normalized });
        }
    }

    public IReadOnlySet<string> ReadProfileKeptItemIds()
    {
        lock (_sync) return ReadProfileState().State.KeptItemIds.ToHashSet(StringComparer.Ordinal);
    }

    internal void MarkItemUnrelated(string itemId)
    {
        lock (_sync)
        {
            var item = _state.Items.FirstOrDefault(item => item.Id == itemId);
            if (item is null || !AcademicNoticeRelevance.CanMarkUnrelated(item))
                throw new InvalidOperationException("此事项已变化，暂时无法移到与我无关。");
            if (item.MarkedUnrelated) return;
            Persist(WithFeedback(_state with
            {
                Items = _state.Items.Select(entry => entry.Id == itemId ? entry with { MarkedUnrelated = true } : entry).ToArray()
            }, item, AcademicFeedbackAction.Ignored, reason: "移到与我无关", markedUnrelated: true));
        }
    }

    internal void DeleteUnrelatedItem(string itemId)
    {
        lock (_sync)
        {
            var item = _state.Items.FirstOrDefault(item => item.Id == itemId);
            if (item?.RemovedFromUnrelated == true) return;
            if (item is null || item.IsManual || item.Timetable is not null || item.IsCompleted || item.Sources.Count == 0 ||
                item.Status is not (AcademicItemStatus.Active or AcademicItemStatus.Review or AcademicItemStatus.Preview))
                throw new InvalidOperationException("此事项已变化，暂时无法删除。");
            // Keep the occurrence as a local suppression key. Deletion never enters the feedback ledger.
            Persist(_state with
            {
                Items = _state.Items.Select(entry => entry.Id == itemId ? entry with
                {
                    Status = AcademicItemStatus.Dismissed,
                    RemovedFromUnrelated = true
                } : entry).ToArray()
            });
        }
    }

    public void KeepProfileItem(string itemId, bool isLearned = false)
    {
        if (!ValidIdentifier(itemId)) throw new ArgumentException("无效的学业事项标识。", nameof(itemId));
        lock (_sync)
        {
            var item = _state.Items.FirstOrDefault(item => item.Id == itemId && !item.RemovedFromUnrelated) ??
                throw new InvalidOperationException("学业事项已不存在。");
            var (previous, state) = ReadProfileState();
            if (item.MarkedUnrelated || isLearned)
            {
                var next = WithFeedback(_state with
                {
                    Items = _state.Items.Select(entry => entry.Id == itemId ? entry with
                    {
                        MarkedUnrelated = false,
                        Value = entry.Value with { LearnedRelevance = null }
                    } : entry).ToArray()
                }, item, AcademicFeedbackAction.Accepted, reason: "放回事项", forceLearningFeedback: item.MarkedUnrelated);
                Persist(next);
            }
            if (!state.KeptItemIds.Contains(itemId, StringComparer.Ordinal))
            {
                var knownIds = _state.Items.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
                var kept = state.KeptItemIds.Where(knownIds.Contains).Append(itemId).ToArray();
                WriteProfileState(previous, state with { KeptItemIds = kept });
            }
        }
    }

    private (string? Payload, AcademicProfileState State) ReadProfileState()
    {
        var payload = _archive.ReadAcademicProfileState(_accountId);
        if (payload is null) return (null, new(null, []));
        try
        {
            var state = JsonSerializer.Deserialize<AcademicProfileState>(payload, JsonOptions)
                ?? throw new InvalidDataException("Invalid academic profile state.");
            if (state.KeptItemIds is null || state.KeptItemIds.Length > MaximumItems ||
                state.KeptItemIds.Any(id => !ValidIdentifier(id)) ||
                state.KeptItemIds.Distinct(StringComparer.Ordinal).Count() != state.KeptItemIds.Length)
                throw new InvalidDataException("Invalid kept academic items.");
            return (payload, state with { Profile = state.Profile is { } profile ? NormalizeProfile(profile) : null });
        }
        catch (Exception error) when (error is JsonException or ArgumentException)
        {
            throw new InvalidDataException("Invalid academic profile data.", error);
        }
    }

    private void WriteProfileState(string? previous, AcademicProfileState state) =>
        _archive.WriteAcademicProfileState(_accountId, previous, JsonSerializer.Serialize(state, JsonOptions));

    private static AcademicProfile NormalizeProfile(AcademicProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.Courses is null || profile.Courses.Count > MaximumProfileCourses ||
            profile.AudienceMemberships?.Count > MaximumProfileMemberships || profile.ExcludedAudiences?.Count > MaximumProfileMemberships)
            throw new ArgumentException("档案中的课程或参与范围过多。", nameof(profile));
        var gender = ProfileField(profile.Gender, 12);
        if (gender is not null && gender is not ("男" or "女"))
            throw new ArgumentException("性别留空或填写男、女，用于已明确标注对象的通知筛选。", nameof(profile));

        var courses = profile.Courses.Select(course =>
        {
            ArgumentNullException.ThrowIfNull(course);
            return new AcademicProfileCourse(ProfileField(course.Name, 150) ?? throw new ArgumentException("课程名称不能为空。", nameof(profile)),
                ProfileField(course.Section, 100), ProfileField(course.Teacher, 150));
        }).Distinct().ToArray();
        var memberships = (profile.AudienceMemberships ?? []).Select(value => ProfileField(value, 120))
            .OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        var excluded = (profile.ExcludedAudiences ?? []).Select(value => ProfileField(value, 120))
            .OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        if (memberships.Intersect(excluded, StringComparer.Ordinal).Any())
            throw new ArgumentException("同一个参与范围不能同时属于已参加和不参加。", nameof(profile));
        return profile with
        {
            DisplayName = ProfileField(profile.DisplayName, 100), University = ProfileField(profile.University, 100),
            College = ProfileField(profile.College, 100), Cohort = ProfileField(profile.Cohort, 30),
            ClassName = ProfileField(profile.ClassName, 100), MajorOrTrack = ProfileField(profile.MajorOrTrack, 100),
            Gender = gender, Courses = Array.AsReadOnly(courses), AudienceMemberships = Array.AsReadOnly(memberships),
            ExcludedAudiences = Array.AsReadOnly(excluded)
        };
    }

    private static string? ProfileField(string? value, int maximumLength)
    {
        value = value?.Trim();
        if (string.IsNullOrEmpty(value)) return null;
        if (value.Length > maximumLength || value.Any(char.IsControl))
            throw new ArgumentException("档案字段太长或包含无效字符。");
        return value;
    }

    private sealed record AcademicProfileState(AcademicProfile? Profile, string[] KeptItemIds,
        bool MergedIntoPersonalMemory = false);
}
