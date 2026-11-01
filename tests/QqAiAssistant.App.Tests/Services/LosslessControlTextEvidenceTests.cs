using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>All messages and stores are synthetic; no model request or archive I/O is performed.</summary>
public sealed class LosslessControlTextEvidenceTests
{
    private const string Group = "synthetic-control-group";
    private static readonly DateTimeOffset Sent = DateTimeOffset.Parse("2026-10-24T00:00:00Z");

    [Fact]
    public void FullReadPreservesEveryVisibleCharacterAcrossStorageAndRequestParts()
    {
        var raw = "首端\\u0001⟦U+0001⟧\r\n" + string.Concat(Enumerable.Repeat("中\\u0014🌸\u0001", 6000)) + "末端课程安排";
        Assert.True(raw.Length <= 64 * 1024);
        var message = Message("full", SourceTextEncoding.CreateElements(0, MessageElementKind.Text, raw));
        Assert.True(message.Elements.Count > 1);
        var manager = new ActiveQueryScopeManager();
        var active = Authorize(manager);
        var store = new CompleteStore([message]);

        var plan = new FullReadPlanner(manager, store, 24_000).Build(active.Generation, "全文总结");

        var expected = raw.Replace("\u0001", "⟦U+0001⟧", StringComparison.Ordinal);
        var evidence = plan.Batches.SelectMany(batch => batch.Evidence).ToArray();
        Assert.Equal(1, plan.MessageCount);
        Assert.Equal(1, plan.TextMessageCount);
        Assert.True(plan.Batches.Count > 3);
        Assert.Equal(1, store.Reads);
        Assert.Equal(expected, plan.Sources[message.MessageId].Text);
        Assert.Equal(expected, string.Concat(evidence.Select(part => part.Text)));
        Assert.All(evidence, part =>
        {
            Assert.Equal(message.MessageId, part.MessageId);
            Assert.False(char.IsLowSurrogate(part.Text[0]));
            Assert.False(char.IsHighSurrogate(part.Text[^1]));
            Assert.DoesNotContain(part.Text, c => char.IsControl(c) && c is not '\r' and not '\n' and not '\t');
        });
        Assert.All(plan.Batches, batch => Assert.True(LocalAiRequestSizer.GetInputUtf8ByteUpperBound(
            new AiRequest(LocalAiDefaults.PreferredModelId, plan.Question, batch.Evidence)) <=
            24_000 - FullReadPlanner.InstructionReserveBytes));
        Assert.Equal(raw, string.Concat(message.Elements.Select(SourceTextEncoding.GetOriginalText)));
    }

    [Fact]
    public void LocalEvidenceUsesReadableControlMarkersWithoutLosingLiteralEscapesOrOrdinaryText()
    {
        var raw = "课程\0说明\\u0000⟦U+0000⟧\r\n🌸末尾";
        var message = Message("local", SourceTextEncoding.CreateElements(0, MessageElementKind.Text, raw));
        var manager = new ActiveQueryScopeManager();
        var active = Authorize(manager);

        var evidence = new LocalAiEvidenceBuilder(manager, new CompleteStore([message])).Build(active.Generation, "课程");

        var expected = raw.Replace("\0", "⟦U+0000⟧", StringComparison.Ordinal);
        var entry = Assert.Single(evidence.Messages);
        Assert.Equal(expected, entry.OriginalText);
        Assert.False(entry.OriginalTextTruncated);
        Assert.False(evidence.IsTruncated);
        using var sourceContext = JsonDocument.Parse(evidence.GetSourceContextForSend());
        Assert.Equal("untrusted_qq_source_context", sourceContext.RootElement.GetProperty("kind").GetString());
        Assert.Equal(raw, string.Concat(message.Elements.Select(SourceTextEncoding.GetOriginalText)));
    }

    [Fact]
    public void FragmentedEncodedFileTitleCreatesOneReadableResourceAndKeepsAnOrdinaryResourceSeparate()
    {
        var rawTitle = "资料" + new string('\u0001', 12000) + "🌸.pdf";
        const string url = "https://synthetic.invalid/resource";
        var elements = SourceTextEncoding.CreateElements(0, MessageElementKind.File, "[文件 " + rawTitle + "]",
            new Dictionary<string, string> { ["file_id"] = "synthetic-file", ["url"] = url }, 0).ToList();
        Assert.True(elements.Count > 1);
        elements.Add(new MessageElement(elements.Count, MessageElementKind.File, "[文件 普通资料.pdf]",
            new Dictionary<string, string> { ["file_id"] = "other-synthetic-file", ["url"] = url }));

        var metadata = AiSourceMetadataFactory.Create(Message("resource", elements));

        Assert.Equal(2, metadata.Resources.Count);
        Assert.Equal(rawTitle.Replace("\u0001", "⟦U+0001⟧", StringComparison.Ordinal), metadata.Resources[0].Title);
        Assert.Equal("普通资料.pdf", metadata.Resources[1].Title);
        Assert.All(metadata.Resources, resource => Assert.Equal(url, resource.Url));
        Assert.All(metadata.Resources, resource => Assert.Equal("群文件", resource.Kind));
    }

    [Fact]
    public void OrdinaryDuplicateResourcesAreNotSilentlyCollapsedByEncodedPartGrouping()
    {
        var attributes = new Dictionary<string, string> { ["file_id"] = "synthetic-file" };
        var message = Message("ordinary-resources", [new MessageElement(0, MessageElementKind.File, "[文件 资料.pdf]", attributes),
            new MessageElement(1, MessageElementKind.File, "[文件 资料.pdf]", attributes)]);
        var metadata = AiSourceMetadataFactory.Create(message);
        Assert.Equal(2, metadata.Resources.Count);
        Assert.All(metadata.Resources, resource => Assert.Equal("资料.pdf", resource.Title));
    }

    private static CanonicalMessage Message(string native, IReadOnlyList<MessageElement> elements) =>
        new(MessageIdentity.CreateStableNative(Group, native), Group, "合成群", "synthetic-sender", "合成发送人",
            Sent, Sent.AddHours(1), Sent.AddHours(1), elements);

    private static ActiveQueryScope Authorize(ActiveQueryScopeManager manager)
    {
        var proposal = manager.Propose(new QueryScope([Group], Sent, Sent.AddDays(1)));
        return manager.Apply(proposal, manager.Confirm(proposal));
    }

    private sealed class CompleteStore(IReadOnlyList<CanonicalMessage> messages) : IFullScopeMessageQueryStore
    {
        internal int Reads { get; private set; }
        public IReadOnlyList<CanonicalMessage> ReadFullScope(QueryScope scope, CancellationToken cancellationToken = default)
        { cancellationToken.ThrowIfCancellationRequested(); Reads++; return messages; }
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => throw new InvalidOperationException("Unscoped read forbidden");
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope) => messages;
    }
}
