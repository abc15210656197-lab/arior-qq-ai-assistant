using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

/// <summary>
/// A knowledge card the extraction proposed on one message, before it is saved. <see cref="Quote"/> is always text of
/// the message itself. <see cref="Accepted"/> is set when the program's check passed or the AI review approved it.
/// </summary>
internal sealed record AcademicKnowledgeProposal(AcademicSource Source, AcademicKnowledgeKind Kind, bool Global, string? Key,
    string Text, string Quote, bool Accepted)
{
    internal AcademicKnowledgeCard ToCard(DateTimeOffset now) =>
        new(Guid.NewGuid().ToString("N"), Kind, Text, Global ? null : Source.GroupId, AcademicKnowledgeOrigin.Organizing,
            AcademicKnowledgeStatus.ModelProposed, now.ToUniversalTime(), Source.SentAtUtc.ToUniversalTime())
        {
            Key = Key,
            SourceGroupId = Global ? Source.GroupId : null,
            Citations = [new AcademicKnowledgeCitation(Source.GroupId, Source.MessageId, Quote, Source.SentAtUtc.ToUniversalTime())]
        };
}

public sealed partial class AcademicNoticeExtractor
{
    // A bound against runaway output only; the model decides how much a message teaches.
    private const int MaximumKnowledgePerMessage = 32;
    private const int MaximumKnowledgeQuoteLength = 400;

    // A specific day: an absolute date, a relative day, or a weekday tied to one week (下周三, 本周五). A bare weekday
    // or 每周三 is a standing pattern, which stable knowledge may state.
    private static readonly Regex SpecificDay = Pattern(AbsoluteDatePattern +
        "|今天|今日|今晚|明天|明日|明晚|大?后天|昨天|前天|(?:上上|下下|上|本|这|下)(?:个)?(?:周|星期|礼拜)(?:[一二三四五六日天末])?|月底|月初");

    /// <summary>Whether a card's text names a specific date, which belongs to the schedule rather than to knowledge.</summary>
    internal static bool MentionsSpecificDate(string? text) =>
        !string.IsNullOrWhiteSpace(text) && SpecificDay.IsMatch(text);

    /// <summary>
    /// Reads a row's optional knowledge cards and runs the program's check on each: the quote is found in the message,
    /// the key appears in the quote, and the text names no specific date. Like questions, a malformed card is skipped
    /// and never rejects the row.
    /// </summary>
    internal static IEnumerable<AcademicKnowledgeProposal> ReadKnowledge(JsonElement? value, AcademicNotice notice)
    {
        if (value is not { ValueKind: JsonValueKind.Array } cards) yield break;
        var count = 0;
        foreach (var item in cards.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            AcademicKnowledgeKind? kind = Member(item, "kind") switch
            {
                "overview" => AcademicKnowledgeKind.Overview,
                "person" => AcademicKnowledgeKind.Person,
                "place" => AcademicKnowledgeKind.Place,
                "wording" => AcademicKnowledgeKind.Wording,
                "convention" => AcademicKnowledgeKind.Convention,
                "my_relation" => AcademicKnowledgeKind.MyRelation,
                _ => null
            };
            var text = Member(item, "text")?.Trim();
            var key = Member(item, "key")?.Trim();
            var evidence = Member(item, "evidence");
            if (kind is null || !AcademicKnowledgeText.ValidText(text, AcademicKnowledgeCard.MaximumModelTextLength) ||
                text.Contains('\n') || ContainsCitation(text) || !IsText(evidence, 1200, multiline: true)) continue;
            if (string.IsNullOrEmpty(key) || kind == AcademicKnowledgeKind.Overview) key = null;
            else if (!AcademicKnowledgeText.ValidText(key, AcademicKnowledgeCard.MaximumKeyLength) || key.Contains('\n')) continue;
            var found = AcademicQuoteGrounding.Find(notice.Text, evidence, MaximumKnowledgeQuoteLength);
            var grounded = IsText(found, MaximumKnowledgeQuoteLength, multiline: true);
            // A quote the program could not find leaves only the message itself to cite, should the review approve it.
            var quote = grounded ? found! : Bounded(notice.Text.Trim(), MaximumKnowledgeQuoteLength);
            if (quote.Length == 0) continue;
            var passed = grounded && (key is null || AcademicKnowledgeText.Mentions(quote, key)) && !MentionsSpecificDate(text);
            yield return new(notice.Source, kind.Value, kind != AcademicKnowledgeKind.Overview && Member(item, "scope") == "global",
                key, text!, quote, passed);
            if (++count == MaximumKnowledgePerMessage) yield break;
        }

        static string? Member(JsonElement item, string name) =>
            item.TryGetProperty(name, out var member) && member.ValueKind == JsonValueKind.String ? member.GetString() : null;
    }

    /// <summary>
    /// Settles the cards the program's check did not pass: with the rule's AI review on, one separate call judges them
    /// against their message and keeps those it approves; otherwise they are dropped. A review that cannot be had drops
    /// them too and never fails the batch, as knowledge is optional.
    /// </summary>
    private async Task SettleKnowledgeAsync(AcademicExtractionResult result, IEnumerable<AcademicNotice> notices, string? modelId,
        string? reasoningEffort, bool reviewWithAi, CancellationToken cancellationToken)
    {
        result.Knowledge.RemoveAll(proposal => result.Failures.ContainsKey(proposal.Source.MessageId));
        var doubtful = result.Knowledge.Where(proposal => !proposal.Accepted).ToArray();
        if (doubtful.Length == 0) return;
        result.Knowledge.RemoveAll(proposal => !proposal.Accepted);
        if (!reviewWithAi) return;
        var texts = notices.DistinctBy(notice => notice.Source.MessageId, StringComparer.Ordinal)
            .ToDictionary(notice => notice.Source.MessageId, notice => notice.Text, StringComparer.Ordinal);
        (modelId, reasoningEffort) = ReviewModelFor(Options, modelId, reasoningEffort);
        try
        {
            var (approved, usage) = await AcademicKnowledgeReview.ReviewAsync(_client, modelId ?? LocalAiDefaults.PreferredModelId,
                reasoningEffort ?? LocalAiDefaults.ReasoningEffort,
                doubtful.Select(proposal => new AcademicKnowledgeReview.Claim(proposal.Text, proposal.Key,
                    texts.GetValueOrDefault(proposal.Source.MessageId) ?? proposal.Quote)).ToArray(),
                cancellationToken).ConfigureAwait(false);
            result.TokenUsage = AcademicRunTokenUsage.Sum(result.TokenUsage, usage);
            result.Knowledge.AddRange(approved.Order().Select(index => doubtful[index] with { Accepted = true }));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is InvalidDataException or LocalAiException)
        {
            result.TokenUsage = AcademicRunTokenUsage.Sum(result.TokenUsage, ReplyUsage(error));
        }
    }

    internal const string SmallTalkReason = "本机判定整批都是闲聊（如“收到”“哈哈”、表情），未调用模型。";

    /// <summary>
    /// A batch of nothing but small talk gives the model nothing to organize, so it is recorded as background here
    /// without a model call. One message that is not small talk sends the whole batch as before.
    /// </summary>
    private static bool AnswerSmallTalkLocally(AcademicExtractionResult result, IReadOnlyList<AcademicNotice> notices)
    {
        if (notices.Count == 0 || !notices.All(AcademicSmallTalk.IsSmallTalk)) return false;
        foreach (var notice in notices)
        {
            result[notice.Source.MessageId] = [];
            result.DecisionReasons[notice.Source.MessageId] = SmallTalkReason;
        }
        return true;
    }

    private static string Bounded(string text, int maximumLength)
    {
        if (text.Length <= maximumLength) return text;
        var length = char.IsHighSurrogate(text[maximumLength - 1]) ? maximumLength - 1 : maximumLength;
        return text[..length];
    }
}
