using System.Text.RegularExpressions;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private const string PublicWebInputDescription = "联网检索使用当轮问题。明确要求重新打开链接时，可附上上一轮由你输入且已打开的公开网址。";
    private static readonly Regex ReopenPublicWebLink = new(
        @"^(?:请(?:帮我)?|帮我)?\s*(?:重新|再)?\s*(?:打开|查看)\s*(?:刚才|上一轮|上次)的?(?:那(?:一)?个)?(?:公开)?(?:网页|网址|链接)[。！!？?]?$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private bool _publicWebEnabled;

    public bool PublicWebEnabled
    {
        get => _publicWebEnabled;
        set
        {
            if (_aiBusy || !SetProperty(ref _publicWebEnabled, value)) return;
            OnPropertyChanged(nameof(AiQuestionHint));
            RefreshLocalAiAvailability();
        }
    }

    public string AiQuestionHint => PublicWebEnabled
        ? (_enableAutomaticChatRouting
            ? (_chatScopeManager?.GetCurrent() is not null
                ? "问问这段聊天，或直接提问/记日程/粘贴链接（按需联网）…"
                : "直接提问、记日程或粘贴公开网页链接（自动分流 · 按需联网）…")
            : "提问或粘贴公开网页链接…")
        : HasMentionedAcademicItems
            ? "针对 @ 提及的事项提问，或点「整理为事项」更新日程…"
            : "问问这段聊天…";

    private async Task AskPublicWebAsync(string question, string model, ILocalAiClient client,
        Func<CancellationToken, Task>? ensureRuntime)
    {
        var reasoningEffort = CaptureAiReasoningEffort();
        var effortLabel = AiEffortLabel;
        var settings = IsAiBudgetConfigured ? CaptureAiBudgetSettings() : new();
        AiQuestion = string.Empty;
        _failedAiDraft = string.Empty;
        OnPropertyChanged(nameof(HasRecoverableAiDraft));
        var token = StartAiOperation(question: true);
        var version = _aiOperationVersion;
        AiPendingQuestion = question;
        AiAnswer = string.Empty;
        AiCitations = string.Empty;
        AiEvidenceNotice = string.Empty;
        AiLoadingHeadline = "正在联网检索与回答";
        SetAiStage("准备联网回答");
        AiLoadingDetail = PublicWebInputDescription;
        var budget = new AiQuestionBudgetLedger(settings, request => LocalAiRequestSizer.GetInputUtf8ByteUpperBound(request));
        try
        {
            if (!await BeginPendingChatTurnAsync(question, includeInModelContext: false))
            {
                PreserveAiDraft(question);
                return;
            }
            token.ThrowIfCancellationRequested();
            await ExecuteIsolatedPublicWebCoreAsync(question, model, client, ensureRuntime,
                reasoningEffort, effortLabel, settings, version, token, routedOnDemand: false, existingBudget: budget);
            DiagnosticEvents.Record(DiagnosticOperation.AskAi, DiagnosticOutcome.Succeeded,
                milliseconds: _aiStopwatch?.ElapsedMilliseconds ?? 0, tokens: _answerTokenUsage?.TotalTokens ?? 0);
        }
        catch (OperationCanceledException error)
        {
            if (error is IAiQuestionBudgetFailure failure) ReportAiBudgetFailure(failure);
            PreserveAiDraft(question);
            AiRuntimeStatus = "联网回答已取消，可恢复问题。";
            RecordAiFailure(question, AiRuntimeStatus, cancelled: true);
            DiagnosticEvents.Record(DiagnosticOperation.AskAi, DiagnosticOutcome.Cancelled, DiagnosticFailure.Cancelled);
        }
        catch (Exception error)
        {
            if (error is IAiQuestionBudgetFailure failure)
                ReportAiBudgetFailure(failure);
            PreserveAiDraft(question);
            AiRuntimeStatus = error is LocalAiException or CliProxyRuntimeException or AiQuestionBudgetException
                ? error.Message : "联网请求未完成，可恢复问题后重试。";
            AiEvidenceNotice = AiRuntimeStatus;
            RecordAiFailure(question, AiRuntimeStatus, cancelled: false);
            SetWorkspaceNotice(AiRuntimeStatus);
            DiagnosticEvents.Record(DiagnosticOperation.AskAi, DiagnosticOutcome.Failed, DiagnosticEvents.ForAskAi(error));
        }
        finally
        {
            CaptureRoutingUsage(budget);
            await MarkPendingChatTurnInterruptedAsync();
            await ChatHistorySaveTask;
            FinishAiOperation();
        }
    }

    private async Task ExecuteIsolatedPublicWebCoreAsync(
        string question, string model, ILocalAiClient client, Func<CancellationToken, Task>? ensureRuntime,
        string? reasoningEffort, string effortLabel, AiQuestionBudgetSettings settings, long version,
        CancellationToken token, bool routedOnDemand, AiQuestionBudgetLedger existingBudget,
        bool allowScopedHistory = true)
    {
        string? reopenedUrl = null;
        if (ReopenPublicWebLink.IsMatch(question))
        {
            reopenedUrl = GetPreviouslyOpenedUserWebUrl();
            if (reopenedUrl is null)
            {
                AiAnswer = "请把要打开的公开链接粘贴到当前问题里。";
                AiEvidenceNotice = "未发起公开联网检索。";
                AiRuntimeStatus = "等待公开链接。";
                CaptureQuestionUsage(existingBudget, null);
                AddChatTurn(question, "联网提示", null, token, includeInModelContext: false);
                return;
            }
        }
        var modelLabel = routedOnDemand ? $"{model} · {effortLabel} · 按需联网" : $"{model} · {effortLabel} · 联网";
        IHarnessQuestionSession? session = null;
        var budget = existingBudget;
        try
        {
            if (!routedOnDemand)
                EnterAiLoadingStep("web_prep", AiLoadingStepKind.Web, "正在连接公开网页检索…", "已连接公开网页检索");
            if (ensureRuntime is not null) await ensureRuntime(token);
            if (client is IHarnessQuestionLifecycle lifecycle)
            {
                var options = new HarnessQuestionOptions(Guid.NewGuid(), model, reasoningEffort, budget.NextHarnessLimit(),
                    MaximumOutputTokens: settings.MaximumOutputTokens) { EnablePublicWeb = true };
                session = await lifecycle.BeginQuestionAsync(options, token);
                budget.Track(session);
                client = session;
            }
            else budget.SizeWith(client);

            // The isolated request accepts user input and the single verified URL requested for reopening.
            var webRequest = new AiRequest(model, reopenedUrl is null ? question : $"{question}\n公开链接：{reopenedUrl}", [])
            {
                EnablePublicWeb = true,
                ReasoningEffort = reasoningEffort,
                MaximumOutputTokens = settings.MaximumOutputTokens
            };
            var progress = new Progress<AiStreamingProgress>(update =>
            {
                if (_disposed || !_aiBusy || version != _aiOperationVersion || token.IsCancellationRequested) return;
                if (update.HasContent)
                {
                    SetAiStage("正在组织联网回答");
                    EnterAiLoadingStep("web_answer", AiLoadingStepKind.Render,
                        "正在组织联网回答…", "已完成联网回答",
                        update.ReceivedCharacters > 0 ? $"已接收 {update.ReceivedCharacters:N0} 字符" : null);
                    AiStreamingText = update.Text;
                }
                else if (update.Stage is { Length: > 0 } stage)
                {
                    SetAiStage(stage);
                    var stepKey = stage.Contains("读取网页", StringComparison.Ordinal) ? "web_open" : "web_search";
                    var completed = stepKey == "web_open" ? "已读取相关公开网页" : "已完成公开网页搜索";
                    EnterAiLoadingStep(stepKey, AiLoadingStepKind.Web, stage + "…", completed);
                }
            });
            SetAiStage("正在联网回答");
            AiLoadingDetail = reopenedUrl is null ? "联网检索仅接收当前问题。" : "联网检索接收当前问题和你要求重新打开的公开网址。";
            EnterAiLoadingStep("web_search", AiLoadingStepKind.Web, "正在搜索公开网页…", "已完成公开网页搜索");
            var response = await CompleteChatRouteRequestAsync(client, webRequest, session is null ? budget : null, null, token, progress);
            if (response.Status != AiCompletionStatus.Completed || string.IsNullOrWhiteSpace(response.Answer))
                throw new LocalAiException("incomplete", "联网回答没有完整返回，可恢复问题后重试。");
            var sources = AnswerLinkPolicy.CapturePublicSources(response.PublicWebSources);
            token.ThrowIfCancellationRequested();
            AiAnswer = response.Answer;
            var opened = sources.Count(source => source.WasOpened);
            var prefix = routedOnDemand ? "按需联网" : "联网模式";
            if (reopenedUrl is not null) prefix += " · 重新打开上轮公开链接";
            AiEvidenceNotice = opened > 0 ? $"{prefix} · 已打开 {opened} 个网页"
                : sources.Length > 0 ? $"{prefix} · 已取得搜索出处" : $"{prefix} · 本轮没有可核验的网页出处";
            AiRuntimeStatus = "联网回答已返回。";
            CaptureQuestionUsage(budget, session);
            AddChatTurn(question, modelLabel, null, token, includeInModelContext: false, publicWebSources: sources,
                allowScopedHistory: allowScopedHistory);
        }
        catch (Exception error) when (error is not OperationCanceledException && CaptureHarnessBudgetFailure(session) is { } failure)
        {
            throw new AiQuestionBudgetException(failure.Code, failure.Message, budget.Snapshot, error);
        }
        finally
        {
            if (session is not null)
            {
                budget.Seal(session);
                CaptureQuestionUsage(budget, session);
                try { await session.DisposeAsync(); }
                catch { SetWorkspaceNotice("本次联网会话的结束清理未能确认。"); }
            }
        }
    }

    private string? GetPreviouslyOpenedUserWebUrl()
    {
        var previous = ChatTurns.LastOrDefault(turn => turn.HistoryStatus == ChatHistoryTurnStatus.Completed);
        if (previous?.PublicWebSources is not { Length: > 0 } sources ||
            !GetCurrentEligibleHistoryTurns().Any(turn => ReferenceEquals(turn, previous))) return null;

        var links = LinkDisplayFormatter.ExtractCompactLinks(previous.Question, maxLinks: 2);
        if (links.Count != 1 || !PublicWebService.TryNormalizeUrl(links[0].Uri.AbsoluteUri, out var userUrl)) return null;
        return sources.Any(source => source.WasOpened && PublicWebService.TryNormalizeUrl(source.Url, out var openedUrl) &&
            string.Equals(openedUrl.AbsoluteUri, userUrl.AbsoluteUri, StringComparison.Ordinal)) ? userUrl.AbsoluteUri : null;
    }
}
