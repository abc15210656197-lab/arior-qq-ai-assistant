using System.Globalization;

namespace QqAiAssistant.Search.Query;

public sealed record MessageSearchHit(
    string MessageId,
    string GroupId,
    string GroupDisplayName,
    string SenderDisplayName,
    DateTimeOffset ServerTimestampUtc,
    string OriginalText)
{
    // Invariant culture: the AI transport parses this label back, and a non-Gregorian calendar or a
    // time separator other than ':' in the system locale must not change it.
    public string Citation => string.Create(CultureInfo.InvariantCulture,
        $"[QQ | {GroupDisplayName} | {SenderDisplayName} | {ServerTimestampUtc:yyyy-MM-dd HH:mm:ss 'UTC'} | {MessageId}]");
}
