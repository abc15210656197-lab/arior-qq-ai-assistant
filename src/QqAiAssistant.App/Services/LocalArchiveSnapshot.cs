namespace QqAiAssistant.App.Services;

/// <summary>Local UI metadata only. It grants no AI access and carries no original message text.</summary>
public sealed record LocalArchiveSnapshot(long ScopedMessages, long SelectedGroupArchivedMessages,
    DateTimeOffset? FirstArchivedUtc, DateTimeOffset? LastArchivedUtc);
