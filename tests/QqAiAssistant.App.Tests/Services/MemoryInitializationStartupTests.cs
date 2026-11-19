using System.IO;
using System.Text.Json;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.Tests.Services;

public sealed class MemoryInitializationStartupTests
{
    [Fact]
    public void Ordinary_launch_never_authorizes_archive_initialization()
    {
        Assert.False(MemoryInitializationStartupArguments.Parse([]).InitializeMemory);
        Assert.False(MemoryInitializationStartupArguments.Parse(["--live"]).InitializeMemory);
        var demo = MemoryInitializationStartupArguments.Parse(["--demo"]);
        Assert.True(demo.Demo);
        Assert.False(demo.InitializeMemory);
    }

    [Fact]
    public void Initialization_requires_an_explicit_live_launch_and_rejects_duplicate_or_ambiguous_modes()
    {
        Assert.True(MemoryInitializationStartupArguments.Parse(["--live", "--initialize-memory"]).InitializeMemory);
        Assert.True(MemoryInitializationStartupArguments.Parse(["--initialize-memory", "--live"]).InitializeMemory);
        string[][] invalid =
        [
            ["--initialize-memory"], ["--demo", "--initialize-memory"], ["--demo", "--live"],
            ["--live", "--live"], ["--LIVE", "--initialize-memory"],
            ["--live", "--initialize-memory", "--initialize-memory"], ["--initialize-memory=all"]
        ];
        foreach (var arguments in invalid)
            Assert.Throws<ArgumentException>(() => MemoryInitializationStartupArguments.Parse(arguments));
    }

    [Fact]
    public void Recent_retry_is_explicit_and_cannot_be_combined_with_rebuild()
    {
        var retry = MemoryInitializationStartupArguments.Parse(["--live", "--retry-failed-memory-week"]);
        Assert.True(retry.RetryFailedRecentWeek);
        Assert.False(retry.InitializeMemory);
        Assert.False(MemoryInitializationStartupArguments.Parse(["--live"]).RetryFailedRecentWeek);
        Assert.Throws<ArgumentException>(() => MemoryInitializationStartupArguments.Parse(["--retry-failed-memory-week"]));
        Assert.Throws<ArgumentException>(() => MemoryInitializationStartupArguments.Parse(["--demo", "--retry-failed-memory-week"]));
        Assert.Throws<ArgumentException>(() => MemoryInitializationStartupArguments.Parse(["--live", "--initialize-memory", "--retry-failed-memory-week"]));
    }

    [Fact]
    public void Receipt_contains_only_fixed_model_identity_status_and_coverage_metadata()
    {
        var state = State();
        using var json = JsonDocument.Parse(MemoryInitializationReceipt.Serialize(state));
        var root = json.RootElement;
        Assert.Equal("codex-cli", root.GetProperty("Provider").GetString());
        Assert.Equal("gpt-6-astra", root.GetProperty("Model").GetString());
        Assert.Equal("xhigh", root.GetProperty("ReasoningEffort").GetString());
        Assert.Equal(100_000, root.GetProperty("ObservedArchivedMessages").GetInt64());
        Assert.Equal(512, root.GetProperty("ObservedReadMessages").GetInt64());
        Assert.Equal("reading", root.GetProperty("Phase").GetString());
        Assert.DoesNotContain(root.EnumerateObject(), property => property.Name is "GroupId" or "GroupName" or "Message" or "Summary" or "AccountId");
    }

    [Fact]
    public void Receipt_rejects_arbitrary_text_fields_and_impossible_coverage()
    {
        var state = State();
        Assert.Throws<InvalidDataException>(() => MemoryInitializationReceipt.Serialize(state with { Failure = "some source or exception text" }));
        Assert.Throws<InvalidDataException>(() => MemoryInitializationReceipt.Serialize(state with { Phase = "some group name" }));
        Assert.Throws<InvalidDataException>(() => MemoryInitializationReceipt.Serialize(state with { ObservedReadMessages = 100_001 }));
        Assert.Throws<InvalidDataException>(() => MemoryInitializationReceipt.Serialize(state with { CompleteGroups = 2 }));
        Assert.Throws<InvalidDataException>(() => MemoryInitializationReceipt.Serialize(state with { UpdatedGroups = 2 }));
    }

    private static MemoryInitializationReceiptState State()
    {
        var start = new DateTimeOffset(2026, 11, 13, 4, 0, 0, TimeSpan.Zero);
        return new(Guid.NewGuid(), 10, start, start.AddMinutes(2), "reading", true, 39, 1, 0, 1, 512, 100_000);
    }
}
