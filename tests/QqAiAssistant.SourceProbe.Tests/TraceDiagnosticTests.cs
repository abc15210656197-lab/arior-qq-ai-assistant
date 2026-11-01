using QqAiAssistant.SourceProbe;
using Xunit;

namespace QqAiAssistant.SourceProbe.Tests;

public sealed class TraceDiagnosticTests
{
    [Fact]
    public void BoundedMapUpdatesDoNotGrowAndReadRefreshesRecency()
    {
        var map = new BoundedTraceMap<int, string>(2);
        for (var index = 0; index < 10000; index++) map.Set(1, "updated");
        map.Set(2, "second");
        Assert.True(map.TryGet(1, out var value));
        Assert.Equal("updated", value);
        map.Set(3, "third");
        Assert.Equal(2, map.Count);
        Assert.Equal(1, map.Evictions);
        Assert.False(map.TryGet(2, out _));
        Assert.True(map.TryGet(1, out _));
        map.Remove(1);
        Assert.Equal(1, map.Count);
    }

    [Fact]
    public void ProcessTreeExcludesExistingQQAndPidReuseAfterChildExit()
    {
        var catalog = new TraceProcessCatalog();
        catalog.Start(10, 1, 0, true); // Existing ordinary QQ.
        catalog.Start(20, 1, 100.125, false); // Test launcher.
        catalog.Start(21, 20, 101.25, false);
        catalog.Stop(21, 110.5);
        catalog.Start(21, 10, 111.75, false); // Reused PID, unrelated parent.
        Assert.True(catalog.SelectTree(20));
        Assert.Equal(2, catalog.TreeInstances);
        Assert.False(catalog.Contains(10, 105));
        Assert.False(catalog.Contains(21, 101));
        Assert.True(catalog.Contains(21, 105));
        Assert.False(catalog.Contains(21, 110.5));
        Assert.False(catalog.Contains(21, 112));
    }

    [Fact]
    public void ReusedRootPidAndUnknownRootAreRefused()
    {
        var catalog = new TraceProcessCatalog();
        catalog.Start(20, 1, 1, false);
        catalog.Stop(20, 2);
        catalog.Start(20, 1, 3, false);
        Assert.False(catalog.SelectTree(20));
        Assert.Equal(2, catalog.RootInstances);
        Assert.False(catalog.SelectTree(99));
        Assert.Equal(0, catalog.RootInstances);
    }

    [Fact]
    public void RundownOnlyChildIsNotGuessedIntoLaterStartedParent()
    {
        var catalog = new TraceProcessCatalog();
        catalog.Start(20, 1, 100, false);
        catalog.Start(21, 20, 200, true);
        Assert.True(catalog.SelectTree(20));
        Assert.Equal(1, catalog.TreeInstances);
        Assert.False(catalog.Contains(21, 250));
    }

    [Fact]
    public void ProcessCatalogIsBounded()
    {
        var catalog = new TraceProcessCatalog(2);
        catalog.Start(1, 0, 1, false);
        catalog.Start(2, 1, 2, false);
        catalog.Start(3, 1, 3, false);
        Assert.True(catalog.SelectTree(1));
        Assert.Equal(2, catalog.TreeInstances);
        Assert.Equal(1, catalog.LimitEvents);
        Assert.False(catalog.Contains(3, 4));
    }

    [Fact]
    public void PathMapperUsesTraceMappingsAndIdentifiesNonFilesystemPaths()
    {
        var mapper = new TracePathMapper();
        mapper.Add(@"\Device\DiagnosticVolume", "D:", true);
        var mapped = mapper.Map(@"\Device\DiagnosticVolume\cache\file.bin");
        Assert.Equal(@"D:\cache\file.bin", mapped.Path);
        Assert.False(mapped.CurrentMachineFallback);
        Assert.True(mapper.Map(@"\Device\NamedPipe\secret").NonFileSystem);
        Assert.Null(mapper.Map(@"\Device\UnknownDiagnosticVolume\file.bin").Path);
    }

    [Fact]
    public void DiagnosticPathsRedactUserAccountAndNetworkIdentity()
    {
        Assert.Equal(@"C:\Users\<user>\Tencent\<id>\file_<id>.db",
            TracePathMapper.Sanitize(@"C:\Users\private-person\Tencent\123456789\file_ABCDEF0123456789.db"));
        Assert.Equal(@"\\<network-server>\<share>\folder\file.bin",
            TracePathMapper.Sanitize(@"\\private-server\private-share\folder\file.bin"));
        Assert.DoesNotContain("\n", TracePathMapper.Sanitize("C:\\file\nname"));
    }

    [Theory]
    [InlineData(@"C:\unrelated.etl")]
    [InlineData(@"D:\QQ-AI-Assistant\Temp\login-path-traces-other\unrelated.etl")]
    [InlineData(@"D:\QQ-AI-Assistant\Temp\login-path-traces\..\unrelated.etl")]
    public void AnalyzerRejectsPathsOutsideExactManagedTraceRoot(string path)
    {
        var report = LoginTraceAnalyzer.Analyze(path, 123);
        Assert.False(report.Completed);
        Assert.False(report.PathsVerified);
        Assert.False(report.LoginObserved);
        Assert.Empty(report.NonDPaths);
        Assert.Equal("analysis-failed-no-sensitive-error-details", report.Status);
    }
}
