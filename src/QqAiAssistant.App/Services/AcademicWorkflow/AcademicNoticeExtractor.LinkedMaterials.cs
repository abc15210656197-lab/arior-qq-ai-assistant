using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicNoticeExtractor
{
    private const int MaximumLinkedMaterialCharacters = MaximumBatchCharacters;

    private Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicNotice>>> ReadLinkedMaterialsAsync(
        IEnumerable<AcademicNotice> notices, CancellationToken token, IReadOnlyList<AcademicNotice>? transcript = null) =>
        _materials?.ReadBatchAsync(notices, token, transcript) ??
        Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<AcademicNotice>>>(
            new Dictionary<string, IReadOnlyList<AcademicNotice>>());

    // QQ images and files already read on this PC join the web material of the same notice, after it.
    private static IReadOnlyDictionary<string, IReadOnlyList<AcademicNotice>> WithAttachedMaterials(
        IReadOnlyDictionary<string, IReadOnlyList<AcademicNotice>> web, IEnumerable<AcademicNotice> notices)
    {
        Dictionary<string, IReadOnlyList<AcademicNotice>>? merged = null;
        foreach (var notice in notices)
        {
            var attached = notice.AttachedMaterials.Where(item => item.LinkedMaterial is not null).ToArray();
            if (attached.Length == 0) continue;
            merged ??= new(web, StringComparer.Ordinal);
            var id = notice.Source.MessageId;
            merged[id] = (merged.GetValueOrDefault(id) ?? []).Concat(attached).ToArray();
        }
        return merged ?? web;
    }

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
            if (item.IsExcerpt && material.Origin == AcademicMaterialOrigin.Web &&
                linked.Any(other => !other.IsExcerpt && !other.LinkedMaterialUnread && other.Source == item.Source &&
                    other.LinkedMaterial is { } current && current.Origin == AcademicMaterialOrigin.Web &&
                    current.IsImage == material.IsImage && current.Url == material.Url)) continue;
            var content = item.Text.Length <= remaining ? item :
                item with { Text = "本次未能纳入这份通知资料。", LinkedMaterialUnread = true };
            var alias = AcademicExtractionWire.MessageId(evidence.Count + 1);
            context.Add(alias, content);
            var role = material.Origin switch
            {
                AcademicMaterialOrigin.QqImage => content.VisualImages.Count > 0
                    ? "群聊原图（含可用时的本机识别文字）"
                    : "群聊图片识别文字（本机识别，可能有错字或缺漏）",
                AcademicMaterialOrigin.QqFile when content.VisualImages.Count > 0 => "群文件页面及可用正文",
                AcademicMaterialOrigin.QqFile => "群文件完整正文",
                _ => material.IsImage ? "网页图片识别文字" : "网页正文"
            };
            if (content.Source != notice.Source) role += " · 来自关联的群聊消息";
            if (content.IsExcerpt && material.Origin == AcademicMaterialOrigin.Web) role += " · 此前读取的网页原文节选";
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
        string quote, AcademicItemKind kind, bool fromReply = false, string? currentLocation = null)
    {
        var topic = CompactTopic(title);
        if (linked.LinkedMaterial is not { } material || linked.LinkedMaterialUnread ||
            !IsBoundLinkedMaterial(notice, linked) || topic.Length < 4 || GenericTitle.IsMatch(title) ||
            !linked.Text.Contains(quote, StringComparison.Ordinal)) return default;
        var replyVenue = fromReply && currentLocation is { Length: >= 2 } && quote.Contains(currentLocation, StringComparison.Ordinal) &&
            (notice.Context ?? []).Any(source => source.Source == linked.Source &&
                AcademicNoticeMaterialReader.IsBoundReplyWebSource(notice, source));
        // The verified reply chain identifies the publication. A consecutive quote naming the actual
        // room identifies its session even when the page headline and the parent use different names.
        if (!replyVenue && (linked.Source != notice.Source && !CompactTopic(notice.Text).Contains(topic, StringComparison.Ordinal) ||
            !CompactTopic(material.Title).Contains(topic, StringComparison.Ordinal) &&
            !CompactTopic(linked.Text).Contains(topic, StringComparison.Ordinal))) return default;
        var noticeDay = DateOnly.FromDateTime(notice.Source.SentAtUtc.ToOffset(BeijingOffset).DateTime);
        // The web page has its own publication clock. Require a calendar date in the quoted
        // material rather than converting a web page's “tomorrow” using the QQ send time.
        var schedule = ReadSchedule(quote, quote, kind, AcademicChange.Create, noticeDay);
        if (schedule.DateSource is not { } date || !AbsoluteDate.IsMatch(date) ||
            AbsoluteDate.Match(date).Groups["relativeYear"].Success) return default;
        if (replyVenue && HasCompetingVenueSchedule(linked.Text, currentLocation!, schedule, noticeDay)) return default;
        return schedule;
    }

    private static bool HasCompetingVenueSchedule(string text, string venue, ScheduleEvidence chosen, DateOnly day)
    {
        var lines = text.Split(['\r', '\n', '。', '；', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            if (!line.Contains(venue, StringComparison.Ordinal)) continue;
            if (!TimeToken.IsMatch(line) && index > 0 && ScheduleLine.IsMatch(lines[index - 1])) line = lines[index - 1] + " " + line;
            if (!TimeToken.IsMatch(line) || !ScheduleDateTokens(line).Any(token => AbsoluteDate.IsMatch(token.Value))) continue;
            var found = ReadSchedule(line, line, AcademicItemKind.Event, AcademicChange.Create, day);
            if (found.Date != chosen.Date || found.Time != chosen.Time || found.EndTime != chosen.EndTime) return true;
        }
        return false;
    }

    private static IReadOnlyList<QqAiAssistant.App.Services.Harness.HarnessImageAsset> CollectAcademicImages(
        IReadOnlyDictionary<string, AcademicNotice> anchorsByAlias,
        IEnumerable<KeyValuePair<string, AcademicNotice>> contextByAlias)
    {
        var images = new List<QqAiAssistant.App.Services.Harness.HarnessImageAsset>();
        long totalBytes = 0;
        foreach (var (alias, notice) in anchorsByAlias)
            foreach (var image in notice.VisualImages)
            {
                var nextBytes = totalBytes + image.EncodedBytes.Length;
                if (nextBytes > CodexCliAiClient.MaximumRequestImageBytes) continue;
                totalBytes = nextBytes;
                images.Add(image.WithAcademicAlias(alias));
            }
        foreach (var (alias, item) in contextByAlias)
            foreach (var image in item.VisualImages)
            {
                var nextBytes = totalBytes + image.EncodedBytes.Length;
                if (nextBytes > CodexCliAiClient.MaximumRequestImageBytes) continue;
                totalBytes = nextBytes;
                images.Add(image.WithAcademicAlias(alias));
            }
        return images;
    }

    private static bool IsBoundLinkedMaterial(AcademicNotice notice, AcademicNotice linked) => linked.Source == notice.Source ||
        linked.LinkedMaterialAnchorId == notice.Source.MessageId && linked.Source.GroupId == notice.Source.GroupId;

    private static string CompactTopic(string text) =>
        string.Concat(text.Where(character => char.IsLetterOrDigit(character)));
}
