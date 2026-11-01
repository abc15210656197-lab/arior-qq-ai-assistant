using System.Text.Json;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.Mcp.Tests;

public sealed class ScopedMcpToolServiceTests
{
    [Fact]
    public void NoScopeDiscoveryRevealsNoArchiveMetadataAndOtherToolsDoNotRead()
    {
        var data = new McpTestData();
        data.Add("hidden", McpTestData.HiddenGroup, McpTestData.Start, "不可见原文");
        var result = data.Tools.Call("qq_get_active_scope", JsonSerializer.SerializeToElement(new { }));
        Assert.False(result["active"]!.GetValue<bool>());
        Assert.DoesNotContain("不可见", result.ToJsonString());
        foreach (var tool in McpToolCatalog.Names.Skip(1))
        {
            Assert.Throws<NoActiveScopeException>(() => data.Tools.Call(tool, McpTestData.Arguments(Guid.NewGuid())));
        }
        Assert.Equal(0, data.MessageReads);
        Assert.Equal(0, data.MetadataReads);
    }

    [Fact]
    public void DiscoveryPublishesOnlyAuthorizedConditionsAndRejectsArguments()
    {
        var data = new McpTestData();
        var active = data.Authorize();
        var result = data.Tools.Call("qq_get_active_scope", JsonSerializer.SerializeToElement(new { }));
        Assert.Equal(active.Generation.ToString(), result["scope_generation"]!.GetValue<string>());
        Assert.Single(result["group_ids"]!.AsArray());
        Assert.False(result["allow_context"]!.GetValue<bool>());
        Assert.Throws<McpToolExecutionException>(() => data.Tools.Call("qq_get_active_scope", McpTestData.Arguments(active.Generation)));
    }

    [Fact]
    public void SearchNeverReturnsCrossGroupOrEndBoundaryMessages()
    {
        var data = new McpTestData();
        var active = data.Authorize();
        var included = data.Add("visible", McpTestData.Group, McpTestData.Start, "校园卡允许命中");
        data.Add("hidden", McpTestData.HiddenGroup, McpTestData.Start, "校园卡不允许群");
        data.Add("before", McpTestData.Group, McpTestData.Start.AddTicks(-1), "校园卡开始之前");
        data.Add("end", McpTestData.Group, McpTestData.End, "校园卡结束边界");
        var result = data.Tools.Call("qq_search_messages", McpTestData.Arguments(active.Generation, ("query", "校园卡")));
        var match = Assert.Single(result["matches"]!.AsArray());
        Assert.Equal(included.MessageId, match!["message_id"]!.GetValue<string>());
        Assert.Contains(included.MessageId, match["citation"]!.GetValue<string>());
        Assert.DoesNotContain("不允许群", result.ToJsonString());
        Assert.DoesNotContain("开始之前", result.ToJsonString());
        Assert.DoesNotContain("结束边界", result.ToJsonString());
    }

    [Fact]
    public void CallerCannotWidenGroupsOrTimeAndNarrowingPrecedesResultLimit()
    {
        var data = new McpTestData();
        var active = data.Authorize();
        data.Add("first", McpTestData.Group, McpTestData.Start, "通知", "first-sender");
        var expected = data.Add("later", McpTestData.Group, McpTestData.Start.AddMinutes(10), "通知", "target-sender");
        Assert.Equal("outside_scope", Assert.Throws<McpToolExecutionException>(() => data.Tools.Call("qq_search_messages",
            McpTestData.Arguments(active.Generation, ("query", "通知"), ("group_ids", new[] { McpTestData.HiddenGroup })))).Code);
        Assert.Equal("outside_scope", Assert.Throws<McpToolExecutionException>(() => data.Tools.Call("qq_search_messages",
            McpTestData.Arguments(active.Generation, ("query", "通知"), ("start_inclusive", McpTestData.Start.AddMinutes(-1).ToString("O"))))).Code);
        Assert.Equal(0, data.MessageReads);
        var result = data.Tools.Call("qq_search_messages", McpTestData.Arguments(active.Generation,
            ("query", "通知"), ("sender_ids", new[] { "target-sender" }), ("maximum_results", 1)));
        Assert.Equal(expected.MessageId, Assert.Single(result["matches"]!.AsArray())!["message_id"]!.GetValue<string>());
    }

    [Fact]
    public void OldGenerationAndRevocationDuringReadDiscardAllData()
    {
        var data = new McpTestData();
        var old = data.Authorize();
        data.Add("visible", McpTestData.Group, McpTestData.Start, "敏感样例不应返回");
        var smaller = data.Scopes.Propose(new QueryScope([McpTestData.Group], McpTestData.Start, McpTestData.End.AddMinutes(-1)));
        var current = data.Scopes.Apply(smaller, null);
        Assert.Throws<StaleScopeException>(() => data.Tools.Call("qq_list_scope_groups", McpTestData.Arguments(old.Generation)));
        data.OnMessagesRead = data.Scopes.Revoke;
        Assert.Throws<NoActiveScopeException>(() => data.Tools.Call("qq_search_messages", McpTestData.Arguments(current.Generation, ("query", "样例"))));
    }

    [Fact]
    public void ContextRequiresConsentAndRevalidatesAnchorAndBoundaries()
    {
        var data = new McpTestData();
        var unauthorizedContext = data.Authorize();
        var anchor = data.Add("anchor", McpTestData.Group, McpTestData.Start.AddMinutes(1), "anchor");
        var hidden = data.Add("hidden", McpTestData.HiddenGroup, McpTestData.Start, "hidden");
        data.Add("before", McpTestData.Group, McpTestData.Start.AddTicks(-1), "out-of-range");
        data.Add("end", McpTestData.Group, McpTestData.End, "out-of-range");
        Assert.Equal("context_not_authorized", Assert.Throws<McpToolExecutionException>(() => data.Tools.Call("qq_get_message_context",
            McpTestData.Arguments(unauthorizedContext.Generation, ("message_id", anchor.MessageId)))).Code);
        Assert.Equal(0, data.MessageReads);
        var allowed = data.Authorize(allowContext: true);
        Assert.Equal("object_unavailable", Assert.Throws<McpToolExecutionException>(() => data.Tools.Call("qq_get_message_context",
            McpTestData.Arguments(allowed.Generation, ("message_id", hidden.MessageId)))).Code);
        var result = data.Tools.Call("qq_get_message_context", McpTestData.Arguments(allowed.Generation,
            ("message_id", anchor.MessageId), ("before", 10), ("after", 10)));
        Assert.Single(result["messages"]!.AsArray());
        Assert.DoesNotContain("out-of-range", result.ToJsonString());
    }

    [Fact]
    public void AttachmentIdsCannotBypassSourceScopeAndTextReadsAreBounded()
    {
        var data = new McpTestData();
        var active = data.Authorize();
        var source = data.Add("visible", McpTestData.Group, McpTestData.Start, "不应混进附件元数据的整条原文");
        var hidden = data.Add("hidden", McpTestData.HiddenGroup, McpTestData.Start, "hidden");
        var end = data.Add("end", McpTestData.Group, McpTestData.End, "end");
        data.Metadata = new McpArchiveMetadata([], [
            new("attachment-visible", source.MessageId, "虚构课件.pdf", "0123456789"),
            new("attachment-hidden", hidden.MessageId, "hidden.pdf", "hidden-text"),
            new("attachment-end", end.MessageId, "end.pdf", "end-text")], []);
        var listed = data.Tools.Call("qq_list_attachments", McpTestData.Arguments(active.Generation));
        Assert.Single(listed["attachments"]!.AsArray());
        Assert.DoesNotContain("整条原文", listed.ToJsonString());
        foreach (var id in new[] { "attachment-hidden", "attachment-end", "attachment-missing" })
        {
            Assert.Equal("object_unavailable", Assert.Throws<McpToolExecutionException>(() => data.Tools.Call("qq_read_attachment_text",
                McpTestData.Arguments(active.Generation, ("attachment_id", id)))).Code);
        }
        var read = data.Tools.Call("qq_read_attachment_text", McpTestData.Arguments(active.Generation,
            ("attachment_id", "attachment-visible"), ("offset", 3), ("maximum_characters", 4)));
        Assert.Equal("3456", read["text"]!.GetValue<string>());
        Assert.Equal(7, read["next_offset"]!.GetValue<int>());
        Assert.Contains(source.MessageId, read["source"]!["citation"]!.GetValue<string>());
    }

    [Fact]
    public void CoverageUsesPointTimeButSyncUsesCurrentDiagnosticsForAuthorizedGroupsOnly()
    {
        var data = new McpTestData();
        var active = data.Authorize();
        data.Metadata = new McpArchiveMetadata([
            new(McpTestData.Group, McpTestData.Start, "import", "visible"),
            new(McpTestData.HiddenGroup, McpTestData.Start, "import", "hidden"),
            new(McpTestData.Group, McpTestData.End, "import", "end")], [], [
            new(McpTestData.Group, McpTestData.Start, "visible"),
            new(McpTestData.HiddenGroup, McpTestData.Start, "hidden"),
            new(McpTestData.Group, McpTestData.End, "end")]);
        var coverage = data.Tools.Call("qq_get_coverage", McpTestData.Arguments(active.Generation));
        Assert.Single(coverage["observations"]!.AsArray());
        Assert.Equal("not_asserted", coverage["completeness"]!.GetValue<string>());
        var sync = data.Tools.Call("qq_get_sync_status", McpTestData.Arguments(active.Generation));
        var current = Assert.Single(sync["states"]!.AsArray());
        Assert.Equal("end", current!["status"]!.GetValue<string>());
        Assert.Equal("latest_current_diagnostic_not_historical_coverage", current["status_semantics"]!.GetValue<string>());
        Assert.Equal("not_asserted", sync["query_window_completeness"]!.GetValue<string>());
        Assert.DoesNotContain("hidden", sync.ToJsonString());
        data.OnMetadataRead = data.Scopes.Revoke;
        Assert.Throws<NoActiveScopeException>(() => data.Tools.Call("qq_get_coverage", McpTestData.Arguments(active.Generation)));
    }

    [Fact]
    public void BackfillWindowOverlapsHistoricalScopeDespiteALaterObservationAndIsClipped()
    {
        var data = new McpTestData();
        var active = data.Authorize();
        var observed = McpTestData.End.AddDays(10);
        data.Metadata = new McpArchiveMetadata([
            new(McpTestData.Group, observed, "napcat-backfill", "requested_only",
                McpTestData.Start.AddHours(-1), McpTestData.End.AddHours(1)),
            new(McpTestData.HiddenGroup, observed, "napcat-backfill", "hidden_window",
                McpTestData.Start, McpTestData.End),
            new(McpTestData.Group, observed, "napcat-backfill", "left_boundary",
                McpTestData.Start.AddHours(-1), McpTestData.Start),
            new(McpTestData.Group, observed, "napcat-backfill", "right_boundary",
                McpTestData.End, McpTestData.End.AddHours(1))], [], []);
        var response = data.Tools.Call("qq_get_coverage", McpTestData.Arguments(active.Generation));
        var observation = Assert.Single(response["observations"]!.AsArray());
        Assert.Equal(observed, observation!["observed_at"]!.GetValue<DateTimeOffset>());
        Assert.Equal(McpTestData.Start, observation["requested_start_inclusive"]!.GetValue<DateTimeOffset>());
        Assert.Equal(McpTestData.End, observation["requested_end_exclusive"]!.GetValue<DateTimeOffset>());
        Assert.Equal("requested_not_verified_coverage", observation["window_semantics"]!.GetValue<string>());
        Assert.Equal("not_asserted", response["completeness"]!.GetValue<string>());
        Assert.DoesNotContain("hidden_window", response.ToJsonString());
        Assert.DoesNotContain("left_boundary", response.ToJsonString());
        Assert.DoesNotContain("right_boundary", response.ToJsonString());
    }

    [Fact]
    public void ExactRequestedEndDoesNotHideBackfillAndUnknownObservationIsNeverInvented()
    {
        var data = new McpTestData();
        var active = data.Authorize();
        data.Metadata = new McpArchiveMetadata([
            new(McpTestData.Group, McpTestData.End, "backfill", "recorded_at_end", McpTestData.Start, McpTestData.End),
            new(McpTestData.Group, default, "backfill", "unknown_observation", McpTestData.Start, McpTestData.End),
            new(McpTestData.Group, default, "backfill", "partial_window", McpTestData.Start),
            new(McpTestData.Group, default, "backfill", "empty_window", McpTestData.End, McpTestData.End),
            new(McpTestData.Group, default, "backfill", "unknown_point")], [], []);
        var response = data.Tools.Call("qq_get_coverage", McpTestData.Arguments(active.Generation));
        Assert.Equal(2, response["observations"]!.AsArray().Count);
        var observations = response["observations"]!.AsArray();
        Assert.Null(observations.Single(node => node!["status"]!.GetValue<string>() == "unknown_observation")!["observed_at"]);
        Assert.Equal(McpTestData.End, observations.Single(node => node!["status"]!.GetValue<string>() == "recorded_at_end")!["observed_at"]!.GetValue<DateTimeOffset>());
        Assert.DoesNotContain("partial_window", response.ToJsonString());
        Assert.DoesNotContain("empty_window", response.ToJsonString());
        Assert.DoesNotContain("unknown_point", response.ToJsonString());
    }

    [Fact]
    public void SyncDiagnosticsRemainUsefulForPastScopesWithoutClaimingPastConnectivity()
    {
        var data = new McpTestData();
        var active = data.Authorize();
        var currentTime = McpTestData.End.AddDays(20);
        data.Metadata = new McpArchiveMetadata([], [], [
            new(McpTestData.Group, McpTestData.Start, "old_status"),
            new(McpTestData.Group, currentTime, "paused_now"),
            new(McpTestData.HiddenGroup, currentTime, "hidden_now")]);
        var response = data.Tools.Call("qq_get_sync_status", McpTestData.Arguments(active.Generation));
        var diagnostic = Assert.Single(response["states"]!.AsArray());
        Assert.Equal("paused_now", diagnostic!["status"]!.GetValue<string>());
        Assert.Equal(currentTime, diagnostic["observed_at"]!.GetValue<DateTimeOffset>());
        Assert.Equal("latest_current_diagnostic_not_historical_coverage", diagnostic["status_semantics"]!.GetValue<string>());
        Assert.Equal("not_asserted", response["query_window_completeness"]!.GetValue<string>());
        Assert.DoesNotContain("old_status", response.ToJsonString());
        Assert.DoesNotContain("hidden_now", response.ToJsonString());
        Assert.Equal(0, data.MessageReads);
        data.OnMetadataRead = data.Scopes.Revoke;
        Assert.Throws<NoActiveScopeException>(() => data.Tools.Call("qq_get_sync_status", McpTestData.Arguments(active.Generation)));
    }

    [Theory]
    [InlineData("{\"query\":\"x\",\"maximum_results\":\"100\"}")]
    [InlineData("{\"query\":\"x\",\"maximum_results\":101}")]
    [InlineData("{\"query\":\"x\",\"start_inclusive\":\"2026-08-18T08:00:00\"}")]
    [InlineData("{\"query\":\"x\",\"group_ids\":[]}")]
    [InlineData("{\"query\":\"x\",\"write_action\":\"send_msg\"}")]
    public void InvalidAndUnknownSearchArgumentsAreRejected(string fields)
    {
        var data = new McpTestData();
        var active = data.Authorize();
        var node = System.Text.Json.Nodes.JsonNode.Parse(fields)!.AsObject();
        node["scope_generation"] = active.Generation.ToString();
        Assert.Throws<McpToolExecutionException>(() => data.Tools.Call("qq_search_messages", JsonSerializer.SerializeToElement(node)));
    }
}
