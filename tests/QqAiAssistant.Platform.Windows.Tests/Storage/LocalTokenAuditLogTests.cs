using System.Reflection;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.Platform.Windows.Tests.Storage;

/// <summary>Pure synthetic contracts; never opens a runtime, directory, key, archive or log file.</summary>
public sealed class LocalTokenAuditLogTests
{
    [Fact]
    public void EventSchemaOnlyAllowsValidatedModelAndEffortStringsBesideClosedEnumsAndNumbers()
    {
        var fields = typeof(LocalTokenAuditEvent).GetProperties(BindingFlags.Public | BindingFlags.Instance);
        var stringFields = fields.Where(field => field.PropertyType == typeof(string)).Select(field => field.Name).Order().ToArray();
        Assert.Equal(["ModelId", "ReasoningEffort"], stringFields);
        Assert.DoesNotContain(fields, field => field.PropertyType == typeof(Exception) ||
            field.PropertyType == typeof(Uri) || field.PropertyType == typeof(object));
    }

    [Fact]
    public void NullAndOutOfRangeValuesAreRejected()
    {
        Assert.False(LocalTokenAuditLog.IsValid(null));

        var valid = new LocalTokenAuditEvent(
            TokenAuditProvider.CodexCli,
            TokenAuditCallKind.AcademicOfficial,
            DiagnosticOutcome.Succeeded,
            DiagnosticFailure.None,
            "gpt-6.1-terra",
            "medium",
            1234)
        {
            InputTokens = 15_000,
            CachedInputTokens = 10_000,
            UncachedInputTokens = 5_000,
            OutputTokens = 400,
            TotalTokens = 15_400,
            WireInputBytes = 42_000
        };
        Assert.True(LocalTokenAuditLog.IsValid(valid));

        Assert.False(LocalTokenAuditLog.IsValid(valid with { Provider = (TokenAuditProvider)999 }));
        Assert.False(LocalTokenAuditLog.IsValid(valid with { CallKind = (TokenAuditCallKind)999 }));
        Assert.False(LocalTokenAuditLog.IsValid(valid with { Outcome = (DiagnosticOutcome)999 }));
        Assert.False(LocalTokenAuditLog.IsValid(valid with { Failure = (DiagnosticFailure)999 }));
        Assert.False(LocalTokenAuditLog.IsValid(valid with { ModelId = "合成群名" }));
        Assert.False(LocalTokenAuditLog.IsValid(valid with { ModelId = "model with space" }));
        Assert.False(LocalTokenAuditLog.IsValid(valid with { ModelId = new string('a', 81) }));
        Assert.False(LocalTokenAuditLog.IsValid(valid with { ReasoningEffort = "ultra" }));
        Assert.False(LocalTokenAuditLog.IsValid(valid with { ElapsedMilliseconds = -1 }));
        Assert.False(LocalTokenAuditLog.IsValid(valid with { InputTokens = -1 }));
        Assert.False(LocalTokenAuditLog.IsValid(valid with { CachedInputTokens = 16_000 }));
        Assert.False(LocalTokenAuditLog.IsValid(valid with { WireInputBytes = -1 }));
        Assert.False(LocalTokenAuditLog.IsValid(valid with { DynamicGroupBackgroundBytes = -1 }));
        Assert.False(LocalTokenAuditLog.IsValid(valid with { ImagesCount = -1 }));
    }

    [Fact]
    public void RotationBoundsStayStrictlyCapped()
    {
        Assert.Equal(1024 * 1024, LocalTokenAuditLog.MaximumFileBytes);
        Assert.Equal(5, LocalTokenAuditLog.MaximumFiles);
        Assert.Equal(5L * 1024 * 1024, (long)LocalTokenAuditLog.MaximumFileBytes * LocalTokenAuditLog.MaximumFiles);
    }
}
