using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.OneBotGateway;
using QqAiAssistant.Contracts.Sources;

namespace QqAiAssistant.App.Services;

public static class DiagnosticEvents
{
    private static readonly AsyncLocal<Guid> OperationContext = new();
    internal static Guid CurrentOperationId => OperationContext.Value;
    public static IDisposable BeginOperation()
    {
        var previous = OperationContext.Value;
        OperationContext.Value = Guid.NewGuid();
        return new OperationLease(previous);
    }
    private sealed class OperationLease(Guid previous) : IDisposable
    {
        public void Dispose() => OperationContext.Value = previous;
    }
    public static LocalDiagnosticLog? Current { get; set; }
    public static void Record(DiagnosticOperation operation, DiagnosticOutcome outcome,
        DiagnosticFailure failure = DiagnosticFailure.None, long milliseconds = 0,
        long count = 0, long pages = 0, long tokens = 0,
        DiagnosticSourceKind sourceKind = DiagnosticSourceKind.None, int conversationOrdinal = 0,
        int? httpStatusCode = null, int? apiReturnCode = null,
        SourceReadPhase readPhase = SourceReadPhase.None,
        SourceValidationStage validationStage = SourceValidationStage.None,
        SourceValidationField validationField = SourceValidationField.None,
        SourceValidationReason validationReason = SourceValidationReason.None)
    {
        if (operation == DiagnosticOperation.None) return;
        Current?.TryRecord(new(operation, outcome, failure, Math.Max(0, milliseconds),
            Math.Max(0, count), Math.Max(0, pages), Math.Max(0, tokens))
        {
            OperationId = OperationContext.Value, SourceKind = sourceKind,
            ConversationOrdinal = conversationOrdinal, HttpStatusCode = httpStatusCode, ApiReturnCode = apiReturnCode,
            ReadPhase = readPhase, ValidationStage = validationStage, ValidationField = validationField, ValidationReason = validationReason
        });
    }

    /// <summary>Closed classification of a failed question; never the exception text.</summary>
    public static DiagnosticFailure ForAskAi(Exception exception)
    {
        var code = exception switch
        {
            LocalAiException local => local.Code,
            AiQuestionBudgetException budgeted => budgeted.Code,
            _ => null
        };
        // A full read prefixes the client's code; a direct question carries the bare one.
        if (code?.StartsWith("full_read_", StringComparison.Ordinal) == true) code = code["full_read_".Length..];
        return code switch
        {
            "unauthorized" or "authentication_failed" or "credential_unavailable" => DiagnosticFailure.Authentication,
            "output_limit" => DiagnosticFailure.ModelOutputLimit,
            "unknown_citation" or "citation_unknown" or "citation_format_invalid" or "citation_input_invalid" or "citations_only" or "invalid_findings" or "invalid_evidence_review" =>
                DiagnosticFailure.ModelCitationRejected,
            "incomplete" or "incomplete_stream" or "invalid_response" or "refused" => DiagnosticFailure.ModelIncomplete,
            "empty_response" or "unsupported_response" => DiagnosticFailure.ModelIncomplete,
            "cli_signature_probe_timeout" => DiagnosticFailure.CodexSignatureProbeTimeout,
            "cli_login_probe_timeout" => DiagnosticFailure.CodexLoginProbeTimeout,
            "timeout" => DiagnosticFailure.ModelTimeout,
            "rate_limited" or "provider_rate_limited" => DiagnosticFailure.ModelRateLimited,
            "provider_unavailable" => DiagnosticFailure.ModelUnavailable,
            "provider_transport_failed" => DiagnosticFailure.ModelConnection,
            "resource_limit" or "merge_too_large" or "no_progress" or "input_too_large" or "token_budget_exceeded" => DiagnosticFailure.ModelResourceLimit,
            "response_too_large" => DiagnosticFailure.ModelOutputLimit,
            "model_not_listed" or "cli_unavailable" => DiagnosticFailure.ModelUnavailable,
            "connection_failed" => DiagnosticFailure.ModelConnection,
            "provider_error" => DiagnosticFailure.ModelProviderError,
            "invalid_input" => DiagnosticFailure.ModelRequestInvalid,
            "workspace_memory_unreadable" => DiagnosticFailure.WorkspaceMemoryUnavailable,
            "cli_work_directory" => DiagnosticFailure.StorageDenied,
            _ => DiagnosticFailure.Unexpected
        };
    }

    public static DiagnosticFailure ForHistory(HistoryFailureCode code) => code switch
    {
        HistoryFailureCode.None => DiagnosticFailure.None,
        HistoryFailureCode.StorageWriteDenied or HistoryFailureCode.AccessDenied or HistoryFailureCode.StorageIo => DiagnosticFailure.StorageDenied,
        HistoryFailureCode.InvalidData => DiagnosticFailure.InvalidData,
        HistoryFailureCode.MessageIdentityConflict => DiagnosticFailure.ContentConflict,
        HistoryFailureCode.SourceUnavailable => DiagnosticFailure.SourceUnavailable,
        HistoryFailureCode.CursorMissing => DiagnosticFailure.CursorMissing,
        HistoryFailureCode.CursorRepeated => DiagnosticFailure.CursorRepeated,
        HistoryFailureCode.Incomplete => DiagnosticFailure.Incomplete,
        HistoryFailureCode.SourceTimeout => DiagnosticFailure.SourceTimeout,
        HistoryFailureCode.SourceTransport => DiagnosticFailure.SourceTransport,
        HistoryFailureCode.SourceHttpRejected => DiagnosticFailure.SourceHttpRejected,
        HistoryFailureCode.SourceApiRejected => DiagnosticFailure.SourceApiRejected,
        HistoryFailureCode.SourcePayloadTooLarge => DiagnosticFailure.SourcePayloadTooLarge,
        HistoryFailureCode.SourceInvalidJson => DiagnosticFailure.SourceInvalidJson,
        HistoryFailureCode.SourceInvalidShape => DiagnosticFailure.SourceInvalidShape,
        HistoryFailureCode.SourceIdentityMismatch => DiagnosticFailure.SourceIdentityMismatch,
        HistoryFailureCode.SourceInvalidMessage => DiagnosticFailure.SourceInvalidMessage,
        HistoryFailureCode.SourceUnsupported => DiagnosticFailure.SourceUnsupported,
        HistoryFailureCode.SourceNoHistoryAnchor => DiagnosticFailure.SourceNoHistoryAnchor,
        HistoryFailureCode.RateLimitDeferred => DiagnosticFailure.RateLimitDeferred,
        _ => DiagnosticFailure.Unexpected
    };

    internal static void RecordHistorySource(HistoryFailureCode code, ConversationKind kind, int ordinal,
        long pages, long stored, long elapsedMilliseconds = 0, OneBotGatewayException? source = null, bool recovering = false)
    {
        Current?.TryRecord(CreateHistorySourceEvent(code, kind, ordinal, pages, stored, elapsedMilliseconds, source, recovering));
    }

    internal static LocalDiagnosticEvent CreateHistorySourceEvent(HistoryFailureCode code, ConversationKind kind, int ordinal,
        long pages, long stored, long elapsedMilliseconds = 0, OneBotGatewayException? source = null, bool recovering = false) => new(
            recovering ? DiagnosticOperation.HistoryCursorRecovery : DiagnosticOperation.HistorySourceRead,
            recovering ? DiagnosticOutcome.Changed : DiagnosticOutcome.Failed, ForHistory(code),
            Math.Max(0, elapsedMilliseconds), Math.Max(0, stored), Math.Max(0, pages))
        {
            OperationId = OperationContext.Value,
            SourceKind = kind == ConversationKind.Group ? DiagnosticSourceKind.Group : DiagnosticSourceKind.Private,
            ConversationOrdinal = ordinal, HttpStatusCode = source?.HttpStatusCode, ApiReturnCode = source?.ApiReturnCode,
            ReadPhase = source?.ReadPhase ?? SourceReadPhase.None,
            ValidationStage = source?.ValidationStage ?? SourceValidationStage.None,
            ValidationField = source?.ValidationField ?? SourceValidationField.None,
            ValidationReason = source?.ValidationReason ?? SourceValidationReason.None
        };
}
