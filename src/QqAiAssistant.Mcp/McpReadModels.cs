using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.Mcp;

public sealed record McpCoverageEvent(
    string GroupId,
    DateTimeOffset ObservedAtUtc,
    string Kind,
    string Status,
    DateTimeOffset? RequestedStartUtc = null,
    DateTimeOffset? RequestedEndUtc = null);

public sealed record McpAttachment(
    string AttachmentId,
    string SourceMessageId,
    string DisplayName,
    string? ParsedText);

public sealed record McpSyncState(
    string GroupId,
    DateTimeOffset ObservedAtUtc,
    string Status);

public sealed record McpConversation(string ConversationId, string DisplayName, ConversationKind Kind,
    string PeerId);

public sealed record McpArchiveMetadata(
    IReadOnlyList<McpCoverageEvent> Coverage,
    IReadOnlyList<McpAttachment> Attachments,
    IReadOnlyList<McpSyncState> SyncStates,
    IReadOnlyList<McpConversation>? Conversations = null)
{
    public static McpArchiveMetadata Empty { get; } = new([], [], []);
}

/// <summary>
/// Provides local archive metadata only. Attachments must already have passed
/// the safe parser; this interface has no download, network, or mutation action.
/// The tool boundary revalidates each record against its source message/scope.
/// </summary>
public interface IMcpArchiveMetadataStore
{
    McpArchiveMetadata Snapshot();
}

/// <summary>Optional bounded attachment backend. Never loads all parsed attachment text into metadata.</summary>
public interface IMcpAttachmentPageStore
{
    IReadOnlyList<McpAttachment> ListAttachments(QqAiAssistant.Search.Authorization.QueryScope scope,
        string? messageId, int maximumResults, int offset = 0);
    McpAttachmentTextPage ReadAttachmentText(QqAiAssistant.Search.Authorization.QueryScope scope,
        string attachmentId, int offset, int maximumCharacters);
}

public sealed record McpAttachmentTextPage(string AttachmentId, string SourceMessageId, int Offset,
    string Text, int? NextOffset, string Locator);

public sealed class EmptyMcpArchiveStore : IMessageQueryStore, IMcpArchiveMetadataStore
{
    public IReadOnlyList<CanonicalMessage> SnapshotMessages() => [];

    public McpArchiveMetadata Snapshot() => McpArchiveMetadata.Empty;
}

public sealed class McpToolExecutionException(string code, string message) :
    InvalidOperationException(message)
{
    public string Code { get; } = code;
}
