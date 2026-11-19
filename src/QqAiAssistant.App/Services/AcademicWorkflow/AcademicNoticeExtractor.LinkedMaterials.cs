using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicNoticeExtractor
{
    private const int MaximumLinkedMaterialCharacters = 32_000;

    private Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicNotice>>> ReadLinkedMaterialsAsync(
        IEnumerable<AcademicNotice> notices, CancellationToken token, IReadOnlyList<AcademicNotice>? transcript = null) =>
        _materials?.ReadBatchAsync(notices, token, transcript) ??
        Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<AcademicNotice>>>(
            new Dictionary<string, IReadOnlyList<AcademicNotice>>());

    private static int AppendLinkedMaterialEvidence(AcademicNotice notice, string anchor,
        Dictionary<string, AcademicNotice> context, List<AiEvidence> evidence,
        IReadOnlyDictionary<string, IReadOnlyList<AcademicNotice>> materials, ref int remaining,
        AiAcademicCommunityGroup? group = null)
    {
        if (!materials.TryGetValue(notice.Source.MessageId, out var linked)) return 0;
        var used = 0;
        foreach (var item in linked)
        {
            var material = item.LinkedMaterial!;
            var content = item.Text.Length <= remaining ? item :
                item with { Text = "本次未能纳入这份通知资料。", LinkedMaterialUnread = true };
            var alias = AcademicExtractionWire.MessageId(evidence.Count + 1);
            context.Add(alias, content);
            var role = material.IsImage ? "网页图片识别文字" : "网页正文";
            if (content.Source != notice.Source) role += " · 来自关联的群聊消息";
            evidence.Add(BuildEvidence(alias, content, role) with
            {
                AcademicContextFor = anchor,
                AcademicCommunityGroup = group,
                AcademicLinkedMaterial = material,
                AcademicLinkedMaterialUnread = content.LinkedMaterialUnread
            });
            remaining = Math.Max(0, remaining - content.Text.Length);
            used += content.Text.Length;
        }
        return used;
    }

    private static ScheduleEvidence ReadLinkedMaterialSchedule(AcademicNotice notice, AcademicNotice linked, string title,
        string quote, AcademicItemKind kind)
    {
        var topic = CompactTopic(title);
        if (linked.LinkedMaterial is not { } material || linked.LinkedMaterialUnread ||
            !IsBoundLinkedMaterial(notice, linked) || topic.Length < 4 || GenericTitle.IsMatch(title) ||
            linked.Source != notice.Source && !CompactTopic(notice.Text).Contains(topic, StringComparison.Ordinal) ||
            !linked.Text.Contains(quote, StringComparison.Ordinal) ||
            !CompactTopic(material.Title).Contains(topic, StringComparison.Ordinal) &&
                !CompactTopic(linked.Text).Contains(topic, StringComparison.Ordinal)) return default;
        var noticeDay = DateOnly.FromDateTime(notice.Source.SentAtUtc.ToOffset(BeijingOffset).DateTime);
        // The web page has its own publication clock. Require a calendar date in the quoted
        // material rather than converting a web page's “tomorrow” using the QQ send time.
        var schedule = ReadSchedule(quote, quote, kind, AcademicChange.Create, noticeDay);
        if (schedule.DateSource is not { } date || !AbsoluteDate.IsMatch(date) ||
            AbsoluteDate.Match(date).Groups["relativeYear"].Success) return default;
        return schedule;
    }

    private static bool IsBoundLinkedMaterial(AcademicNotice notice, AcademicNotice linked) => linked.Source == notice.Source ||
        linked.LinkedMaterialAnchorId == notice.Source.MessageId && linked.Source.GroupId == notice.Source.GroupId;

    private static string CompactTopic(string text) =>
        string.Concat(text.Where(character => char.IsLetterOrDigit(character)));
}
