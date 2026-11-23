using System.IO;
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
    private const int MaximumQuoteCharacters = 60_000;

    internal const string Instruction = """
        下面是某个群此前由模型写的群记忆（derived_group_background，可能过时，只作线索）和它引用的 QQ 原文摘句（c1、c2……，为原文逐字摘录）。
        请从中提取能帮助以后看懂这个群消息的稳定知识，每条写成一张知识卡片：
        - person：某人是谁、负责什么；
        - place：地点，以及“老地方”这类说法、简称所指的地方；
        - wording：群里的简称、术语、口头说法的含义；
        - convention：长期有效的约定，例如通知以谁为准、作业交到哪里；
        - my_relation：用户本人与这个群或课程的关系，只取原文明确或用户已确认的。
        不要记具体事项、安排、截止，也不要写任何具体日期（如 11月25日、明天、下周三）；每周固定的规律可以记。已经过去或被更正的说法不要记。
        scope：只在这个群成立写 group；对所有群都成立（如学校通用的地名、与用户本人有关的情况）写 global。
        每张卡片给出最能支持它的一条摘句编号 citation；key 是被解释的词或说法（如“老地方”），没有就写 null，写了就必须在该摘句里逐字出现。text 用一句话写清，最多 100 字。
        只输出 JSON 数组：[{"kind":"person","scope":"group","key":null,"text":"……","citation":"c1"}]。没有可记的就输出 []。
        """;

    internal const string ReviewInstruction = """
        以下知识卡片没有通过本机核对（关键词不在所引摘句里，或内容像是含具体日期）。请逐条对照所附摘句判断：摘句是否支持这条知识，并且它是长期稳定的知识，而不是某次具体安排或日期。
        只输出 JSON 数组：[{"id":"k1","consistent":true}]，不要输出其他内容。
        """;

    internal sealed record Proposal(AcademicKnowledgeKind Kind, bool Global, string? Key, string Text, int Citation);

    internal static async Task<IReadOnlyList<AcademicKnowledgeCard>> ReadAsync(ILocalAiClient client, string modelId,
        string? reasoningEffort, AcademicGroupBackground background, bool reviewWithAi, DateTimeOffset now, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(background);
        var quotes = new List<AcademicGroupBackgroundCitation>();
        var characters = 0;
        foreach (var citation in background.Citations.Where(citation => !string.IsNullOrWhiteSpace(citation.Quote))
                     .DistinctBy(citation => citation.Quote))
        {
            if (quotes.Count == MaximumQuotes || characters + citation.Quote.Length > MaximumQuoteCharacters) break;
            quotes.Add(citation);
            characters += citation.Quote.Length;
        }
        if (quotes.Count == 0) return [];
        var evidence = quotes.Select((citation, index) => new AiEvidence("c" + (index + 1), citation.Quote,
            $"原文摘句 c{index + 1} · {citation.SentAtUtc.ToOffset(TimeSpan.FromHours(8)):yyyy-MM-dd}")).ToArray();
        var question = Instruction + "\n群名：" + MemoryDisplayText.Clean(background.GroupName) +
            "\nderived_group_background：\n" + MemoryDisplayText.Clean(background.Summary);
        var completion = await client.CompleteAsync(new AiRequest(modelId, question, evidence)
            { ReasoningEffort = reasoningEffort, MaximumOutputTokens = 8192 }, token).ConfigureAwait(false);
        if (completion.Status != AiCompletionStatus.Completed) throw new InvalidDataException("群记忆转为知识卡片未完成。");

        var passed = new List<Proposal>();
        var doubtful = new List<Proposal>();
        foreach (var proposal in Parse(completion.Answer, quotes.Count))
            (PassesProgramCheck(proposal, quotes[proposal.Citation].Quote) ? passed : doubtful).Add(proposal);
        if (doubtful.Count > 0 && reviewWithAi)
            passed.AddRange(await ReviewAsync(client, modelId, reasoningEffort, doubtful, quotes, token).ConfigureAwait(false));
        return passed.Select(proposal => ToCard(proposal, background.GroupId, quotes[proposal.Citation], now)).ToArray();
    }

    /// <summary>The program's check: a key appears in its quote, and the text names no specific date.</summary>
    internal static bool PassesProgramCheck(Proposal proposal, string quote) =>
        (proposal.Key is null || AcademicKnowledgeText.Mentions(quote, proposal.Key)) &&
        !AcademicNoticeExtractor.MentionsSpecificDate(proposal.Text);

    internal static IReadOnlyList<Proposal> Parse(string answer, int quoteCount)
    {
        using var document = JsonDocument.Parse(JsonArrayText(answer), new JsonDocumentOptions { MaxDepth = 8 });
        if (document.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidDataException("知识卡片输出不是数组。");
        var result = new List<Proposal>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var kind = Text(item, "kind") switch
            {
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
            result.Add(new Proposal(kind.Value, Text(item, "scope") == "global", key, text, number - 1));
        }
        return result;
    }

    private static async Task<IReadOnlyList<Proposal>> ReviewAsync(ILocalAiClient client, string modelId, string? reasoningEffort,
        IReadOnlyList<Proposal> doubtful, IReadOnlyList<AcademicGroupBackgroundCitation> quotes, CancellationToken token)
    {
        var claims = doubtful.Select((proposal, index) => JsonSerializer.Serialize(new
        {
            id = "k" + (index + 1), text = proposal.Text, key = proposal.Key, quote = quotes[proposal.Citation].Quote
        }));
        var completion = await client.CompleteAsync(new AiRequest(modelId, ReviewInstruction + "\n" + string.Join("\n", claims), [])
            { ReasoningEffort = reasoningEffort, MaximumOutputTokens = 2048 }, token).ConfigureAwait(false);
        // A review that did not complete approves nothing.
        if (completion.Status != AiCompletionStatus.Completed) return [];
        using var document = JsonDocument.Parse(JsonArrayText(completion.Answer), new JsonDocumentOptions { MaxDepth = 6 });
        if (document.RootElement.ValueKind != JsonValueKind.Array) return [];
        var approved = new HashSet<int>();
        foreach (var verdict in document.RootElement.EnumerateArray())
            if (verdict.ValueKind == JsonValueKind.Object && Text(verdict, "id") is { } id && id.StartsWith('k') &&
                int.TryParse(id.AsSpan(1), out var number) && number >= 1 && number <= doubtful.Count &&
                verdict.TryGetProperty("consistent", out var consistent) && consistent.ValueKind == JsonValueKind.True)
                approved.Add(number - 1);
        return approved.Order().Select(index => doubtful[index]).ToArray();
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

    // Models sometimes wrap the array in a code fence or a sentence; only the outermost array is read.
    private static string JsonArrayText(string answer)
    {
        var start = answer.IndexOf('[');
        var end = answer.LastIndexOf(']');
        if (start < 0 || end < start) throw new InvalidDataException("知识卡片输出没有 JSON 数组。");
        return answer[start..(end + 1)];
    }
}
