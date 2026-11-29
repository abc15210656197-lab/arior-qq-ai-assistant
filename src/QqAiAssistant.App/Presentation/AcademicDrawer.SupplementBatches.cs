using System.Windows;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicDrawer
{
    internal sealed record SupplementLine(string Text, AcademicScheduleEvidence Evidence)
    {
        public string PublishedAt => BeijingTime.Of(Evidence.Source.SentAtUtc).ToString("HH:mm");
        public AcademicEvidenceBadgeEntry Original => new("原文", Text,
            [new(Evidence.Source, Evidence.Quote, Material: Evidence.LinkedMaterial)]);
    }

    internal sealed record SupplementBatchRow(string ItemId, DateTimeOffset AppliedAtUtc, string Title,
        SupplementLine[] Lines)
    {
        internal (string ItemId, DateTimeOffset AppliedAtUtc) Key => (ItemId, AppliedAtUtc);
        internal DateTimeOffset SentAtUtc => Lines[^1].Evidence.Source.SentAtUtc;
        public string SourceLabel => Lines[^1].Evidence.Source.GroupName;

        internal bool SameContent(SupplementBatchRow other) =>
            Key == other.Key && Title == other.Title && Lines.SequenceEqual(other.Lines);
    }

    internal static SupplementBatchRow[] PendingSupplementBatches(IEnumerable<AcademicItem> items) =>
        items.Where(item => !item.RemovedFromUnrelated && item.Status is AcademicItemStatus.Active or AcademicItemStatus.Review &&
                item.GetDisposition() == AcademicItemDisposition.Read)
            .SelectMany(item => AcademicSupplementBatch.ForItem(item).Where(batch => batch.IsPending).Select(batch =>
                new SupplementBatchRow(item.Id, batch.AppliedAtUtc, AcademicItemTitle.Display(item) + " · 本次补充",
                    batch.Revisions.Select(revision => new SupplementLine(
                        AcademicSupplementBatch.Describe(revision) ?? "补充通知",
                        revision.FollowUp!.Current)).ToArray())))
            .ToArray();

    private async void AcknowledgeSupplementBatch_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: SupplementBatchRow batch })
            await RunAsync(() => _source.AcknowledgeSupplementBatchAsync(batch.ItemId, batch.AppliedAtUtc),
                "这批补充未能标为已读，请重试。");
    }
}
