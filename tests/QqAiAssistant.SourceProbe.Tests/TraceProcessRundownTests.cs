using System.Xml.Linq;
using QqAiAssistant.SourceProbe;
using Xunit;

namespace QqAiAssistant.SourceProbe.Tests;

public sealed class TraceProcessRundownTests
{
    [Fact]
    public void FourProcessEventTypesAreCountedAndEndRundownIsNotAnExit()
    {
        var report = new LoginTraceReport();
        var catalog = new TraceProcessCatalog();
        LoginTraceAnalyzer.ObserveProcessEvent(report, catalog, TraceProcessEventKind.Start, 20, 1, 100, 20);
        LoginTraceAnalyzer.ObserveProcessEvent(report, catalog, TraceProcessEventKind.StartRundown, 10, 1, 0, 20);
        LoginTraceAnalyzer.ObserveProcessEvent(report, catalog, TraceProcessEventKind.Stop, 10, 1, 110, 20);
        LoginTraceAnalyzer.ObserveProcessEvent(report, catalog, TraceProcessEventKind.EndRundown, 20, 1, 120, 20);

        Assert.Equal(1, report.ProcessStartEvents);
        Assert.Equal(1, report.ProcessStartRundownEvents);
        Assert.Equal(1, report.ProcessStopEvents);
        Assert.Equal(1, report.ProcessEndRundownEvents);
        Assert.True(report.RootPidObservedInEndRundown);
        Assert.False(report.RootPidObservedOnlyInEndRundown);
        Assert.True(catalog.SelectTree(20));
        Assert.True(catalog.Contains(20, 121)); // DCStop must not close the lifetime.
        Assert.False(report.LoginObserved);
        Assert.False(report.PathsVerified);
        Assert.False(report.CompletenessAsserted);
    }

    [Fact]
    public void EndpointOnlyRootDoesNotInventLifetimeOrClaimItsPossibleChildren()
    {
        var report = new LoginTraceReport();
        var catalog = new TraceProcessCatalog();
        catalog.Start(21, 20, 105, false);
        LoginTraceAnalyzer.ObserveProcessEvent(report, catalog, TraceProcessEventKind.EndRundown, 20, 1, 120, 20);

        Assert.True(report.RootPidObservedInEndRundown);
        Assert.True(report.RootPidObservedOnlyInEndRundown);
        Assert.False(catalog.SelectTree(20));
        Assert.Equal(0, catalog.RootInstances);
        Assert.Equal(0, catalog.TreeInstances);
        Assert.False(catalog.Contains(20, 110));
        Assert.False(catalog.Contains(21, 110));
        Assert.False(report.Completed);
        Assert.False(report.LoginObserved);
        Assert.False(report.PathsVerified);
        Assert.Empty(report.NonDPaths);
    }

    [Fact]
    public void UnrelatedEndRundownDoesNotMarkRequestedRootAsObserved()
    {
        var report = new LoginTraceReport();
        var catalog = new TraceProcessCatalog();
        LoginTraceAnalyzer.ObserveProcessEvent(report, catalog, TraceProcessEventKind.EndRundown, 10, 1, 120, 20);
        Assert.Equal(1, report.ProcessEndRundownEvents);
        Assert.False(report.RootPidObservedInEndRundown);
        Assert.False(report.RootPidObservedOnlyInEndRundown);
        Assert.False(catalog.SelectTree(10));
    }

    [Theory]
    [InlineData(0)] // Start
    [InlineData(1)] // Start rundown
    [InlineData(2)] // Stop
    public void PriorRootEventIsNotMislabelledAsEndpointOnly(int eventKind)
    {
        var report = new LoginTraceReport();
        var catalog = new TraceProcessCatalog();
        LoginTraceAnalyzer.ObserveProcessEvent(report, catalog, (TraceProcessEventKind)eventKind, 20, 1, 100, 20);
        LoginTraceAnalyzer.ObserveProcessEvent(report, catalog, TraceProcessEventKind.EndRundown, 20, 1, 120, 20);
        Assert.True(report.RootPidObservedInEndRundown);
        Assert.False(report.RootPidObservedOnlyInEndRundown);
        Assert.False(report.LoginObserved);
        Assert.False(report.PathsVerified);
    }

    [Fact]
    public void DuplicateEndpointSnapshotsDoNotCreateProcessInstances()
    {
        var report = new LoginTraceReport();
        var catalog = new TraceProcessCatalog();
        LoginTraceAnalyzer.ObserveProcessEvent(report, catalog, TraceProcessEventKind.EndRundown, 20, 1, 120, 20);
        LoginTraceAnalyzer.ObserveProcessEvent(report, catalog, TraceProcessEventKind.EndRundown, 20, 1, 121, 20);
        Assert.Equal(2, report.ProcessEndRundownEvents);
        Assert.True(report.RootPidObservedOnlyInEndRundown);
        Assert.False(catalog.SelectTree(20));
        Assert.Equal(0, catalog.RootInstances);
    }

    [Fact]
    public void ShippedDiagnosticProfileExplicitlyRequestsProcessStartRundown()
    {
        // Test metadata copied to the D-drive build directory, not an actual ETL.
        var profile = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "QQAiLoginPaths.wprp"));
        var provider = Assert.Single(profile.Descendants("SystemProvider"));
        var start = Assert.Single(provider.Elements("CaptureStateOnStart"));
        var keyword = Assert.Single(start.Elements("Keyword"));
        Assert.Equal("ProcessThread", (string?)keyword.Attribute("Value"));
        Assert.Equal("Start", (string?)keyword.Attribute("RundownFlag"));
        Assert.Empty(provider.Elements("Stacks"));
    }
}
