using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.OneBotGateway;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class HistoryValidationDiagnosticTests
{
    [Fact]
    public void DiagnosticMappingCarriesClosedFieldsButNeverTheExceptionText()
    {
        var error = new OneBotGatewayException("Synthetic secret should never be logged", OneBotGatewayFailure.InvalidMessage,
            readPhase: SourceReadPhase.CursorProbe, validationStage: SourceValidationStage.Timestamp,
            validationField: SourceValidationField.Time, validationReason: SourceValidationReason.OutOfRange);
        using var operation = DiagnosticEvents.BeginOperation();
        var item = DiagnosticEvents.CreateHistorySourceEvent(HistoryFailureCode.SourceInvalidMessage,
            ConversationKind.Group, 2, 3, 40, 50, error);
        Assert.True(LocalDiagnosticLog.IsValid(item));
        Assert.NotEqual(Guid.Empty, item.OperationId);
        Assert.Equal(SourceReadPhase.CursorProbe, item.ReadPhase);
        Assert.Equal(SourceValidationStage.Timestamp, item.ValidationStage);
        Assert.Equal(SourceValidationField.Time, item.ValidationField);
        Assert.Equal(SourceValidationReason.OutOfRange, item.ValidationReason);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(item), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("full_read_output_limit", DiagnosticFailure.ModelOutputLimit)]
    [InlineData("full_read_unknown_citation", DiagnosticFailure.ModelCitationRejected)]
    [InlineData("full_read_invalid_findings", DiagnosticFailure.ModelCitationRejected)]
    [InlineData("full_read_timeout", DiagnosticFailure.ModelTimeout)]
    [InlineData("timeout", DiagnosticFailure.ModelTimeout)]
    [InlineData("authentication_failed", DiagnosticFailure.Authentication)]
    [InlineData("rate_limited", DiagnosticFailure.ModelRateLimited)]
    [InlineData("unauthorized", DiagnosticFailure.Authentication)]
    [InlineData("something_new", DiagnosticFailure.Unexpected)]
    public void FailedQuestionIsRecordedWithItsClosedFailureKind(string code, DiagnosticFailure expected)
    {
        // A failed question used to be recorded only as Unexpected, hiding e.g. an output overflow.
        Assert.Equal(expected, DiagnosticEvents.ForAskAi(new QqAiAssistant.App.Services.LocalAi.LocalAiException(code, "synthetic secret text")));
        Assert.Equal(DiagnosticFailure.Unexpected, DiagnosticEvents.ForAskAi(new InvalidOperationException("synthetic")));
        // With a per-question budget the same code arrives wrapped with the budget status.
        Assert.Equal(expected, DiagnosticEvents.ForAskAi(new AiQuestionBudgetException(code, "synthetic", new AiQuestionBudgetStatus(0, null, 1, 1, 0, 0, 0))));
    }

    [Fact]
    public void MissingKernelAnchorIsRecordedAsItsOwnFailureNotUnexpected()
    {
        // SnowLuma has no paging start for a group it has not seen live; that is by design.
        Assert.Equal(DiagnosticFailure.SourceNoHistoryAnchor, DiagnosticEvents.ForHistory(HistoryFailureCode.SourceNoHistoryAnchor));
        var item = DiagnosticEvents.CreateHistorySourceEvent(HistoryFailureCode.SourceNoHistoryAnchor, ConversationKind.Group, 1, 0, 0);
        Assert.True(LocalDiagnosticLog.IsValid(item));
    }

    [Theory]
    [InlineData(SourceValidationField.Time, SourceValidationReason.OutOfRange, "发送时间：超出可用范围")]
    [InlineData(SourceValidationField.Url, SourceValidationReason.AttributeTooLong, "附件或分享链接：属性过长")]
    [InlineData(SourceValidationField.Text, SourceValidationReason.UnsupportedControl, "正文：包含不支持的控制字符")]
    public void VisibleFailureReasonUsesClosedLabelsAndNeverEchoesProviderDetails(
        SourceValidationField field, SourceValidationReason reason, string expected)
    {
        var source = new OneBotGatewayException("secret-account-123456 https://secret.invalid/?token=secret",
            OneBotGatewayFailure.InvalidMessage, validationField: field, validationReason: reason);
        var text = ConversationHistoryBackfill.SourceFailureText(HistoryFailureCode.SourceInvalidMessage, source);
        Assert.Contains(expected, text, StringComparison.Ordinal);
        Assert.Contains("可重试", text, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("123456", text, StringComparison.Ordinal);
    }
}
