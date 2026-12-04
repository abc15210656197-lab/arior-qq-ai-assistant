using System.Text.RegularExpressions;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

/// <summary>Selects bounded conversation context while distinguishing evidence links from background.</summary>
internal static class AcademicNoticeContextSelector
{
    internal const int MaximumPerNotice = 8;
    internal const int MaximumBackgroundPerNotice = 2;
    internal static readonly TimeSpan NearbyWindow = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan BackgroundWindow = TimeSpan.FromHours(24);
    private const int ShortNoticeCharacters = 160;
    private static readonly TimeSpan ContinuationWindow = TimeSpan.FromMinutes(2);
    private const string TopicType =
        "(?:作业|实验报告|期中考试|期末考试|考试|测验|测试|考核|讲座|志愿服务|会议|竞赛|比赛|活动|培训|论坛|课程)";
    private const string TopicNumber = "(?:[0-9０-９]{1,4}|第[0-9０-９一二三四五六七八九十]{1,4}次)?";
    private static readonly Regex Topic = Pattern(
        @"(?<subject>[\p{L}\p{Nd}·]{2,24}" + TopicType + ")(?<suffix>" + TopicNumber + ")");
    private static readonly Regex TopicLead = Pattern(
        @"^(?:关于|请同学们|请大家|各位同学|同学们|大家|本次|这次|此次|提交|完成|准备|上交|补交|参加|报名|填写|请)+");
    private static readonly Regex GenericTopic = Pattern(
        @"^(?:本周|下周|今天|明天|本次|这次|本门|本节|此次|这门|第[0-9０-９一二三四五六七八九十]{1,3}次|前提交|前完成|提交|完成|同学|群里|本群|课程|线上|线下){0,3}" +
        TopicType + TopicNumber + "$");
    private static readonly Regex DeadlineLead = Pattern(
        @"^(?:补充(?:一下)?|更正|说明)?[\s：:，,]*(?:(?:活动|考试|作业|提交|报名)?(?:时间|日期|截止(?:时间)?|最晚)(?:是|为|到|改到)?[\s：:]*)?(?:是|到|定在|改到)?\s*(?:今天|今晚|明天|明晚|后天|[本这下]?(?:周|星期)[一二三四五六日天]|[0-9０-９]{1,4}(?:月|[-/.]|日|号|[:：]|点|时)|(?:上午|下午|晚上|中午)\s*[0-9０-９])");
    private static readonly Regex Clock = Pattern(@"[0-9０-９]{1,2}\s*(?:[:：][0-9０-９]{2}|点|时)");
    private static readonly Regex FragmentAnswer = Pattern(
        @"^(?:没有|还没|没呢|有的|是的|对的|对|嗯|可以|就在|改到|下周|本周|今天|明天|后天|周[一二三四五六日天])(?:[\s，,。！!：:]|下周|今天|明天|后天|才|没有|有|出|开|发|交|开始|举行|公布|在|到|[0-9０-９]|$)");

    internal static IReadOnlyList<AcademicNotice> Select(CanonicalMessage anchor, string groupName,
        IReadOnlyList<CanonicalMessage> neighbors, int availableCharacters,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? resolvedReplies = null, AcademicContextWindow? window = null)
    {
        if (availableCharacters <= 0 || anchor.GroupId.StartsWith("qqdm:", StringComparison.Ordinal) ||
            anchor.Conversation?.Kind == ConversationKind.Private) return [];
        var limits = window ?? AcademicContextWindow.Default;
        var anchorText = PlainText(anchor);
        if (string.IsNullOrWhiteSpace(anchorText)) return [];
        var anchorTopics = NamedTopics(anchorText);
        var anchorIsContinuation = IsContinuation(anchorText, anchorTopics);
        var isShortReply = IsShortAnswer(anchorText, anchorTopics);
        var allowBackground = anchorText.Length <= ShortNoticeCharacters && (anchorTopics.Count == 0 || !Clock.IsMatch(anchorText));
        var replyIds = ReplyIds(anchor).ToHashSet(StringComparer.Ordinal);
        var priorReplyIds = neighbors.Where(row => replyIds.Contains(row.MessageId) && IsSameGroup(anchor, row) &&
                row.ServerTimestampUtc <= anchor.ServerTimestampUtc)
            .SelectMany(ReplyIds).ToHashSet(StringComparer.Ordinal);
        var options = neighbors.Where(message => IsSameGroup(anchor, message))
            .DistinctBy(message => message.MessageId, StringComparer.Ordinal)
            .Select(message => (Message: message, Notice: MaterialCarrier(message, groupName,
                replyIds.Contains(message.MessageId) || ReplyIds(message).Contains(anchor.MessageId, StringComparer.Ordinal))))
            .ToArray();
        var materialCarriers = AcademicNoticeMaterialReader.RelatedSources(MaterialCarrier(anchor, groupName),
                options.Select(item => item.Notice))
            .Select(row => row.Source.MessageId).ToHashSet(StringComparer.Ordinal);
        var refersToHistory = AcademicHistoricalReference.NeedsLookup(anchorText);
        var referenceQuestion = refersToHistory
            ? AcademicHistoricalReference.ReferenceQuestion(anchor, options.Select(item => item.Message), replyIds) : null;
        var referenceText = anchorText + "\n" + PlainText(referenceQuestion);
        // QQ can archive a share card's identity without a text body. A verified reply
        // edge still lets the store recover web excerpts saved for that exact source.
        // Empty bodies are never offered to the model as quotations.
        var ranked = options.Where(item => !string.IsNullOrWhiteSpace(item.Notice.Text) ||
                replyIds.Contains(item.Message.MessageId) || priorReplyIds.Contains(item.Message.MessageId))
            .Select(item => (item.Message, item.Notice, Rank: Rank((item.Message, item.Notice.Text, item.Notice.IsExplicitReplyContext))))
            .Where(item => item.Rank != ContextRank.Excluded)
            .OrderBy(item => item.Rank)
            .ThenBy(item => (item.Message.ServerTimestampUtc - anchor.ServerTimestampUtc).Duration())
            .ThenBy(item => item.Message.MessageId, StringComparer.Ordinal);
        var result = new List<AcademicNotice>();
        var backgroundCount = 0;
        var hasLinkedContext = false;
        foreach (var item in ranked)
        {
            if (result.Count >= limits.MaxMessages || availableCharacters == 0) break;
            if (item.Rank >= ContextRank.PossibleQuestion && (hasLinkedContext || backgroundCount == MaximumBackgroundPerNotice))
                continue;
            // Each message is sent whole. Only when the rest of the caller's budget cannot hold it is it shortened to its
            // opening and its schedule sentences instead of being left out.
            if (Excerpt(item.Notice.Text, availableCharacters, anchorTopics) is not { } text)
                continue;
            result.Add(item.Notice with
            {
                Text = text,
                IsExcerpt = text.Length != item.Notice.Text.Length,
                ArchiveReplyIds = ReplyIds(item.Message).ToArray(),
                IsReplyAncestorContext = item.Rank == ContextRank.ReplyAncestor,
                LinkedMaterialAnchorId = materialCarriers.Contains(item.Message.MessageId) || replyIds.Contains(item.Message.MessageId) ||
                    item.Rank == ContextRank.ReplyAncestor
                    ? anchor.MessageId : null,
                IsBackgroundOnlyContext = item.Rank is ContextRank.Background or ContextRank.PossibleQuestion or ContextRank.ReferenceQuestion or ContextRank.ReplyAncestor,
                IsHistoricalReferenceContext = item.Rank == ContextRank.HistoricalReference ||
                    refersToHistory && item.Rank == ContextRank.ExplicitReply && item.Message.ServerTimestampUtc < anchor.ServerTimestampUtc &&
                    anchor.ServerTimestampUtc - item.Message.ServerTimestampUtc <= AcademicHistoricalReference.MaximumLookback &&
                    AcademicHistoricalReference.IsArrangement(item.Notice.Text)
            });
            availableCharacters -= text.Length;
            if (item.Rank >= ContextRank.PossibleQuestion) backgroundCount++;
            else if (item.Rank is ContextRank.ExplicitReply or ContextRank.Linked or ContextRank.LinkedMaterial) hasLinkedContext = true;
        }
        return result.OrderBy(item => item.Source.SentAtUtc).ThenBy(item => item.Source.MessageId, StringComparer.Ordinal).ToArray();

        IEnumerable<string> ReplyIds(CanonicalMessage message) => resolvedReplies is null
            ? LiveDesktopSession.AcademicReplyIds(message)
            : resolvedReplies.GetValueOrDefault(message.MessageId) ?? [];

        ContextRank Rank((CanonicalMessage Message, string Text, bool IsReply) item)
        {
            if (item.IsReply) return ContextRank.ExplicitReply;
            // A quoted notice's own parent can supply topic background. Its time and
            // venue are not automatically evidence for the current message.
            if (priorReplyIds.Contains(item.Message.MessageId)) return ContextRank.ReplyAncestor;
            if (materialCarriers.Contains(item.Message.MessageId)) return ContextRank.LinkedMaterial;

            var separation = item.Message.ServerTimestampUtc - anchor.ServerTimestampUtc;
            var distance = separation.Duration();
            if (item.Message.MessageId == referenceQuestion?.MessageId) return ContextRank.ReferenceQuestion;
            if (refersToHistory && separation < TimeSpan.Zero && distance <= AcademicHistoricalReference.MaximumLookback &&
                AcademicHistoricalReference.IsRelevant(item.Text, referenceText)) return ContextRank.HistoricalReference;
            if (distance <= (separation < TimeSpan.Zero ? limits.Before : limits.After) && item.Message.SenderId == anchor.SenderId)
            {
                var topics = NamedTopics(item.Text);
                if (anchorTopics.Overlaps(topics)) return ContextRank.Linked;
                if (distance <= ContinuationWindow)
                {
                    var linkedContinuation = anchorIsContinuation && topics.Count > 0 && separation < TimeSpan.Zero ||
                        IsContinuation(item.Text, topics) && anchorTopics.Count > 0 && separation > TimeSpan.Zero;
                    if (linkedContinuation && !options.Any(option => !string.IsNullOrWhiteSpace(option.Notice.Text) &&
                            option.Message.SenderId == anchor.SenderId &&
                            Intervenes(anchor, item.Message, option.Message))) return ContextRank.Linked;
                }
            }

            // Match the archive's stable chronological order for equal send times.
            var precedes = separation < TimeSpan.Zero || separation == TimeSpan.Zero &&
                StringComparer.Ordinal.Compare(item.Message.MessageId, anchor.MessageId) < 0;
            if (!precedes || distance > BackgroundWindow) return ContextRank.Excluded;
            if (isShortReply && AcademicHistoricalReference.LooksLikeQuestion(item.Text)) return ContextRank.PossibleQuestion;
            return allowBackground && distance <= limits.Before ? ContextRank.Background : ContextRank.Excluded;
        }
    }

    private enum ContextRank { ExplicitReply, ReplyAncestor, LinkedMaterial, Linked, ReferenceQuestion, HistoricalReference, PossibleQuestion, Background, Excluded }

    internal static IReadOnlyList<CanonicalMessage> UnparsedMaterialCarriers(CanonicalMessage anchor, string groupName,
        IReadOnlyList<CanonicalMessage> authorizedNeighbors)
    {
        var sameGroup = authorizedNeighbors.Where(message => IsSameGroup(anchor, message))
            .DistinctBy(message => message.MessageId, StringComparer.Ordinal).ToArray();
        var raw = sameGroup.ToDictionary(message => message.MessageId, StringComparer.Ordinal);
        var original = MaterialCarrier(anchor, groupName);
        var candidates = sameGroup.Select(message => MaterialCarrier(message, groupName) with
        {
            IsMaterialOnlyMessage = HasUnparsedWebCard(message) || AcademicNoticeMaterialReader.IsOnlyMaterial(message)
        });
        return AcademicNoticeMaterialReader.RelatedSources(original, candidates, includeUnresolvedCarriers: true)
            .Select(row => raw[row.Source.MessageId]).Where(HasUnparsedWebCard)
            .DistinctBy(message => message.MessageId, StringComparer.Ordinal).Take(3).ToArray();
    }

    private static bool HasUnparsedWebCard(CanonicalMessage message) => message.Elements.Count > 0 &&
        message.Elements.Any(element => element.Kind == MessageElementKind.Unknown &&
            element.Attributes.GetValueOrDefault("segment_type") is "json" or "xml") &&
        message.Elements.All(element => element.Kind is MessageElementKind.Mention or MessageElementKind.ReplyReference ||
            element.Kind == MessageElementKind.Unknown && element.Attributes.GetValueOrDefault("segment_type") is "json" or "xml");

    private static AcademicNotice MaterialCarrier(CanonicalMessage message, string groupName, bool explicitReply = false)
    {
        var source = LiveDesktopSession.ToAcademicSource(new AcademicArchiveMessageIndex(message.MessageId,
            message.GroupId, message.ServerTimestampUtc, message.SenderId), groupName);
        return new(source, PlainText(message), message.SenderDisplayName, IsExplicitReplyContext: explicitReply)
        {
            ArchiveReplyIds = LiveDesktopSession.AcademicReplyIds(message).ToArray(),
            QqMentions = MentionsOf(message),
            LinkedUrls = AcademicNoticeMaterialReader.ArchivedUrls(message),
            IsMaterialOnlyMessage = AcademicNoticeMaterialReader.IsOnlyMaterial(message),
            MediaReferences = MediaOf(message, source)
        };
    }

    /// <summary>The QQ images and files of one message, in element order.</summary>
    internal static IReadOnlyList<AcademicMediaReference> MediaOf(CanonicalMessage? message, AcademicSource source) =>
        message is null ? [] : message.Elements.Where(element => element.Kind is MessageElementKind.Image or MessageElementKind.File)
            .Select(element => element.Kind == MessageElementKind.Image
                ? new AcademicMediaReference(source, element.Position, AcademicMediaKind.Image)
                : new AcademicMediaReference(source, element.Position, AcademicMediaKind.File, FileName(element),
                    long.TryParse(element.Attributes.GetValueOrDefault("size"), System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out var size) ? size : null))
            .ToArray();

    private static string? FileName(MessageElement element) =>
        element.Text.StartsWith("[文件 ", StringComparison.Ordinal) && element.Text.EndsWith(']') && element.Text.Length > 5
            ? element.Text[4..^1] : null;

    /// <summary>
    /// Image- or file-only messages bound to the anchor: an explicit reply either way, or the same sender within the
    /// initial window. They have no text to select, so only their media can be read.
    /// </summary>
    internal static IReadOnlyList<CanonicalMessage> MediaCarriers(CanonicalMessage anchor, IReadOnlyList<CanonicalMessage> neighbors,
        AcademicContextWindow? window = null, int maximum = 4)
    {
        var limits = window ?? AcademicContextWindow.Default;
        var replies = LiveDesktopSession.AcademicReplyIds(anchor).ToHashSet(StringComparer.Ordinal);
        return neighbors.Where(message => IsSameGroup(anchor, message) && string.IsNullOrWhiteSpace(PlainText(message)) &&
                message.Elements.Any(element => element.Kind is MessageElementKind.Image or MessageElementKind.File))
            .Where(message =>
            {
                if (replies.Contains(message.MessageId) ||
                    LiveDesktopSession.AcademicReplyIds(message).Contains(anchor.MessageId, StringComparer.Ordinal)) return true;
                var separation = message.ServerTimestampUtc - anchor.ServerTimestampUtc;
                return message.SenderId == anchor.SenderId &&
                    separation.Duration() <= (separation < TimeSpan.Zero ? limits.Before : limits.After);
            })
            .DistinctBy(message => message.MessageId, StringComparer.Ordinal)
            .OrderBy(message => (message.ServerTimestampUtc - anchor.ServerTimestampUtc).Duration())
            .ThenBy(message => message.MessageId, StringComparer.Ordinal)
            .Take(Math.Max(0, maximum)).ToArray();
    }

    /// <summary>The named course or event topics of a text, as the selector matches them.</summary>
    internal static IReadOnlySet<string> Topics(string text) => NamedTopics(text);

    private const string ExcerptGap = "\n……\n";
    private const int ExcerptOpening = 400;
    private const int MinimumExcerpt = 120;
    private static readonly Regex Sentence = Pattern(@"[^。！？!?；;\r\n]+[。！？!?；;]?");
    private static readonly Regex ScheduleSentence = Pattern(
        @"[0-9０-９]{1,2}\s*月\s*[0-9０-９]{1,2}|[0-9０-９]{1,2}[/.\-][0-9０-９]{1,2}|[0-9０-９]{1,2}\s*[日号]|(?:周|星期)[一二三四五六日天]|" +
        @"今天|今晚|明天|明晚|后天|[0-9０-９]{1,2}\s*(?:[:：][0-9０-９]{2}|点|时)|上午|下午|晚上|中午|截止|截至|最迟|之前|" +
        @"地点|教室|会议室|报告厅|礼堂|楼|室|线上|腾讯会议|会议号|改为|改到|取消|延期|推迟");

    /// <summary>
    /// The text when it fits; otherwise its opening and then, in order, each whole sentence that states a date, time,
    /// place, change or one of <paramref name="topics"/>, joined by an omission mark. Every kept part is verbatim, so a
    /// quote from it is still a quote from the message. Null when not even a short excerpt fits.
    /// </summary>
    internal static string? Excerpt(string text, int maximum, IReadOnlySet<string>? topics = null)
    {
        if (text.Length <= maximum) return text;
        if (maximum < MinimumExcerpt) return null;
        var opening = Math.Min(ExcerptOpening, maximum / 3);
        if (char.IsHighSurrogate(text[opening - 1])) opening--;
        var builder = new System.Text.StringBuilder(text, 0, opening, maximum);
        foreach (Match match in Sentence.Matches(text, opening))
        {
            var sentence = match.Value.Trim();
            if (sentence.Length == 0 || !ScheduleSentence.IsMatch(sentence) &&
                topics?.Any(topic => sentence.Contains(topic, StringComparison.OrdinalIgnoreCase)) != true) continue;
            if (builder.Length + ExcerptGap.Length + sentence.Length > maximum)
            {
                if (maximum - builder.Length < ExcerptGap.Length + 24) break;
                continue;
            }
            builder.Append(ExcerptGap).Append(sentence);
        }
        return builder.ToString();
    }

    internal static IReadOnlyList<AcademicQqMention> MentionsOf(CanonicalMessage? message) => message is null ? [] :
        message.Elements.Where(element => element.Kind == MessageElementKind.Mention)
            .Select(element => QqMention.TryGetTargetId(element, out var target)
                ? new AcademicQqMention(target, element.QqMentionDisplayName, element.IsCurrentQqMentionDisplayName) : null)
            .OfType<AcademicQqMention>().ToArray();

    internal static string PlainText(CanonicalMessage? message)
    {
        if (message is null) return "";
        var plain = string.Join('\n', message.Elements.Where(element => element.Kind == MessageElementKind.Text)
            .Select(element => element.Text));
        return !string.IsNullOrWhiteSpace(plain) ? plain :
            string.Join('\n', message.Elements.Where(element => element.Kind == MessageElementKind.Link)
                .Select(SourceTextEncoding.GetVisibleText));
    }

    internal static TimeSpan InitialLookback(string text, AcademicContextWindow? window = null)
    {
        var before = (window ?? AcademicContextWindow.Default).Before;
        return AcademicHistoricalReference.NeedsLookup(text) || IsShortAnswer(text, NamedTopics(text))
            ? (BackgroundWindow > before ? BackgroundWindow : before) : before;
    }

    private static bool IsSameGroup(CanonicalMessage anchor, CanonicalMessage message) =>
        message.MessageId != anchor.MessageId && message.GroupId == anchor.GroupId &&
        message.Conversation?.Kind != ConversationKind.Private &&
        (anchor.Conversation is null || message.Conversation is null ||
            anchor.Conversation.AccountId == message.Conversation.AccountId);

    private static bool Intervenes(CanonicalMessage anchor, CanonicalMessage other, CanonicalMessage candidate) =>
        candidate.MessageId != other.MessageId &&
        (anchor.ServerTimestampUtc < other.ServerTimestampUtc
            ? candidate.ServerTimestampUtc >= anchor.ServerTimestampUtc && candidate.ServerTimestampUtc <= other.ServerTimestampUtc
            : candidate.ServerTimestampUtc >= other.ServerTimestampUtc && candidate.ServerTimestampUtc <= anchor.ServerTimestampUtc);

    private static bool IsContinuation(string text, HashSet<string> topics) =>
        topics.Count == 0 && text.Length <= 80 && DeadlineLead.IsMatch(text);

    private static bool IsShortAnswer(string text, HashSet<string> topics) =>
        text.Length <= 80 && topics.Count == 0 && (DeadlineLead.IsMatch(text) || FragmentAnswer.IsMatch(text));

    private static HashSet<string> NamedTopics(string text) => Topic.Matches(text)
        .Select(match =>
        {
            var next = match.Index + match.Length;
            var suffix = match.Groups["suffix"].Value;
            var startsClock = suffix.Length > 0 && char.IsDigit(suffix[0]) &&
                next < text.Length && text[next] is ':' or '：' or '点' or '时';
            return TopicLead.Replace(startsClock ? match.Groups["subject"].Value : match.Value, "");
        })
        .Where(value => value.Length >= 4 && !GenericTopic.IsMatch(value))
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static Regex Pattern(string pattern) =>
        new(pattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromSeconds(1));
}
