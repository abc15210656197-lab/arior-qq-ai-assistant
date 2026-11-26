using System.IO;
using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    internal const int MaximumGroupMemoryUtf8Bytes = 48 * 1024;
    private const string UserGroupMemoryDocument = "user-memory";
    private static readonly UTF8Encoding GroupMemoryUtf8 = new(false, true);

    internal IReadOnlyDictionary<string, AcademicGroupMemoryRevision> ReadGroupMemoryRevisions(IReadOnlySet<string> visibleGroups)
    {
        ArgumentNullException.ThrowIfNull(visibleGroups);
        lock (_sync)
        {
            var result = new Dictionary<string, AcademicGroupMemoryRevision>(StringComparer.Ordinal);
            foreach (var group in visibleGroups)
                if (ReadGroupMemoryRevision(group) is { } revision) result.Add(group, revision);
            return result;
        }
    }

    internal AcademicGroupMemoryRevision SaveGroupMemoryRevision(string groupId, string text, string? expectedVersion,
        IReadOnlySet<string> visibleGroups, DateTimeOffset now,
        IReadOnlyDictionary<string, DateTimeOffset>? includedAnswers = null)
    {
        ArgumentNullException.ThrowIfNull(visibleGroups);
        if (!visibleGroups.Contains(groupId)) throw new InvalidOperationException("此群已隐藏或不在当前可编辑范围中。");
        ValidateGroupMemoryText(text);
        text = MemoryDisplayText.Clean(text);
        if (now == default || expectedVersion is not null && !Guid.TryParseExact(expectedVersion, "N", out _))
            throw new ArgumentException("群记忆版本或保存时间无效。");
        lock (_sync)
        {
            var previous = _archive.ReadGroupBackgroundDocument(_accountId, groupId, UserGroupMemoryDocument);
            var current = ReadGroupMemoryRevision(groupId, previous);
            if (!string.Equals(current?.Version, expectedVersion, StringComparison.Ordinal))
                throw new InvalidOperationException("这个群的记忆正文已更新。当前草稿已保留，请重新读取后合并。");
            var previousAnswers = current?.IncludedAnswers;
            var nextAnswers = previousAnswers;
            if (includedAnswers is not null)
            {
                var submitted = CaptureIncludedAnswers(includedAnswers);
                var group = new HashSet<string>(StringComparer.Ordinal) { groupId };
                var currentAnswers = ReadGroupMemoryEntries(group).ToDictionary(entry => entry.Id, entry => entry.UpdatedAtUtc);
                if (submitted.Any(pair => currentAnswers.GetValueOrDefault(pair.Key) != pair.Value) ||
                    previousAnswers?.Keys.Any(id => !submitted.ContainsKey(id)) == true)
                    throw new InvalidOperationException("这个群的确认内容已更新。当前草稿已保留，请重新读取后合并。");
                nextAnswers = submitted;
            }
            if (current?.Text == text && SameIncludedAnswers(previousAnswers, nextAnswers)) return current;
            if (current is not null && now < current.UpdatedAtUtc)
                throw new ArgumentException("保存时间不能早于上一版群记忆。", nameof(now));
            var revision = new AcademicGroupMemoryRevision(groupId, text, Guid.NewGuid().ToString("N"), now.ToUniversalTime())
            { IncludedAnswers = nextAnswers is { Count: > 0 } ? nextAnswers : null };
            _archive.WriteGroupBackgroundDocuments(_accountId, groupId, UserGroupMemoryDocument, previous,
                new Dictionary<string, string> { [UserGroupMemoryDocument] = JsonSerializer.Serialize(revision, JsonOptions) });
            return revision;
        }
    }

    internal IReadOnlyList<AcademicGroupMemoryEntry> ReadGroupMemoryEntries(IReadOnlySet<string> visibleGroups) =>
        ReadClarifications(visibleGroups).Where(question => question.Status == AcademicClarificationStatus.Answered &&
                !string.IsNullOrWhiteSpace(question.Answer))
            .OrderBy(question => question.UpdatedAtUtc).ThenBy(question => question.Id, StringComparer.Ordinal)
            .Select(question => new AcademicGroupMemoryEntry(GroupMemoryAnswerEntryId(question.Id), question.Source.GroupId,
                question.Id, MemoryDisplayText.Clean(question.Question), MemoryDisplayText.Clean(question.Answer!), question.UpdatedAtUtc)
            { SubjectLabel = MemoryDisplayText.Clean(question.SubjectLabel) }).ToArray();

    private AcademicGroupMemoryRevision? ReadGroupMemoryRevision(string groupId) =>
        ReadGroupMemoryRevision(groupId, _archive.ReadGroupBackgroundDocument(_accountId, groupId, UserGroupMemoryDocument));

    private static AcademicGroupMemoryRevision? ReadGroupMemoryRevision(string groupId, string? payload)
    {
        if (payload is null) return null;
        var revision = ReadBackgroundPayload<AcademicGroupMemoryRevision>(payload)
            ?? throw new InvalidDataException("群记忆正文无效。");
        try
        {
            ValidateGroupMemoryText(revision.Text);
            if (revision.IncludedAnswers is { } included) revision = revision with { IncludedAnswers = CaptureIncludedAnswers(included) };
        }
        catch (ArgumentException error) { throw new InvalidDataException("群记忆正文无效。", error); }
        if (revision.GroupId != groupId || !Guid.TryParseExact(revision.Version, "N", out _) || revision.UpdatedAtUtc == default)
            throw new InvalidDataException("群记忆版本与群身份不一致。");
        return revision;
    }

    private static IReadOnlyDictionary<string, DateTimeOffset> CaptureIncludedAnswers(
        IReadOnlyDictionary<string, DateTimeOffset> includedAnswers)
    {
        const string prefix = "answer:clarification_";
        if (includedAnswers.Count > MaximumClarificationQuestions || includedAnswers.Any(pair =>
                !pair.Key.StartsWith(prefix, StringComparison.Ordinal) || pair.Key.Length != prefix.Length + 64 ||
                !pair.Key[prefix.Length..].All(char.IsAsciiHexDigit) || pair.Value == default))
            throw new ArgumentException("群记忆中的确认条目标识或版本无效。");
        return new ReadOnlyDictionary<string, DateTimeOffset>(
            includedAnswers.ToDictionary(pair => pair.Key, pair => pair.Value.ToUniversalTime(), StringComparer.Ordinal));
    }

    private static bool SameIncludedAnswers(IReadOnlyDictionary<string, DateTimeOffset>? first,
        IReadOnlyDictionary<string, DateTimeOffset>? second) =>
        (first?.Count ?? 0) == (second?.Count ?? 0) &&
        (first is null || first.All(pair => second?.GetValueOrDefault(pair.Key) == pair.Value));

    private static void ValidateGroupMemoryText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > MaximumGroupMemoryUtf8Bytes || text.Contains('\0') ||
            GroupMemoryUtf8.GetByteCount(text) > MaximumGroupMemoryUtf8Bytes)
            throw new ArgumentException("群记忆正文须为 48 KiB 以内的 UTF-8 文本。", nameof(text));
    }

    private static string GroupMemoryAnswerEntryId(string questionId) => "answer:" + questionId;
}
