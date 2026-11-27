using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicNoticeExtractor
{
    private static readonly Regex RegistrationIntention = Pattern(
        "(?:想|打算|准备|计划|愿意|决定|要不要|会不会|是否会)(?:要|去)?(?:报名|参加|参与)");

    internal static IEnumerable<AcademicClarificationProposal> ReadClarifications(JsonElement? value,
        AcademicNotice notice, IReadOnlyList<AcademicCandidate>? candidates = null)
    {
        // Questions are optional enrichment. Their schema or grounding errors must never reject
        // a valid schedule row, including a background row with no actionable items.
        if (value is not { ValueKind: JsonValueKind.Array } questions) yield break;
        var seen = new HashSet<(string Topic, string SubjectKey)>();
        foreach (var item in questions.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var properties = item.EnumerateObject().ToArray();
            if (properties.Length is not (5 or 6) ||
                properties.Select(property => property.Name).Distinct(StringComparer.Ordinal).Count() != properties.Length ||
                properties.Any(property => property.Name is not ("topic" or "subject" or "question" or "reason" or "evidence" or "options") ||
                    property.Name != "options" && property.Value.ValueKind != JsonValueKind.String) ||
                new[] { "topic", "subject", "question", "reason", "evidence" }.Any(name => !item.TryGetProperty(name, out _))) continue;
            var topic = item.GetProperty("topic").GetString();
            var subject = item.GetProperty("subject").GetString();
            var question = item.GetProperty("question").GetString();
            var reason = item.GetProperty("reason").GetString();
            var quotedText = item.GetProperty("evidence").GetString();
            if (topic is not ("member_role" or "my_relation" or "participation" or "preference") ||
                !IsText(subject, 80) || !IsText(question, 200) || !IsText(reason, 160) ||
                !IsText(quotedText, 1200, multiline: true) ||
                ContainsCitation(question) || ContainsCitation(reason) || ContainsCitation(subject)) continue;
            var quote = AcademicQuoteGrounding.Find(notice.Text, quotedText, 1200);
            if (!IsText(quote, 1200, multiline: true)) continue;

            string subjectKey;
            if (topic == "member_role")
            {
                var sender = AcademicExtractionWire.CleanName(notice.SenderName, AcademicExtractionWire.MaximumSenderLength);
                if (sender is null || !string.Equals(subject.Trim(), sender, StringComparison.Ordinal)) continue;
                subject = sender;
                subjectKey = string.IsNullOrWhiteSpace(notice.Source.PublisherKey) ? sender : notice.Source.PublisherKey;
            }
            else if (topic == "my_relation")
            {
                if (subject.Trim() != "self") continue;
                subject = "本人";
                subjectKey = "self";
            }
            else
            {
                subject = subject.Trim();
                subjectKey = NormalizeClarificationSubject(subject);
                if (subjectKey.Length == 0) continue;
            }
            if (topic == "participation" && RegistrationIntention.IsMatch(question) &&
                candidates?.Any(candidate => candidate.Registration is { } registration &&
                    (NormalizeClarificationSubject(registration.ActivityTitle) == subjectKey ||
                     NormalizeClarificationSubject(candidate.Title) == subjectKey)) == true) continue;
            if (!seen.Add((topic, subjectKey))) continue;
            yield return new(topic, subjectKey, subject, question.Trim(), reason.Trim(), notice.Source, quote)
            { Options = item.TryGetProperty("options", out var options) ? ReadClarificationOptions(options) : [] };
            if (seen.Count == 3) yield break;
        }
    }

    internal static IEnumerable<AcademicClarificationResolution> ReadClarificationResolutions(JsonElement? value,
        AcademicNotice notice, string? dynamicContextMemory)
    {
        foreach (var reminder in ReadDeferredClarificationReminders(value, notice, dynamicContextMemory)) yield return reminder;
        if (value is not { ValueKind: JsonValueKind.Array } questions || string.IsNullOrEmpty(dynamicContextMemory)) yield break;
        var sent = new HashSet<string>(StringComparer.Ordinal);
        // Only complete registry lines actually included in this request grant resolution authority.
        // An omitted record, a user answer or an id mentioned in ordinary prose grants none.
        foreach (var line in dynamicContextMemory.Split('\n'))
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                if (document.RootElement.ValueKind != JsonValueKind.Object ||
                    !document.RootElement.TryGetProperty("question_registry", out var registry) ||
                    registry.ValueKind != JsonValueKind.Object ||
                    !registry.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String || status.GetString() != "pending" ||
                    !registry.TryGetProperty("group_id", out var group) || group.ValueKind != JsonValueKind.String ||
                    group.GetString() != AcademicExtractionWire.BackgroundGroupId(notice.Source.GroupId) ||
                    !registry.TryGetProperty("question_id", out var id) || id.ValueKind != JsonValueKind.String ||
                    !IsText(id.GetString(), 100)) continue;
                sent.Add(id.GetString()!);
            }
            catch (JsonException) { }
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in questions.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var properties = item.EnumerateObject().ToArray();
            if (properties.Length != 3 || properties.Select(property => property.Name).Distinct(StringComparer.Ordinal).Count() != 3 ||
                properties.Any(property => property.Name is not ("resolve_question_id" or "reason" or "evidence") ||
                    property.Value.ValueKind != JsonValueKind.String)) continue;
            var id = item.GetProperty("resolve_question_id").GetString();
            var reason = item.GetProperty("reason").GetString();
            var quotedText = item.GetProperty("evidence").GetString();
            if (id is null || !sent.Contains(id) || !IsText(reason, 160) || ContainsCitation(reason) ||
                !IsText(quotedText, 1200, multiline: true)) continue;
            var quote = AcademicQuoteGrounding.Find(notice.Text, quotedText, 1200);
            if (!IsText(quote, 1200, multiline: true) || !seen.Add(id)) continue;
            yield return new(id, reason.Trim(), notice.Source, quote);
            if (seen.Count == 64) yield break;
        }
    }

    private static string[] ReadClarificationOptions(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() is not (>= 2 and <= 4)) return [];
        var options = value.EnumerateArray().ToArray();
        if (options.Any(option => option.ValueKind != JsonValueKind.String)) return [];
        return AcademicClarificationOptions.Normalize(options.Select(option => option.GetString()!).ToArray());
    }

    private static string NormalizeClarificationSubject(string subject) =>
        string.Concat(subject.Normalize(NormalizationForm.FormKC).Where(character =>
            !char.IsWhiteSpace(character) && !char.IsPunctuation(character))).ToLowerInvariant();
}
