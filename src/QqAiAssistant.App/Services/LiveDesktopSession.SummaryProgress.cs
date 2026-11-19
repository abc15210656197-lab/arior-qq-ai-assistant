namespace QqAiAssistant.App.Services;

public sealed partial class LiveDesktopSession
{
    /// <summary>
    /// Records how far background AI summaries have read each conversation, so the sidebar can show how
    /// many messages no summary has read yet. Only moves forward; local bookkeeping, no QQ request.
    /// </summary>
    internal void MarkConversationsSummarized(string account, IEnumerable<(string ScopeKey, DateTimeOffset ThroughUtc)> marks)
    {
        if (_disposed || !string.Equals(_archive.BoundAccountId, account, StringComparison.Ordinal)) return;
        var changed = false;
        foreach (var group in marks.Where(mark => mark.ThroughUtc != default)
                     .GroupBy(mark => mark.ScopeKey, StringComparer.Ordinal))
        {
            try
            {
                _archive.MarkConversationSummarized(group.Key, group.Max(mark => mark.ThroughUtc));
                changed = true;
            }
            // Bookkeeping only: a conversation that left the account, low disk or a busy archive must not
            // fail the summary that already read it. The count simply stays higher until the next mark.
            catch (Exception) { }
        }
        if (changed) PublishCatalog();
    }
}
