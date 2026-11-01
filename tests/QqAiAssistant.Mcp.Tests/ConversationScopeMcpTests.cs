using System.Text.Json;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.Mcp.Tests;

public sealed class ConversationScopeMcpTests
{
    [Fact]
    public void MixedScopePublishesTypedKeysWithoutMasqueradingPrivateAsGroup()
    {
        var (data, active, privateKey) = Create();
        var scope = data.Tools.Call("qq_get_active_scope", JsonSerializer.SerializeToElement(new { }));
        Assert.Equal(2, scope["conversation_ids"]!.AsArray().Count);
        Assert.Equal("456", Assert.Single(scope["group_ids"]!.AsArray())!.GetValue<string>());
        var result = data.Tools.Call("qq_list_scope_groups", McpTestData.Arguments(active.Generation));
        Assert.Equal(2, result["conversations"]!.AsArray().Count);
        Assert.Single(result["groups"]!.AsArray());
        Assert.Contains(result["conversations"]!.AsArray(), item => item!["conversation_id"]!.GetValue<string>() == privateKey
            && item["conversation_kind"]!.GetValue<string>() == "private" && item["display_name"]!.GetValue<string>() == "合成好友");
        Assert.DoesNotContain("未授权好友", result.ToJsonString());
    }

    [Fact]
    public void PrivateSearchUsesExplicitConversationFilterAndStillRejectsWidening()
    {
        var (data, active, privateKey) = Create();
        var result = data.Tools.Call("qq_search_messages", McpTestData.Arguments(active.Generation,
            ("query", "通知"), ("conversation_ids", new[] { privateKey })));
        var match = Assert.Single(result["matches"]!.AsArray());
        Assert.Equal("private", match!["conversation_kind"]!.GetValue<string>());
        Assert.Null(match["group_id"]);
        Assert.Equal(privateKey, match["conversation_id"]!.GetValue<string>());
        Assert.Equal(2, data.Tools.Call("qq_search_messages", McpTestData.Arguments(active.Generation,
            ("query", "通知")))["matches"]!.AsArray().Count);
        Assert.Throws<McpToolExecutionException>(() => data.Tools.Call("qq_search_messages",
            McpTestData.Arguments(active.Generation, ("query", "通知"), ("conversation_ids", new[] { "qqdm:123:999" }))));
        Assert.Throws<McpToolExecutionException>(() => data.Tools.Call("qq_search_messages",
            McpTestData.Arguments(active.Generation, ("query", "通知"), ("group_ids", new[] { privateKey }))));
        Assert.Throws<McpToolExecutionException>(() => data.Tools.Call("qq_search_messages",
            McpTestData.Arguments(active.Generation, ("query", "通知"), ("group_ids", new[] { "456" }),
                ("conversation_ids", new[] { privateKey }))));
    }

    [Fact]
    public void MoreThanThreeConversationStatesAndPagedZeroMessageCatalogAreAvailable()
    {
        var data = new McpTestData();
        var keys = Enumerable.Range(1, 5).Select(index => index.ToString()).ToArray();
        var active = Authorize(data, keys);
        data.Metadata = new([], [], keys.Select(id => new McpSyncState(id, McpTestData.Start, "本地状态")).ToArray(),
            keys.Select(id => new McpConversation(id, "空会话" + id, ConversationKind.Group, id)).ToArray());
        Assert.Equal(5, data.Tools.Call("qq_get_sync_status", McpTestData.Arguments(active.Generation))["states"]!.AsArray().Count);
        var page = data.Tools.Call("qq_list_scope_groups", McpTestData.Arguments(active.Generation,
            ("offset", 2), ("maximum_results", 2)));
        Assert.Equal(5, page["total_conversations"]!.GetValue<int>());
        Assert.Equal(4, page["next_offset"]!.GetValue<int>());
        Assert.Equal(2, page["conversations"]!.AsArray().Count);
        Assert.All(page["conversations"]!.AsArray(), row => Assert.Equal(0, row!["stored_messages_in_scope"]!.GetValue<int>()));
        Assert.Equal("空会话3", page["conversations"]![0]!["display_name"]!.GetValue<string>());
    }

    [Fact]
    public void RevocationDuringCatalogReadRejectsTheWholeResponse()
    {
        var (data, active, _) = Create();
        data.OnMetadataRead = data.Scopes.Revoke;
        Assert.Throws<NoActiveScopeException>(() => data.Tools.Call("qq_list_scope_groups", McpTestData.Arguments(active.Generation)));
    }

    private static (McpTestData Data, ActiveQueryScope Active, string PrivateKey) Create()
    {
        var data = new McpTestData();
        var group = new ConversationRef("123", ConversationKind.Group, "456");
        var friend = new ConversationRef("123", ConversationKind.Private, "456");
        data.Add("same-native", group.ScopeKey, McpTestData.Start, "群通知");
        data.Messages.Add(new CanonicalMessage(MessageIdentity.CreateStableNative(friend.ScopeKey, "same-native"),
            friend.ScopeKey, "合成好友", "456", "合成发送人", McpTestData.Start, McpTestData.Start, McpTestData.Start,
            [new MessageElement(0, MessageElementKind.Text, "私聊通知")], friend));
        Assert.NotEqual(data.Messages[0].MessageId, data.Messages[1].MessageId);
        data.Metadata = new([], [], [], [new(group.ScopeKey, "合成群", group.Kind, group.PeerId),
            new(friend.ScopeKey, "合成好友", friend.Kind, friend.PeerId),
            new("qqdm:123:999", "未授权好友", ConversationKind.Private, "999")]);
        return (data, Authorize(data, [group.ScopeKey, friend.ScopeKey]), friend.ScopeKey);
    }

    private static ActiveQueryScope Authorize(McpTestData data, IEnumerable<string> keys)
    {
        var proposal = data.Scopes.Propose(new QueryScope(keys, McpTestData.Start, McpTestData.End));
        return data.Scopes.Apply(proposal, data.Scopes.Confirm(proposal));
    }
}
