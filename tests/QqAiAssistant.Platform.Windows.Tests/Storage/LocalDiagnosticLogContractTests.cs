using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Contracts.Sources;

namespace QqAiAssistant.Platform.Windows.Tests.Storage;

/// <summary>Pure synthetic contracts; never opens a runtime, directory, key, archive or log file.</summary>
public sealed class LocalDiagnosticLogContractTests
{
    [Fact]
    public void EventSchemaHasOnlyClosedEnumsAndNumericCountersNoArbitraryContentField()
    {
        var fields = typeof(LocalDiagnosticEvent).GetProperties(BindingFlags.Public | BindingFlags.Instance);
        Assert.Equal(new[] { "Operation", "Outcome", "Failure", "ElapsedMilliseconds", "Count", "Pages", "Tokens", "ObservedAtUtc", "OperationId", "SourceKind", "ConversationOrdinal", "HttpStatusCode", "ApiReturnCode", "ReadPhase", "ValidationStage", "ValidationField", "ValidationReason" },
            fields.Select(field => field.Name));
        Assert.All(fields, field => Assert.True(field.PropertyType.IsEnum || field.PropertyType == typeof(long) || field.PropertyType == typeof(int) || field.PropertyType == typeof(int?) || field.PropertyType == typeof(DateTimeOffset) || field.PropertyType == typeof(Guid)));
        Assert.DoesNotContain(fields, field => field.PropertyType == typeof(string) || field.PropertyType == typeof(Exception) ||
            field.PropertyType == typeof(Uri) || field.PropertyType == typeof(object));
    }

    [Theory]
    [InlineData("{\"schema\":\"qq-ai-diagnostics/v1\",\"enabled\":true}", true)]
    [InlineData("{\"schema\":\"qq-ai-diagnostics/v1\",\"enabled\":false}", false)]
    public void PreferenceIsAClosedBooleanSchema(string json, bool expected) =>
        Assert.Equal(expected, LocalDiagnosticLog.ParsePreference(Encoding.UTF8.GetBytes(json)));

    [Theory]
    [InlineData("{\"schema\":\"wrong\",\"enabled\":true}")]
    [InlineData("{\"schema\":\"qq-ai-diagnostics/v1\",\"enabled\":true,\"enabled\":false}")]
    [InlineData("{\"schema\":\"qq-ai-diagnostics/v1\",\"enabled\":true,\"text\":\"secret\"}")]
    public void PreferenceRejectsAmbiguousOrExtraFields(string json) =>
        Assert.ThrowsAny<Exception>(() => LocalDiagnosticLog.ParsePreference(Encoding.UTF8.GetBytes(json)));

    [Fact]
    public void NullEventCannotReachTheWriter() => Assert.False(LocalDiagnosticLog.IsValid(null!));

    [Fact]
    public void SourceMetadataIsClosedNumericAndRestrictedToHistoryOperations()
    {
        var item = new LocalDiagnosticEvent(DiagnosticOperation.HistorySourceRead, DiagnosticOutcome.Failed,
            DiagnosticFailure.SourceHttpRejected) { SourceKind = DiagnosticSourceKind.Group, ConversationOrdinal = 2, HttpStatusCode = 401 };
        Assert.True(LocalDiagnosticLog.IsValid(item));
        Assert.False(LocalDiagnosticLog.IsValid(item with { HttpStatusCode = 999 }));
        Assert.False(LocalDiagnosticLog.IsValid(item with { ApiReturnCode = 1 }));
        Assert.False(LocalDiagnosticLog.IsValid(item with { ConversationOrdinal = -1 }));
        Assert.False(LocalDiagnosticLog.IsValid(item with { SourceKind = (DiagnosticSourceKind)999 }));
        Assert.False(LocalDiagnosticLog.IsValid(item with { Operation = DiagnosticOperation.AskAi }));
    }

    [Fact]
    public void ValidationDetailsStayClosedAndAreOnlyAcceptedOnHistorySourceOperations()
    {
        var item = new LocalDiagnosticEvent(DiagnosticOperation.HistorySourceRead, DiagnosticOutcome.Failed,
            DiagnosticFailure.SourceInvalidMessage)
        {
            ReadPhase = SourceReadPhase.InitialPage, ValidationStage = SourceValidationStage.Timestamp,
            ValidationField = SourceValidationField.Time, ValidationReason = SourceValidationReason.OutOfRange
        };
        Assert.True(LocalDiagnosticLog.IsValid(item));
        Assert.False(LocalDiagnosticLog.IsValid(item with { ReadPhase = (SourceReadPhase)999 }));
        Assert.False(LocalDiagnosticLog.IsValid(item with { ValidationStage = (SourceValidationStage)999 }));
        Assert.False(LocalDiagnosticLog.IsValid(item with { ValidationField = (SourceValidationField)999 }));
        Assert.False(LocalDiagnosticLog.IsValid(item with { ValidationReason = (SourceValidationReason)999 }));
        Assert.False(LocalDiagnosticLog.IsValid(item with { Operation = DiagnosticOperation.AskAi }));
    }

    [Fact]
    public void EveryDeclaredOperationOutcomeAndFailureIsAcceptedWithBoundedSyntheticCounters()
    {
        foreach (var operation in Enum.GetValues<DiagnosticOperation>())
        foreach (var outcome in Enum.GetValues<DiagnosticOutcome>())
        foreach (var failure in Enum.GetValues<DiagnosticFailure>())
            Assert.True(LocalDiagnosticLog.IsValid(new(operation, outcome, failure, 10, 20, 3, 120)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void UnknownEnumValuesCannotReachTheWriter(int field)
    {
        var item = field switch
        {
            0 => new LocalDiagnosticEvent((DiagnosticOperation)int.MaxValue, DiagnosticOutcome.Started),
            1 => new LocalDiagnosticEvent(DiagnosticOperation.AskAi, (DiagnosticOutcome)int.MaxValue),
            _ => new LocalDiagnosticEvent(DiagnosticOperation.AskAi, DiagnosticOutcome.Failed, (DiagnosticFailure)int.MaxValue)
        };
        Assert.False(LocalDiagnosticLog.IsValid(item));
    }

    [Theory]
    [InlineData(-1, 0, 0, 0)]
    [InlineData(0, -1, 0, 0)]
    [InlineData(0, 0, -1, 0)]
    [InlineData(0, 0, 0, -1)]
    public void NegativeCountersAreRejected(long elapsed, long count, long pages, long tokens)
    {
        Assert.False(LocalDiagnosticLog.IsValid(new(DiagnosticOperation.Backfill,
            DiagnosticOutcome.Changed, ElapsedMilliseconds: elapsed, Count: count, Pages: pages, Tokens: tokens)));
    }

    [Fact]
    public void MaximumAcceptedNumericValuesStillProduceASmallClosedRecord()
    {
        var item = new LocalDiagnosticEvent(DiagnosticOperation.AskAi, DiagnosticOutcome.Succeeded,
            DiagnosticFailure.None, long.MaxValue, long.MaxValue, long.MaxValue, long.MaxValue);
        Assert.True(LocalDiagnosticLog.IsValid(item));
        var options = new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } };
        var payload = JsonSerializer.Serialize(new
        {
            schema = "qq-ai-diagnostics/v1", utc = DateTimeOffset.UnixEpoch, run = Guid.Empty,
            item.Operation, item.Outcome, item.Failure, item.ElapsedMilliseconds, item.Count, item.Pages,
            item.Tokens, dropped = long.MaxValue
        }, options);
        Assert.InRange(Encoding.UTF8.GetByteCount(payload), 1, 1024);
        using var json = JsonDocument.Parse(payload);
        Assert.Equal("AskAi", json.RootElement.GetProperty("Operation").GetString());
        Assert.Equal("Succeeded", json.RootElement.GetProperty("Outcome").GetString());
        Assert.Equal(long.MaxValue, json.RootElement.GetProperty("Tokens").GetInt64());
        Assert.False(json.RootElement.TryGetProperty("Message", out _));
        Assert.False(json.RootElement.TryGetProperty("Question", out _));
        Assert.False(json.RootElement.TryGetProperty("Answer", out _));
        Assert.False(json.RootElement.TryGetProperty("Exception", out _));
        Assert.False(json.RootElement.TryGetProperty("GroupId", out _));
        Assert.False(json.RootElement.TryGetProperty("Url", out _));
    }

    [Fact]
    public void PublicLimitsStayWithinThePromisedTenMebibyteBudget()
    {
        Assert.Equal(1024 * 1024, LocalDiagnosticLog.MaximumFileBytes);
        Assert.Equal(10, LocalDiagnosticLog.MaximumFiles);
        Assert.Equal(10L * 1024 * 1024, (long)LocalDiagnosticLog.MaximumFileBytes * LocalDiagnosticLog.MaximumFiles);
    }
}
