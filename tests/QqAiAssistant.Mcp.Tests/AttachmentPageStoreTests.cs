using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.Mcp.Tests;

public sealed class AttachmentPageStoreTests
{
    [Fact]
    public void MetadataCanBePagedAndTextUsesBoundedBackendWithoutWholeParsedText()
    {
        var data = new McpTestData(); var active = data.Authorize();
        var original = data.Add("visible", McpTestData.Group, McpTestData.Start, "附件来源");
        var backend = new Backend(original.MessageId);
        var tools = new ScopedMcpToolService(data.Scopes, data, backend);
        var list = tools.Call("qq_list_attachments", McpTestData.Arguments(active.Generation, ("offset", 3), ("maximum_results", 1)));
        Assert.Equal(3, backend.LastOffset);
        Assert.True(Assert.Single(list["attachments"]!.AsArray())!["parsed_text_available"]!.GetValue<bool>());
        Assert.Equal(4, list["next_offset"]!.GetValue<int>());
        var page = tools.Call("qq_read_attachment_text", McpTestData.Arguments(active.Generation, ("attachment_id", "prepared"), ("offset", 8000), ("maximum_characters", 10)));
        Assert.Equal("分页正文", page["text"]!.GetValue<string>());
        Assert.Equal(8000, backend.LastOffset);
        Assert.Equal(10, backend.LastMaximum);
        Assert.Contains("第 2 页", page["locator"]!.GetValue<string>());
        Assert.Equal(0, backend.MetadataReads);
    }

    [Fact]
    public void OutOfScopeSourceOrRevokedGenerationCannotReturnPreparedText()
    {
        var data = new McpTestData(); var active = data.Authorize();
        var hidden = data.Add("hidden", McpTestData.HiddenGroup, McpTestData.Start, "不可见");
        var backend = new Backend(hidden.MessageId);
        var tools = new ScopedMcpToolService(data.Scopes, data, backend);
        Assert.Throws<McpToolExecutionException>(() => tools.Call("qq_read_attachment_text", McpTestData.Arguments(active.Generation, ("attachment_id", "prepared"))));
        data.Scopes.Revoke();
        var previousCalls = backend.Reads;
        Assert.Throws<NoActiveScopeException>(() => tools.Call("qq_read_attachment_text", McpTestData.Arguments(active.Generation, ("attachment_id", "prepared"))));
        Assert.Equal(previousCalls, backend.Reads);
    }

    private sealed class Backend(string sourceId) : IMcpArchiveMetadataStore, IMcpAttachmentPageStore
    {
        public int LastOffset { get; private set; }
        public int LastMaximum { get; private set; }
        public int MetadataReads { get; private set; }
        public int Reads { get; private set; }
        public McpArchiveMetadata Snapshot() { MetadataReads++; throw new InvalidOperationException("Should not load whole metadata."); }
        public IReadOnlyList<McpAttachment> ListAttachments(QueryScope scope, string? messageId, int maximumResults, int offset = 0)
        { LastOffset = offset; LastMaximum = maximumResults; return [new("prepared", sourceId, "合成文件", null)]; }
        public McpAttachmentTextPage ReadAttachmentText(QueryScope scope, string attachmentId, int offset, int maximumCharacters)
        { Reads++; LastOffset = offset; LastMaximum = maximumCharacters; return new(attachmentId, sourceId, offset, "分页正文", offset + 4, "第 2 页"); }
    }
}
