using System.Reflection;
using QqAiAssistant.App.Services;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Tests.Services;

public sealed class SanitizedDemoSessionTests
{
    [Fact]
    public async Task LoadAsync_DerivesFourGroupsAndUtcBoundaries()
    {
        var session = await SanitizedDemoSession.LoadAsync();

        Assert.Equal(21, session.MessageCount);
        Assert.Equal(
            [
                "group-campus-service",
                "group-cs-2026",
                "group-english-2026",
                "group-math-2026"
            ],
            session.Groups.Select(group => group.GroupId));
        Assert.All(
            session.Groups,
            group => Assert.Contains("虚构", group.DisplayName, StringComparison.Ordinal));
        Assert.Equal(
            DateTimeOffset.Parse("2026-08-09T23:50:00Z"),
            session.AvailableStartUtcInclusive);
        Assert.Equal(
            DateTimeOffset.Parse("2026-08-24T08:41:00Z"),
            session.AvailableEndUtcExclusive);

        var academic = Assert.Single(
            session.Groups,
            group => group.GroupId == "group-cs-2026");
        Assert.Equal(12, academic.MessageCount);
        Assert.Equal(
            DateTimeOffset.Parse("2026-08-17T00:10:00Z"),
            academic.StartUtcInclusive);
        Assert.Equal(
            DateTimeOffset.Parse("2026-08-20T04:21:00Z"),
            academic.EndUtcExclusive);
    }

    [Fact]
    public async Task QueryService_SearchesOnlyTheExplicitGroupScope()
    {
        var session = await SanitizedDemoSession.LoadAsync();
        var academicScope = new QueryScope(
            ["group-cs-2026"],
            session.AvailableStartUtcInclusive,
            session.AvailableEndUtcExclusive);

        var hits = session.QueryService.Search(academicScope, "校园卡");

        Assert.Equal(2, hits.Count);
        Assert.All(
            hits,
            hit => Assert.Equal("group-cs-2026", hit.GroupId));
        Assert.DoesNotContain(
            hits,
            hit => hit.GroupId == "group-campus-service");

        var campusScope = new QueryScope(
            ["group-campus-service"],
            session.AvailableStartUtcInclusive,
            session.AvailableEndUtcExclusive);
        var campusHits = session.QueryService.Search(campusScope, "校园卡");
        var campusHit = Assert.Single(campusHits);
        Assert.Equal("group-campus-service", campusHit.GroupId);
    }

    [Fact]
    public async Task QueryService_UsesInclusiveStartAndExclusiveEnd()
    {
        var session = await SanitizedDemoSession.LoadAsync();
        var scope = new QueryScope(
            ["group-cs-2026"],
            DateTimeOffset.Parse("2026-08-18T02:15:00Z"),
            DateTimeOffset.Parse("2026-08-18T02:22:00Z"));

        var hits = session.QueryService.Search(scope, "校园卡");

        var hit = Assert.Single(hits);
        Assert.Equal(
            DateTimeOffset.Parse("2026-08-18T02:15:00Z"),
            hit.ServerTimestampUtc);
    }

    [Fact]
    public void PublicFactory_DoesNotAcceptAUserControlledPath()
    {
        var publicConstructors = typeof(SanitizedDemoSession)
            .GetConstructors(BindingFlags.Instance | BindingFlags.Public);
        var publicStaticMethods = typeof(SanitizedDemoSession)
            .GetMethods(BindingFlags.Static | BindingFlags.Public)
            .Where(method => method.DeclaringType == typeof(SanitizedDemoSession))
            .ToArray();

        Assert.Empty(publicConstructors);
        var factory = Assert.Single(publicStaticMethods);
        Assert.Equal(nameof(SanitizedDemoSession.LoadAsync), factory.Name);
        Assert.DoesNotContain(
            factory.GetParameters(),
            parameter => parameter.ParameterType == typeof(string) ||
                parameter.ParameterType == typeof(FileInfo) ||
                parameter.ParameterType == typeof(DirectoryInfo));
    }
}
