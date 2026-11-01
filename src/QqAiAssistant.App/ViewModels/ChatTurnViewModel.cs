using System.Runtime.CompilerServices;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.ViewModels;

/// <summary>A completed or interrupted local transcript entry; permission to display is not permission to resend.</summary>
public sealed record ChatTurnViewModel(string Question, string Answer, string Citations,
    string EvidenceNotice, string ModelLabel, IReadOnlyList<AiEvidence>? Sources = null)
{
    public string TurnId { get; init; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset? StartedAtUtc { get; init; }
    public ChatHistoryScope? ScopeSnapshot { get; init; }
    public ChatHistoryTurnStatus HistoryStatus { get; init; } = ChatHistoryTurnStatus.Completed;
    public DateTimeOffset? CompletedAtUtc { get; init; }
    public TimeSpan Elapsed { get; init; }
    public AiTokenUsage? TokenUsage { get; init; }
    public int ModelRequests { get; init; }
    public int UsageReportedRequests { get; init; }
    public string UsageText => ModelRequests == 0 ? "未调用模型" : $"{ModelRequests} 次请求累计 · " +
        (TokenUsage is not { } usage ? "token 未报告" :
            $"{usage.TotalTokens:N0} token（输入 {usage.InputTokens:N0} / 输出 {usage.OutputTokens:N0}" +
            (UsageReportedRequests < ModelRequests ? $"，仅 {UsageReportedRequests}/{ModelRequests} 次请求已报告" : string.Empty) +
            (usage.CachedInputTokens is { } cached ? $"，输入中缓存命中 {cached:N0}" +
                (Math.Max(1, usage.CachedInputReportedRequests) < UsageReportedRequests
                    ? $"，缓存仅 {Math.Max(1, usage.CachedInputReportedRequests)}/{UsageReportedRequests} 次请求已报告" : string.Empty)
                : "，缓存用量未报告") + "）");
    public string CompletionSummary => HistoryStatus != ChatHistoryTurnStatus.Completed ?
        "上次未完成 · 未自动重发" + (ModelRequests > 0 ? " · " + UsageText : string.Empty) :
        CompletedAtUtc is not { } at ? string.Empty :
        $"{at.ToOffset(TimeSpan.FromHours(8)):MM-dd HH:mm:ss} · {Elapsed.TotalSeconds:F1} 秒 · " + UsageText;

    // Keep the presentation out of value equality, and avoid carrying a stale cache through `with` clones.
    private static readonly ConditionalWeakTable<ChatTurnViewModel, PresentationDocument> PresentationCache = new();

    public PresentationDocument Presentation => PresentationCache.GetValue(this,
        static turn => AnswerPresentationBuilder.Build(turn.Answer, turn.Sources));
}
