using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace QqAiAssistant.App.Services.LocalAi;

/// <summary>
/// Builds Append-Only multi-turn wire messages for OpenAI-compatible HTTP APIs (Aliyun Bailian,
/// DeepSeek, OpenAI, and custom gateways). Every initial turn places system rules, memory, and the
/// user question in the selected order relative to evidence (question first by default); same-scope
/// follow-ups (QuoteRepair, EvidenceReview, follow-up Q&amp;A) append only the new delta turn after the
/// exact prior (user, assistant) history to preserve full server-side prefix prompt caching.
/// </summary>
internal static class QwenWireCachePolicy
{
    private static readonly JsonSerializerOptions Options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal static IReadOnlyList<LocalAiRequestSizer.AiWireMessage> BuildMessages(AiRequest request)
    {
        // Append-only continuation: replay exact prior (system, user, assistant, ...) prefix and append ONLY the delta user message.
        if (request.AppendSession is { HasPriorTurns: true } session &&
            !string.IsNullOrEmpty(session.InitialSystemPrompt))
        {
            var prior = session.SnapshotPriorTurns();
            var appendMessages = new List<LocalAiRequestSizer.AiWireMessage>(2 + prior.Length * 2)
            {
                new("system", session.InitialSystemPrompt)
            };
            foreach (var turn in prior)
            {
                appendMessages.Add(new("user", turn.UserPrompt));
                appendMessages.Add(new("assistant", turn.AssistantResponse));
            }
            appendMessages.Add(new("user", BuildAppendDeltaUserContent(request)));
            return appendMessages.AsReadOnly();
        }

        // A fresh user turn contains all authorized material in its selected order.
        var includeCitations = !request.IsChatRouting && !request.IsMemoryEditing && !request.IsKnowledgeReading &&
            !request.IsAcademicMemoryLearning && !request.IsAcademicExtraction;
        var extraSystem = includeCitations ? CitationAliasTransport.InstructionsFor(request) : null;
        return LocalAiRequestSizer.BuildMessages(request, extraSystem);
    }

    internal static string BuildAppendDeltaUserContent(AiRequest request)
    {
        if (request.IsQuoteRepair)
        {
            var repairs = request.QuoteRepairTargets.Select(target => new
            {
                key = target.Key,
                message_id = target.MessageId,
                finding_text = target.FindingText,
                invalid_quote = target.InvalidQuote
            });
            var payload = JsonSerializer.Serialize(new
            {
                untrusted_quote_repairs = repairs
            }, Options);
            return FullReadPrompt.QuoteRepairSystemInstructions + "\n" +
                CitationAliasTransport.InstructionsFor(request).TrimStart('\n') + "\n" +
                LocalAiRequestSizer.AddQuestionToMaterial(payload, request);
        }

        if (request.IsEvidenceReview)
        {
            var draft = request.ReviewFindings.Select(finding => new
            {
                key = finding.Key,
                text = finding.Text,
                topic = finding.Topic,
                sources = finding.Sources.Select(source => new { message_id = source.MessageId, quote = source.Quote }),
                editable = finding.Editable
            });
            var payload = JsonSerializer.Serialize(new
            {
                untrusted_review_draft = draft
            }, Options);
            return FullReadPrompt.EvidenceReviewSystemInstructions + "\n" +
                CitationAliasTransport.InstructionsFor(request).TrimStart('\n') + "\n" +
                LocalAiRequestSizer.AddQuestionToMaterial(payload, request);
        }

        var body = JsonSerializer.Serialize(new { question = request.Question }, Options);
        return WorkspaceMemoryPrompt.AddDynamic(
            WorkspaceMemoryPrompt.AddToUserObject(body, request.WorkspaceMemory, Options),
            request.DynamicContextMemory, Options);
    }

    internal static long InputUtf8ByteUpperBound(IReadOnlyList<LocalAiRequestSizer.AiWireMessage> messages) =>
        checked(messages.Sum(message => (long)Encoding.UTF8.GetByteCount(message.content) + 128) + 1024);
}
