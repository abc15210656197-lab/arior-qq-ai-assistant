using System.Globalization;

namespace QqAiAssistant.App.Services.LocalAi;

internal enum CodexMediaPreparationOutcome
{
    Ready,
    Skipped,
    Failed
}

internal readonly record struct FullReadAttachmentSlot(string? GroupId, string MessageId, int Position, bool IsImage);

internal readonly record struct CodexScopedMediaProgressSnapshot(
    int Listed, int? Total, int AwaitingStaging, int ReadyImages, int ReadyFiles, int Skipped, int Failed,
    int FileTextChunks, int ScannedPdfPages, bool IsFinished = false)
{
    internal int ParsedAttachments { get; init; }
    internal int Processed => ReadyImages + ReadyFiles + Skipped + Failed;

    internal string ActiveText
    {
        get
        {
            var digits = Listed.ToString(CultureInfo.InvariantCulture).Length;
            string Count(int count)
            {
                var text = count.ToString(CultureInfo.InvariantCulture);
                return text.PadLeft(digits, '\u2007');
            }
            var denominator = Total is { } total ? $"/{Count(total)}" : string.Empty;
            return $"  ·  已处理 {Count(Processed)}{denominator} · 就绪 {Count(ReadyImages)} 张图片、{Count(ReadyFiles)} 个文件" +
                $" · 跳过 {Count(Skipped)} · 失败 {Count(Failed)}";
        }
    }

    internal string ActiveDetail =>
        $"已读文件文字 {FileTextChunks} 个片段、扫描 PDF {ScannedPdfPages} 页 · 待整理 {AwaitingStaging} 项" +
        (Total is null ? " · 目录未完整列出" : string.Empty);

    internal string StreamingDetail =>
        $"已读文件文字 {FileTextChunks} 个片段、已转换 PDF 画面 {ScannedPdfPages} 页" +
        (Total is null ? " · 目录未完整列出" : string.Empty);

    internal string CompletedTitle => Listed == 0 && Total == 0
        ? "已检查所选范围，暂无额外图片或文件"
        : "所选图片和文件准备结束";

    internal string CompletedDetail => Listed == 0 && Total == 0 ? string.Empty :
        $"已就绪 {ReadyImages} 张图片、{ReadyFiles} 个文件，跳过 {Skipped} 项，失败 {Failed} 项。" +
        (Total is null ? "目录未完整列出。" : string.Empty);
}

/// <summary>One question's counters. Workers record outcomes; the chat samples them on its own cadence.</summary>
internal sealed class CodexScopedMediaProgress
{
    private readonly Lock _sync = new();
    private readonly HashSet<FullReadAttachmentSlot> _countedSlots = [];
    private CodexScopedMediaProgressSnapshot _snapshot;

    internal CodexScopedMediaProgressSnapshot Snapshot
    {
        get { lock (_sync) return _snapshot; }
    }

    internal void SetCatalog(int listed, bool complete)
    {
        lock (_sync)
        {
            _countedSlots.Clear();
            _snapshot = new(listed, complete ? listed : null, 0, 0, 0, 0, 0, 0, 0);
        }
    }

    internal void RecordFileTextChunk()
    {
        lock (_sync) _snapshot = _snapshot with { FileTextChunks = _snapshot.FileTextChunks + 1 };
    }

    internal void RecordScannedPdfPage()
    {
        lock (_sync) _snapshot = _snapshot with { ScannedPdfPages = _snapshot.ScannedPdfPages + 1 };
    }

    internal void RecordRead()
    {
        lock (_sync) _snapshot = _snapshot with { AwaitingStaging = _snapshot.AwaitingStaging + 1 };
    }

    internal void RecordStaged(bool image, CodexMediaPreparationOutcome outcome)
        => RecordOutcome(image, outcome, wasAwaitingStaging: true);

    internal void RecordOutcome(bool image, CodexMediaPreparationOutcome outcome, bool wasAwaitingStaging = false,
        bool countsAsNewAttachment = true, FullReadAttachmentSlot? sourceSlot = null)
    {
        lock (_sync)
        {
            var newAttachment = countsAsNewAttachment && outcome == CodexMediaPreparationOutcome.Ready &&
                (sourceSlot is not { } slot || _countedSlots.Add(slot));
            _snapshot = _snapshot with
            {
                AwaitingStaging = _snapshot.AwaitingStaging - (wasAwaitingStaging ? 1 : 0),
                ParsedAttachments = _snapshot.ParsedAttachments + (newAttachment ? 1 : 0),
                ReadyImages = _snapshot.ReadyImages + (image && outcome == CodexMediaPreparationOutcome.Ready ? 1 : 0),
                ReadyFiles = _snapshot.ReadyFiles + (!image && outcome == CodexMediaPreparationOutcome.Ready ? 1 : 0),
                Skipped = _snapshot.Skipped + (outcome == CodexMediaPreparationOutcome.Skipped ? 1 : 0),
                Failed = _snapshot.Failed + (outcome == CodexMediaPreparationOutcome.Failed ? 1 : 0)
            };
        }
    }

    internal int CountParsedWith(IReadOnlySet<FullReadAttachmentSlot> onDemand)
    {
        lock (_sync) return _snapshot.ParsedAttachments + onDemand.Count(slot => !_countedSlots.Contains(slot));
    }

    internal void MarkFinished()
    {
        lock (_sync) _snapshot = _snapshot with { IsFinished = true };
    }
}
