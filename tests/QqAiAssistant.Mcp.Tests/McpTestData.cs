using System.Text.Json;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.Mcp.Tests;

internal sealed class McpTestData : IMessageQueryStore, IMcpArchiveMetadataStore
{
    public static DateTimeOffset Start { get; } = DateTimeOffset.Parse("2026-08-18T08:00:00Z");
    public static DateTimeOffset End { get; } = Start.AddHours(1);
    public const string Group = "fixture-visible";
    public const string HiddenGroup = "fixture-hidden";
    public ActiveQueryScopeManager Scopes { get; } = new();
    public List<CanonicalMessage> Messages { get; } = [];
    public McpArchiveMetadata Metadata { get; set; } = McpArchiveMetadata.Empty;
    public Action? OnMessagesRead { get; set; }
    public Action? OnMetadataRead { get; set; }
    public int MessageReads { get; private set; }
    public int MetadataReads { get; private set; }

    public ScopedMcpToolService Tools => new(Scopes, this, this);

    public ActiveQueryScope Authorize(bool allowContext = false)
    {
        var proposal = Scopes.Propose(new QueryScope([Group], Start, End, allowContext));
        return Scopes.Apply(proposal, proposal.RequiresExplicitConsent ? Scopes.Confirm(proposal) : null);
    }

    public CanonicalMessage Add(string id, string group, DateTimeOffset time, string text, string sender = "fixture-teacher")
    {
        var message = new CanonicalMessage(MessageIdentity.CreateStableNative(group, id), group,
            group == Group ? "虚构允许群" : "虚构不可见群", sender, "虚构发送人", time, time, time,
            [new MessageElement(0, MessageElementKind.Text, text)]);
        Messages.Add(message);
        return message;
    }

    public IReadOnlyList<CanonicalMessage> SnapshotMessages()
    {
        MessageReads++;
        OnMessagesRead?.Invoke();
        return Messages.ToArray();
    }

    public McpArchiveMetadata Snapshot()
    {
        MetadataReads++;
        OnMetadataRead?.Invoke();
        return Metadata;
    }

    public static JsonElement Arguments(Guid generation, params (string Key, object Value)[] properties)
    {
        var arguments = new Dictionary<string, object> { ["scope_generation"] = generation.ToString("D") };
        foreach (var (key, value) in properties)
        {
            arguments.Add(key, value);
        }
        return JsonSerializer.SerializeToElement(arguments);
    }
}
