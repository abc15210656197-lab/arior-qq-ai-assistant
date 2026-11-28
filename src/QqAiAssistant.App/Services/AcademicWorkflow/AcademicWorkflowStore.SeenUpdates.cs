using System.Text.Json.Serialization;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial record AcademicItem
{
    /// <summary>Updates applied before update tracking shipped count as already seen.</summary>
    internal static readonly DateTimeOffset UpdateTrackingStartUtc = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// When the user last viewed this item's updates. An update the program applied after this instant is new
    /// to the user; application time is used because a notice can be published before a look yet processed after it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? UpdatesSeenAtUtc { get; init; }

    internal DateTimeOffset UpdatesSeenThroughUtc => UpdatesSeenAtUtc ?? UpdateTrackingStartUtc;
}

public sealed partial class AcademicWorkflowStore
{
    internal void MarkUpdatesSeen(string itemId, DateTimeOffset seenAtUtc)
    {
        lock (_sync)
        {
            var (items, index) = FindDispositionItem(itemId);
            var item = items[index];
            if (item.UpdatesSeenAtUtc >= seenAtUtc) return;
            items[index] = item with { UpdatesSeenAtUtc = seenAtUtc };
            Persist(_state with { Items = items });
        }
    }
}
