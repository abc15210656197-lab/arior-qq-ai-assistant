using System.IO;
using System.Text.Json.Serialization;

namespace QqAiAssistant.App.Services.Attachments;

public sealed record AttachmentTextUnit(int Number, string Locator, string Text,
    bool IsOcr = false, bool HasUnreadVisuals = false, bool IsStatusOnly = false)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsStreamingText { get; init; }
}

public sealed record AttachmentParseResult(string Format, IReadOnlyList<AttachmentTextUnit> Units,
    IReadOnlyList<string> Notices, bool HasUnreadVisuals = false)
{
    public bool HasPendingOcr { get; init; }
    public int? PdfPageCount { get; init; }
}

public interface ILocalAttachmentParser
{
    Task<AttachmentParseResult> ParseAsync(Stream content, string displayName,
        CancellationToken cancellationToken = default);
}

public sealed record AttachmentDocumentInfo(string Id, string DisplayName, string Format,
    int UnitCount, long TextCharacters, bool HasUnreadVisuals, string Notice,
    string? SourceMessageId = null, bool IsStatusOnly = false)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsStreamingText { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public Guid? PendingOcrId { get; init; }

    [JsonIgnore]
    public bool IsOcrPending => PendingOcrId.HasValue;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int? PdfPageCount { get; init; }
}

public sealed class AttachmentReadException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public interface IAttachmentWorkspace
{
    Task<AttachmentDocumentInfo> ImportLocalAsync(string path, CancellationToken cancellationToken = default);
    IReadOnlyList<LocalAi.AiEvidence> ReadEvidence(IReadOnlyList<string> ids, CancellationToken cancellationToken = default);
    AttachmentTextUnit ReadUnit(string id, int unit);
}

public interface IExplicitAttachmentGrantStore
{
    void GrantLibrarySelection(string id);
    void RevokeLibrarySelection(string id);
    void ClearLibrarySelections();
}
