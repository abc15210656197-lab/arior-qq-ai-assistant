using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.OneBotGateway;
using QqAiAssistant.Contracts.Sources;

namespace QqAiAssistant.App.Services;

public static class DiagnosticEvents
{
    private static readonly AsyncLocal<Guid> OperationContext = new();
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

    public static DiagnosticFailure ForHistory(HistoryFailureCode code) => code switch
    {
        HistoryFailureCode.None => DiagnosticFailure.None,
        HistoryFailureCode.StorageWriteDenied or HistoryFailureCode.AccessDenied or HistoryFailureCode.StorageIo => DiagnosticFailure.StorageDenied,
        HistoryFailureCode.InvalidData or HistoryFailureCode.MessageIdentityConflict => DiagnosticFailure.InvalidData,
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
