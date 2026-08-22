namespace QqAiAssistant.Search.Query;

public sealed record MessageSearchHit(
    string MessageId,
    string GroupId,
    string GroupDisplayName,
    string SenderDisplayName,
    DateTimeOffset ServerTimestampUtc,
    string OriginalText)
{
    public string Citation =>
        $"[QQ | {GroupDisplayName} | {SenderDisplayName} | " +
        $"{ServerTimestampUtc:yyyy-MM-dd HH:mm:ss 'UTC'} | {MessageId}]";
}
