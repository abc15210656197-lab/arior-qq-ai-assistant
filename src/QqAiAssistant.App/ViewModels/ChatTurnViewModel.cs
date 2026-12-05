using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.ViewModels;

public sealed record ChatTurnProcessingStepItem(
    Geometry IconGeometry,
    string Title,
    string Detail,
    string ElapsedBadge,
    bool ShowTopLine,
    bool ShowBottomLine)
{
    public bool HasDetail => !string.IsNullOrWhiteSpace(Detail);
}

/// <summary>A completed or interrupted local transcript entry; permission to display is not permission to resend.</summary>
public sealed record ChatTurnViewModel(string Question, string Answer, string Citations,
    string EvidenceNotice, string ModelLabel, IReadOnlyList<AiEvidence>? Sources = null)
{
    public string TurnId { get; init; } = Guid.NewGuid().ToString("N");
    public IReadOnlyList<AttachedDocumentViewModel> QuestionImages { get; init; } = [];
    public DateTimeOffset? StartedAtUtc { get; init; }
    public ChatHistoryScope? ScopeSnapshot { get; init; }
    internal ChatHistoryScope? ContextScope { get; init; }
    internal ChatHistoryMediaScope? MediaScope { get; init; }
    internal ChatHistoryMediaReceipt? MediaReceipt { get; init; }
    internal AiPublicWebSource[]? PublicWebSources { get; init; }
    internal bool IsAcademicChatContext { get; init; }
    internal FullReadAnswerDraft? AnswerDraft { get; init; }
    internal FullReadReviewSnapshot? ReviewSnapshot { get; init; }
    internal CodexCliScopedMedia.AnswerSourceMap? ReviewSourceMap { get; init; }
    internal string FullReadNotice { get; init; } = string.Empty;
    public string? ReviewFeedback { get; init; }
    public bool IsReviewing { get; init; }
    public bool IsReviewed { get; init; }
    /// <summary>
    /// For a recording conversation made in this session: that its chat range was recorded, and the range (null when
    /// none was chosen). One read back from saved history has no record of it.
    /// </summary>
    internal bool AcademicScopeRecorded { get; init; }
    internal QqAiAssistant.Search.Authorization.QueryScope? AcademicScope { get; init; }
    public ObservableCollection<AcademicChatProposalViewModel>? AcademicProposals { get; init; }
    internal ChatHistoryAcademicImport? AcademicImport { get; init; }
    public bool HasAcademicProposals => AcademicProposals is { Count: > 0 };
    public ObservableCollection<KnowledgeChatProposalViewModel>? KnowledgeProposals { get; init; }
    public bool HasKnowledgeProposals => KnowledgeProposals is { Count: > 0 };
    public ObservableCollection<AcademicChatReferenceChip>? ReferencedAcademicItems { get; init; }
    public bool HasReferencedAcademicItems => ReferencedAcademicItems is { Count: > 0 };
    public ChatHistoryTurnStatus HistoryStatus { get; init; } = ChatHistoryTurnStatus.Completed;
    public DateTimeOffset? CompletedAtUtc { get; init; }
    public TimeSpan Elapsed { get; init; }
    public AiTokenUsage? TokenUsage { get; init; }
    public int ModelRequests { get; init; }
    public int UsageReportedRequests { get; init; }
    public IReadOnlyList<ChatHistoryProcessingStep>? ProcessingSteps { get; init; }
    internal ChatHistoryFullReadProgress? FullReadProgress { get; init; }
    public bool HasFullReadProgress => FullReadProgress is not null;
    public FullReadProgressTimeline? FullReadTimeline => FullReadProgress is null ? null :
        FullReadTimelineCache.GetValue(this, static turn => FullReadProgressTimeline.Restore(turn.FullReadProgress!));
    public bool HasProcessingSteps => HasFullReadProgress || ProcessingSteps is { Count: > 0 };
    public string ProcessingStepsHeaderText => HasFullReadProgress ? "全量总结进度" : ProcessingSteps is { Count: > 0 } steps
        ? $"处理步骤（{steps.Count} 步）"
        : string.Empty;
    public string ProcessingStepsElapsedText => Elapsed >= TimeSpan.FromMilliseconds(100)
        ? AiLoadingTrail.FormatElapsed(Elapsed)
        : string.Empty;
    public bool HasProcessingStepsElapsed => ProcessingStepsElapsedText.Length > 0;
    public string SourceWarning
    {
        get
        {
            var warnings = new List<string>();
            if (EvidenceNotice.Contains("处引用编号不属于本次材料", StringComparison.Ordinal))
                warnings.Add("部分结论的出处未核实。请打开原文核对。");
            if (EvidenceNotice.Contains(ExamScheduleEvidence.UnverifiedDateNotice, StringComparison.Ordinal))
                warnings.Add(ExamScheduleEvidence.UnverifiedDateNotice);
            if (EvidenceNotice.Contains(FullReadAiService.OmittedFindingsNotice, StringComparison.Ordinal))
                warnings.Add("已略过缺少有效出处的条目。");
            if (EvidenceNotice.Contains(FullReadAiService.OmittedSourcesNotice, StringComparison.Ordinal))
                warnings.Add("部分引文未能对应原文，已略过对应引用。");
            return string.Join("\n", warnings);
        }
    }
    public bool HasSourceWarning => SourceWarning.Length > 0;
    public bool HasMediaReceipt => MediaReceipt is not null;
    public bool IsPublicWebAnswer => PublicWebSources is not null;
    public string MediaReceiptText => MediaReceipt is { } receipt
        ? $"本轮材料 · QQ 图片 {receipt.SentQqImages} 张 · PDF 画面 {receipt.SentPdfPages} 页 · " +
          $"文件文字 {receipt.ReturnedFileTextPages + receipt.SentAttachedTextUnits} 段 · 手动附图 {receipt.SentAttachedImages} 张"
        : string.Empty;
    private bool UsedExistingArchive => EvidenceNotice.Contains("本题按已有归档回答；部分历史未核对", StringComparison.Ordinal);
    public string UsageText => ModelRequests == 0 ? "未调用模型" : $"{ModelRequests} 次请求累计 · " +
        (TokenUsage is not { } usage ? "用量未知" :
            (UsageReportedRequests < ModelRequests ? "已报告 " : string.Empty) +
            $"{usage.TotalTokens:N0} token（输入 {usage.InputTokens:N0} / 输出 {usage.OutputTokens:N0}" +
            (UsageReportedRequests < ModelRequests ? $"，仅 {UsageReportedRequests}/{ModelRequests} 次请求已报告" : string.Empty) +
            (usage.CachedInputTokens is { } cached ? $"，输入中缓存命中 {cached:N0}" +
                (Math.Max(1, usage.CachedInputReportedRequests) < UsageReportedRequests
                    ? $"，缓存仅 {Math.Max(1, usage.CachedInputReportedRequests)}/{UsageReportedRequests} 次请求已报告" : string.Empty)
                : "，缓存用量未报告") + "）" +
            (UsageReportedRequests < ModelRequests ? " · 其余用量未知" : string.Empty));
    public string CompletionSummary => HistoryStatus != ChatHistoryTurnStatus.Completed ?
        "上次未完成 · 未自动重发" + (ModelRequests > 0 ? " · " + UsageText : string.Empty) :
        (CompletedAtUtc is { } at
            ? $"{at.ToOffset(TimeSpan.FromHours(8)):MM-dd HH:mm:ss} · {Elapsed.TotalSeconds:F1} 秒 · " + UsageText
            : string.Empty) +
        (UsedExistingArchive ? (CompletedAtUtc.HasValue ? " · " : string.Empty) + "基于已有归档，部分历史待补查" : string.Empty);

    // Keep the presentation out of value equality, and avoid carrying a stale cache through `with` clones.
    private static readonly ConditionalWeakTable<ChatTurnViewModel, PresentationDocument> PresentationCache = new();
    private static readonly ConditionalWeakTable<ChatTurnViewModel, IReadOnlyList<ChatTurnProcessingStepItem>> ProcessingStepItemsCache = new();
    private static readonly ConditionalWeakTable<ChatTurnViewModel, FullReadProgressTimeline> FullReadTimelineCache = new();

    // Only newly completed turns opt in. This transient marker is not persisted, compared,
    // or copied by record clones, and a remounted view cannot consume it a second time.
    private static readonly ConditionalWeakTable<ChatTurnViewModel, object> PendingEntrances = new();

    internal void RequestCompletionEntrance() => PendingEntrances.GetValue(this, static _ => new object());
    internal bool TryConsumeCompletionEntrance() => PendingEntrances.Remove(this);

    public PresentationDocument Presentation => PresentationCache.GetValue(this,
        static turn => turn.AnswerDraft is { } draft
            ? AnswerPresentationBuilder.Build(draft, turn.Sources, turn.PublicWebSources)
            : AnswerPresentationBuilder.Build(turn.Answer, turn.Sources, turn.PublicWebSources));

    public IReadOnlyList<ChatTurnProcessingStepItem> ProcessingStepItems => ProcessingStepItemsCache.GetValue(this,
        static turn =>
        {
            if (turn.ProcessingSteps is not { Count: > 0 } steps)
                return [];
            var items = new ChatTurnProcessingStepItem[steps.Count];
            for (var i = 0; i < steps.Count; i++)
            {
                var step = steps[i];
                var elapsedBadge = string.IsNullOrWhiteSpace(step.Elapsed) ? string.Empty : $"  ·  {step.Elapsed}";
                items[i] = new ChatTurnProcessingStepItem(
                    AiLoadingStepViewModel.ResolveIcon(step.Kind),
                    step.Title,
                    step.Detail ?? string.Empty,
                    elapsedBadge,
                    ShowTopLine: i > 0,
                    ShowBottomLine: i < steps.Count - 1);
            }
            return items;
        });
}
