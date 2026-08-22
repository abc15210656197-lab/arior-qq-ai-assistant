using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.ViewModels;

public sealed class SearchHitViewModel
{
    public SearchHitViewModel(
        MessageSearchHit hit,
        TimeZoneInfo? displayTimeZone = null)
    {
        ArgumentNullException.ThrowIfNull(hit);
        DisplayTimeZone = displayTimeZone ?? TimeZoneInfo.Local;
        MessageId = hit.MessageId;
        GroupId = hit.GroupId;
        GroupDisplayName = hit.GroupDisplayName;
        SenderDisplayName = hit.SenderDisplayName;
        TimestampLocal = TimeZoneInfo.ConvertTime(
            hit.ServerTimestampUtc,
            DisplayTimeZone);
        OriginalText = hit.OriginalText;
        Citation = hit.Citation;
    }

    public TimeZoneInfo DisplayTimeZone { get; }

    public string MessageId { get; }

    public string GroupId { get; }

    public string GroupDisplayName { get; }

    public string SenderDisplayName { get; }

    public DateTimeOffset TimestampLocal { get; }

    public string TimestampDisplay =>
        $"{TimestampLocal:yyyy-MM-dd HH:mm:ss zzz}（本地时间）";

    public string OriginalText { get; }

    public string Citation { get; }
}
