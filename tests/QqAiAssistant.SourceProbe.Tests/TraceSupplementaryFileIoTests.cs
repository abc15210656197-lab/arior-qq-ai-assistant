using System.Reflection;
using QqAiAssistant.SourceProbe;
using Xunit;

namespace QqAiAssistant.SourceProbe.Tests;

public sealed class TraceSupplementaryFileIoTests
{
    [Theory]
    [InlineData(72)]
    [InlineData(74)]
    [InlineData(76)]
    [InlineData(77)]
    public void ReadOnlyOrCompletionKindsDoNotBecomeMutationOrReferenceKinds(int opcode)
    {
        var kind = (TraceSupplementaryFileIoKind)opcode;
        var report = new LoginTraceReport();
        Assert.False(TraceSupplementaryFileIo.MayMutate(kind));
        TraceSupplementaryFileIo.Count(report, kind);
        Assert.Equal(1, report.DirectoryEnumerationOperations + report.QueryInfoOperations +
            report.OperationEndEvents + report.DirectoryNotifyOperations);
        Assert.Equal(0, report.WriteOperations);
        Assert.Equal(0, report.PotentialMutationOperations);
        Assert.Equal(0, report.MappedDMutationOperations);
        Assert.False(report.LoginObserved);
        Assert.False(report.PathsVerified);
        Assert.False(report.CompletenessAsserted);
    }

    [Theory]
    [InlineData(73)]
    [InlineData(75)]
    public void FlushAndFileSystemControlRemainConservativeMutationAttempts(int opcode)
    {
        var kind = (TraceSupplementaryFileIoKind)opcode;
        var report = new LoginTraceReport();
        Assert.True(TraceSupplementaryFileIo.MayMutate(kind));
        TraceSupplementaryFileIo.Count(report, kind);
        Assert.Equal(1, report.FlushOperations + report.FileSystemControlOperations);
        Assert.Equal(0, report.WriteOperations);
        // Counting a callback alone cannot manufacture a resolved path or success.
        Assert.Equal(0, report.PotentialMutationOperations);
        Assert.Equal(0, report.MappedDMutationOperations);
        Assert.False(report.PathsVerified);
    }

    [Fact]
    public void SupplementaryCounterInterfaceRetainsNoPathStatusOrPointerArguments()
    {
        var method = Assert.Single(typeof(TraceSupplementaryFileIo)
            .GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly),
            method => method.Name == nameof(TraceSupplementaryFileIo.Count));
        Assert.Equal(new[] { typeof(LoginTraceReport), typeof(TraceSupplementaryFileIoKind) },
            method.GetParameters().Select(parameter => parameter.ParameterType));
        Assert.Equal(new[] { 72, 73, 74, 75, 76, 77 },
            Enum.GetValues<TraceSupplementaryFileIoKind>().Select(kind => (int)kind));
        Assert.DoesNotContain(typeof(TraceSupplementaryFileIo)
            .GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static),
            field => field.FieldType == typeof(string));
    }

    [Theory]
    [InlineData(79)]
    [InlineData(84)]
    [InlineData(86)]
    public void UnsupportedKindsAreNotPromotedToKnownHarmlessEvents(int opcode)
    {
        var kind = (TraceSupplementaryFileIoKind)opcode;
        Assert.Throws<ArgumentOutOfRangeException>(() => TraceSupplementaryFileIo.MayMutate(kind));
        var report = new LoginTraceReport();
        Assert.Throws<ArgumentOutOfRangeException>(() => TraceSupplementaryFileIo.Count(report, kind));
        Assert.Equal(0, report.OperationEndEvents);
    }
}
