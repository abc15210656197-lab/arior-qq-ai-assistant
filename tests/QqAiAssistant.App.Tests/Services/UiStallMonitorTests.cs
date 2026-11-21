using System.Windows.Threading;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>Synthetic clock and operations; never attaches to a real dispatcher or writes the diagnostic log.</summary>
public sealed class UiStallMonitorTests
{
    private sealed class Harness
    {
        internal long Now;
        internal int Context;
        internal readonly List<(long Milliseconds, int Context, DispatcherPriority Priority)> Records = [];
        internal readonly UiStallMonitor Monitor;

        internal Harness() => Monitor = new UiStallMonitor(() => Context, () => Now,
            (milliseconds, context, priority) => Records.Add((milliseconds, context, priority)));

        internal void Run(long milliseconds, DispatcherPriority priority = DispatcherPriority.Normal)
        {
            var operation = new object();
            Monitor.OperationStarted(operation, priority);
            Now += milliseconds;
            Monitor.OperationFinished(operation);
        }
    }

    [Fact]
    public void A_long_operation_is_recorded_with_its_priority_and_context()
    {
        var harness = new Harness { Now = 10_000, Context = UiStallMonitor.SettingsVisible | UiStallMonitor.HistoryBackfill };
        harness.Run(900, DispatcherPriority.Render);
        var record = Assert.Single(harness.Records);
        Assert.Equal(900, record.Milliseconds);
        Assert.Equal(DispatcherPriority.Render, record.Priority);
        Assert.Equal(UiStallMonitor.SettingsVisible | UiStallMonitor.HistoryBackfill, record.Context);
    }

    [Fact]
    public void Context_is_read_when_the_operation_starts()
    {
        var harness = new Harness { Now = 10_000, Context = UiStallMonitor.SettingsVisible };
        var operation = new object();
        harness.Monitor.OperationStarted(operation, DispatcherPriority.DataBind);
        harness.Context = UiStallMonitor.AiQuestion;
        harness.Now += 900;
        harness.Monitor.OperationFinished(operation);
        Assert.Equal(UiStallMonitor.SettingsVisible, Assert.Single(harness.Records).Context);
    }

    [Fact]
    public void A_short_operation_is_not_recorded()
    {
        var harness = new Harness { Now = 10_000 };
        harness.Run(300);
        Assert.Empty(harness.Records);
    }

    [Fact]
    public void An_operation_that_hosted_a_nested_frame_is_not_recorded()
    {
        var harness = new Harness { Now = 10_000 };
        var parent = new object();
        var child = new object();
        harness.Monitor.OperationStarted(parent, DispatcherPriority.Normal);
        harness.Now += 100;
        harness.Monitor.OperationStarted(child, DispatcherPriority.Render);
        harness.Now += 10;
        harness.Monitor.OperationFinished(child);
        harness.Now += 5_000;
        harness.Monitor.OperationFinished(parent);
        Assert.Empty(harness.Records);
    }

    [Fact]
    public void Two_long_stalls_within_two_seconds_produce_one_record()
    {
        var harness = new Harness { Now = 10_000 };
        harness.Run(900);
        harness.Now += 200;
        harness.Run(1_200);
        Assert.Single(harness.Records);

        harness.Now += UiStallMonitor.RecordIntervalMilliseconds;
        harness.Run(800);
        Assert.Equal(2, harness.Records.Count);
    }

    [Fact]
    public void The_settings_closed_bit_lasts_three_seconds()
    {
        var harness = new Harness { Now = 10_000 };
        harness.Monitor.MarkSettingsClosed();
        harness.Now += 1_000;
        harness.Run(900);
        Assert.Equal(UiStallMonitor.SettingsRecentlyClosed, Assert.Single(harness.Records).Context);

        harness.Now = 10_000 + 3_500;
        harness.Run(900);
        Assert.Equal(2, harness.Records.Count);
        Assert.Equal(0, harness.Records[1].Context);
    }

    [Fact]
    public void Unknown_completions_and_a_throwing_context_are_harmless()
    {
        var harness = new Harness { Now = 10_000 };
        harness.Monitor.OperationFinished(new object());
        var monitor = new UiStallMonitor(() => throw new InvalidOperationException(), () => harness.Now,
            (milliseconds, context, priority) => harness.Records.Add((milliseconds, context, priority)));
        var operation = new object();
        monitor.OperationStarted(operation, DispatcherPriority.Background);
        harness.Now += 900;
        monitor.OperationFinished(operation);
        Assert.Equal(0, Assert.Single(harness.Records).Context);
    }
}
