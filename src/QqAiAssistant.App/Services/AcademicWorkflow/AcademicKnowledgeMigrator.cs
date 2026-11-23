using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

/// <summary>
/// Takes the knowledge out of one group's old memory text: one model call reads the text and its saved verbatim quotes
/// and proposes cards that each cite one quote. The program checks every card first (a key must appear in its quote,
/// and the text names no specific date); a card that fails goes to the AI review when the group's rule reviews with
/// AI, and is dropped otherwise. Events and dates are left to the schedule.
/// </summary>
internal static class AcademicKnowledgeMigrator
{
    private const int MaximumQuotes = 200;
    private const int MaximumSummaryCharacters = 16_000;
    // The whole question, memory text and quotes included, stays inside one request's question limit.
    private const int MaximumQuestionCharacters = LocalAiClient.MaximumQuestionCharacters - 1_000;
    private static readonly JsonSerializerOptions WireOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal const string Instruction = """
        下面是某个群此前由模型写的群记忆（derived_group_background，可能过时，只作线索）和它引用的 QQ 原文摘句（quotes 里 id 为 c1、c2……，text 为原文逐字摘录）。
        请从中提取能帮助以后看懂这个群消息的稳定知识，每条写成一张知识卡片：
        - overview：群概况，必写且只写一张。一两句话说明这是什么群、主要发什么或讨论什么、谁的消息算正式（原文明确时），scope 为 group；
        - person：某人是谁、负责什么；
        - place：地点，以及“老地方”这类说法、简称所指的地方；
        - wording：群里的简称、术语、口头说法的含义；
        - convention：长期有效的约定，例如通知以谁为准、作业交到哪里；
        - my_relation：用户本人与这个群或课程的关系，只取原文明确或用户已确认的。
        不要记具体事项、安排、截止，也不要写任何具体日期（如 11月25日、明天、下周三）；每周固定的规律可以记。已经过去或被更正的说法不要记。
        scope：只在这个群成立写 group；对所有群都成立（如学校通用的地名、与用户本人有关的情况）写 global。
        每张卡片给出最能支持它的一条摘句编号 citation；key 是被解释的词或说法（如“老地方”），没有就写 null，写了就必须在该摘句里逐字出现。text 用一句话写清，最多 100 字。
        只输出 JSON 数组：[{"kind":"overview","scope":"group","key":null,"text":"……","citation":"c1"}]。除群概况外没有可记的，就只输出群概况这一张。
        """;

    internal sealed record Proposal(AcademicKnowledgeKind Kind, bool Global, string? Key, string Text, int Citation);

    internal static async Task<IReadOnlyList<AcademicKnowledgeCard>> ReadAsync(ILocalAiClient client, string modelId,
        string? reasoningEffort, AcademicGroupBackground background, bool reviewWithAi, DateTimeOffset now, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(background);
        var summary = MemoryDisplayText.Clean(background.Summary);
        if (summary.Length > MaximumSummaryCharacters) summary = summary[..MaximumSummaryCharacters];
        // The quotes travel inside the question as plain data: an evidence list would be renamed for citation and
        // answered as a chat question, which is not what this reading asks for.
        var question = new System.Text.StringBuilder(Instruction)
            .Append("\n群名：").Append(MemoryDisplayText.Clean(background.GroupName))
            .Append("\nderived_group_background：\n").Append(summary).Append("\nquotes：\n");
        var quotes = new List<AcademicGroupBackgroundCitation>();
        foreach (var citation in background.Citations.Where(citation => !string.IsNullOrWhiteSpace(citation.Quote))
                     .DistinctBy(citation => citation.Quote))
        {
            if (quotes.Count == MaximumQuotes) break;
            var line = JsonSerializer.Serialize(new
            {
                id = "c" + (quotes.Count + 1),
                date = citation.SentAtUtc.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                text = citation.Quote
            }, WireOptions);
            if (question.Length + line.Length + 1 > MaximumQuestionCharacters) break;
            question.Append(line).Append('\n');
            quotes.Add(citation);
        }
        if (quotes.Count == 0) return [];
        var completion = await client.CompleteAsync(new AiRequest(modelId, question.ToString(), [])
            { IsKnowledgeReading = true, ReasoningEffort = reasoningEffort, MaximumOutputTokens = 8192 }, token).ConfigureAwait(false);
        if (completion.Status != AiCompletionStatus.Completed) throw new InvalidDataException("模型没有完成回答");

        var passed = new List<Proposal>();
        var doubtful = new List<Proposal>();
        foreach (var proposal in Parse(completion.Answer, quotes.Count))
            (PassesProgramCheck(proposal, quotes[proposal.Citation].Quote) ? passed : doubtful).Add(proposal);
        if (doubtful.Count > 0 && reviewWithAi)
        {
            var (approved, _) = await AcademicKnowledgeReview.ReviewAsync(client, modelId, reasoningEffort,
                doubtful.Select(proposal => new AcademicKnowledgeReview.Claim(proposal.Text, proposal.Key,
                    quotes[proposal.Citation].Quote)).ToArray(), token).ConfigureAwait(false);
            passed.AddRange(approved.Order().Select(index => doubtful[index]));
        }
        return passed.Select(proposal => ToCard(proposal, background.GroupId, quotes[proposal.Citation], now)).ToArray();
    }

    /// <summary>The program's check: a key appears in its quote, and the text names no specific date.</summary>
    internal static bool PassesProgramCheck(Proposal proposal, string quote) =>
        (proposal.Key is null || AcademicKnowledgeText.Mentions(quote, proposal.Key)) &&
        !AcademicNoticeExtractor.MentionsSpecificDate(proposal.Text);

    internal static IReadOnlyList<Proposal> Parse(string answer, int quoteCount)
    {
        using var document = JsonDocument.Parse(AcademicKnowledgeReview.JsonArrayText(answer), new JsonDocumentOptions { MaxDepth = 8 });
        if (document.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidDataException("知识卡片输出不是数组。");
        var result = new List<Proposal>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var kind = Text(item, "kind") switch
            {
                "overview" => AcademicKnowledgeKind.Overview,
                "person" => AcademicKnowledgeKind.Person,
                "place" => AcademicKnowledgeKind.Place,
                "wording" => AcademicKnowledgeKind.Wording,
                "convention" => AcademicKnowledgeKind.Convention,
                "my_relation" => AcademicKnowledgeKind.MyRelation,
                _ => (AcademicKnowledgeKind?)null
            };
            var text = Text(item, "text")?.Trim();
            var key = Text(item, "key")?.Trim();
            var citation = Text(item, "citation")?.Trim();
            if (kind is null || !AcademicKnowledgeText.ValidText(text, AcademicKnowledgeCard.MaximumModelTextLength) ||
                text!.Contains('\n') || citation is null || !citation.StartsWith('c') ||
                !int.TryParse(citation.AsSpan(1), out var number) || number < 1 || number > quoteCount) continue;
            if (string.IsNullOrEmpty(key)) key = null;
            else if (!AcademicKnowledgeText.ValidText(key, AcademicKnowledgeCard.MaximumKeyLength) || key.Contains('\n')) continue;
            result.Add(new Proposal(kind.Value, kind != AcademicKnowledgeKind.Overview && Text(item, "scope") == "global",
                kind == AcademicKnowledgeKind.Overview ? null : key, text, number - 1));
        }
        return result;
    }

    private static AcademicKnowledgeCard ToCard(Proposal proposal, string groupId, AcademicGroupBackgroundCitation citation,
        DateTimeOffset now) =>
        new(Guid.NewGuid().ToString("N"), proposal.Kind, proposal.Text, proposal.Global ? null : groupId,
            AcademicKnowledgeOrigin.Migration, AcademicKnowledgeStatus.ModelProposed, now.ToUniversalTime(), citation.SentAtUtc)
        {
            Key = proposal.Key,
            SourceGroupId = proposal.Global ? groupId : null,
            Citations = [new AcademicKnowledgeCitation(groupId, citation.MessageId, citation.Quote, citation.SentAtUtc)]
        };

    private static string? Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
