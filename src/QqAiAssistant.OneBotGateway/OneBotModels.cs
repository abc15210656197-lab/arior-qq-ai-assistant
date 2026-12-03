using System.Runtime.CompilerServices;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;

namespace QqAiAssistant.OneBotGateway;

public sealed record OneBotGroup(string GroupId, string GroupName, int MemberCount, int MaximumMemberCount);

public sealed record OneBotLoginInfo(string UserId, string Nickname);

public sealed record OneBotFriend(string UserId, string Nickname, string Remark);

public sealed record OneBotRecentContact(
    ConversationKind Kind, string PeerId, string DisplayName, DateTimeOffset? LastActivityUtc);

public sealed record OneBotHistoryPage(IReadOnlyList<SourceMessageEnvelope> Messages, string? OlderCursor)
{
    /// <summary>
    /// The fixed NapCat 4.18.38 anchored read includes the requested anchor and
    /// throws instead of returning an empty list. A reply holding only that
    /// anchor is its form of "no older source records"; never a completeness claim.
    /// </summary>
    public bool SourceEarliestReached { get; init; }

    /// <summary>Opaque checkpoint for continuing forward before resuming the older-page traversal.</summary>
    public string? ForwardContinuationCursor { get; init; }

    /// <summary>The first forward read failed after the older page was validated. Store the page before reporting the failure and checkpointing the forward retry.</summary>
    public OneBotGatewayException? ForwardReadFailure { get; init; }
}

public sealed record OneBotHistoryRead(
    IReadOnlyList<SourceMessageEnvelope> Messages,
    int PagesRead,
    bool ReachedRequestedStart,
    bool PageLimitReached,
    string StopReason);

public sealed record OneBotGroupFile(string FileId, string Name, long Size, int BusId);

public sealed record OneBotGroupFolder(string FolderId, string Name);

public sealed record OneBotGroupFiles(IReadOnlyList<OneBotGroupFile> Files, IReadOnlyList<OneBotGroupFolder> Folders);

/// <summary>A file reference refreshed only after the complete retained message identity was verified.</summary>
/// <remarks>FileHash is read only from SnowLuma's raw segment; its private-file URL API needs it.</remarks>
public sealed record OneBotMessageFileReference(string FileId, Uri? Url, string? FileHash = null);

// Forwarded nodes are evidence contained in a parent message. They are not
// assigned native group identities or merged with ordinary group messages.
public sealed record OneBotForwardNode(
    string SenderId,
    string SenderName,
    DateTimeOffset? ServerTimestampUtc,
    IReadOnlyList<MessageElement> Elements);

public interface IReadOnlyOneBotClient
{
    /// <summary>False for a stored cursor issued by another kernel, which must not be resumed.</summary>
    bool AcceptsHistoryCursor(string cursor) => true;
    /// <summary>History page size that maps onto the kernel's own server request windows.</summary>
    int PreferredHistoryPageSize => 50;
    Task<OneBotLoginInfo> GetLoginInfoAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<OneBotGroup>> GetGroupsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<OneBotFriend>> GetFriendsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<OneBotFriend>>(Array.Empty<OneBotFriend>());
    }
    Task<IReadOnlyList<OneBotRecentContact>> GetRecentContactsAsync(
        int count = 200, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (count is < 1 or > ConversationLimits.MaximumSelected)
            throw new ArgumentOutOfRangeException(nameof(count));
        return Task.FromResult<IReadOnlyList<OneBotRecentContact>>(Array.Empty<OneBotRecentContact>());
    }
    async Task<OneBotHistoryPage> GetConversationHistoryPageAsync(
        ConversationDescriptor conversation, string? olderCursor = null, int count = 50,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        if (conversation.Identity.Kind != ConversationKind.Group)
            throw new OneBotGatewayException("This source does not support private history reads.", OneBotGatewayFailure.UnsupportedOperation);
        var page = await GetGroupHistoryPageAsync(conversation.Identity.PeerId, conversation.DisplayName,
            olderCursor, count, cancellationToken);
        return new OneBotHistoryPage(Array.AsReadOnly(page.Messages.Select(envelope =>
            OneBotMessageNormalizer.WithConversation(envelope, conversation.Identity)).ToArray()), page.OlderCursor);
    }
    Task<OneBotHistoryPage> GetGroupHistoryPageAsync(
        string groupId, string groupName, string? olderCursor = null, int count = 50,
        CancellationToken cancellationToken = default);
    Task<OneBotHistoryRead> ReadGroupHistoryAsync(
        string groupId, string groupName, DateTimeOffset startUtcInclusive, DateTimeOffset endUtcExclusive,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<OneBotForwardNode>> GetForwardMessagesAsync(
        string forwardId, CancellationToken cancellationToken = default);
    Task<OneBotGroupFiles> GetGroupRootFilesAsync(
        string groupId, CancellationToken cancellationToken = default);
    Task<Uri> GetGroupFileUrlAsync(
        string groupId, string fileId, CancellationToken cancellationToken = default);
    IAsyncEnumerable<SourceMessageEnvelope> ReadGroupEventsAsync(
        IReadOnlyDictionary<string, string> selectedGroups,
        CancellationToken cancellationToken = default);
    async IAsyncEnumerable<SourceMessageEnvelope> ReadConversationEventsAsync(
        string accountId, IReadOnlyDictionary<string, ConversationDescriptor> selectedConversations,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        accountId = JsonFields.RequireDigits(accountId);
        ArgumentNullException.ThrowIfNull(selectedConversations);
        if (selectedConversations.Count is < 1 or > ConversationLimits.MaximumSelected)
            throw new ArgumentException("Select a bounded non-empty conversation set before collecting events.", nameof(selectedConversations));
        var captured = selectedConversations.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        if (captured.Any(pair => pair.Value is null || pair.Key != pair.Value.Identity.ScopeKey ||
            pair.Value.Identity.AccountId != accountId))
            throw new ArgumentException("Selected conversations must belong to the verified account.", nameof(selectedConversations));
        var groups = captured.Values.Where(conversation => conversation.Identity.Kind == ConversationKind.Group)
            .ToDictionary(conversation => conversation.Identity.ScopeKey, conversation => conversation.DisplayName,
                StringComparer.Ordinal);
        if (groups.Count == 0) yield break;
        await foreach (var envelope in ReadGroupEventsAsync(groups, cancellationToken))
        {
            if (captured.TryGetValue(envelope.Message.GroupId, out var conversation))
                yield return OneBotMessageNormalizer.WithConversation(envelope, conversation.Identity);
        }
    }
}

/// <summary>Closed categories only; never classify by upstream wording.</summary>
public enum OneBotGatewayFailure
{
    Unspecified, Timeout, Transport, HttpRejected, ApiRejected, PayloadTooLarge,
    InvalidJson, InvalidShape, IdentityMismatch, InvalidMessage, UnsupportedOperation,
    // The kernel has no stored paging anchor for the conversation (SnowLuma); not a source end.
    HistoryAnchorUnavailable
}

public sealed class OneBotGatewayException : Exception
{
    public OneBotGatewayException(string message, int? returnCode = null)
        : this(message, OneBotGatewayFailure.Unspecified, apiReturnCode: returnCode)
    { }

    public OneBotGatewayException(string message, OneBotGatewayFailure failure,
        int? httpStatusCode = null, int? apiReturnCode = null,
        SourceReadPhase readPhase = SourceReadPhase.None,
        SourceValidationStage validationStage = SourceValidationStage.None,
        SourceValidationField validationField = SourceValidationField.None,
        SourceValidationReason validationReason = SourceValidationReason.None) : base(message)
    {
        if (!Enum.IsDefined(failure)) throw new ArgumentOutOfRangeException(nameof(failure));
        if (httpStatusCode is not null && httpStatusCode is < 100 or > 599)
            throw new ArgumentOutOfRangeException(nameof(httpStatusCode));
        if (!Enum.IsDefined(readPhase) || !Enum.IsDefined(validationStage) ||
            !Enum.IsDefined(validationField) || !Enum.IsDefined(validationReason))
            throw new ArgumentOutOfRangeException(nameof(validationReason));
        Failure = failure;
        HttpStatusCode = httpStatusCode;
        ApiReturnCode = apiReturnCode;
        ReadPhase = readPhase;
        ValidationStage = validationStage;
        ValidationField = validationField;
        ValidationReason = validationReason;
    }

    public OneBotGatewayFailure Failure { get; }
    public int? HttpStatusCode { get; }
    public int? ApiReturnCode { get; }
    public SourceReadPhase ReadPhase { get; }
    public SourceValidationStage ValidationStage { get; }
    public SourceValidationField ValidationField { get; }
    public SourceValidationReason ValidationReason { get; }

    internal OneBotGatewayException WithDiagnostics(
        SourceReadPhase readPhase = SourceReadPhase.None,
        SourceValidationStage stage = SourceValidationStage.None,
        SourceValidationField field = SourceValidationField.None,
        SourceValidationReason reason = SourceValidationReason.None) => new(
            Message, Failure, HttpStatusCode, ApiReturnCode,
            ReadPhase == SourceReadPhase.None ? readPhase : ReadPhase,
            ValidationStage == SourceValidationStage.None ? stage : ValidationStage,
            ValidationField == SourceValidationField.None ? field : ValidationField,
            ValidationReason == SourceValidationReason.None ? reason : ValidationReason);
    // Compatibility only. New diagnostics use the two explicit fields above.
    public int? ReturnCode => ApiReturnCode ?? HttpStatusCode;
}
