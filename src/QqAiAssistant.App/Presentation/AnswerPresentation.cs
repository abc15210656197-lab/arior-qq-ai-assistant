namespace QqAiAssistant.App.Presentation;

public sealed record PresentationDocument(IReadOnlyList<PresentationSection> Sections,
    IReadOnlyList<PresentationCitation> Citations, string CopyText)
{
    /// <summary>A short note shown under the answer, e.g. when internal ids could not be restored; empty when none.</summary>
    public string Notice { get; init; } = string.Empty;
    public PresentationFullReadDraft? FullReadDraft { get; init; }
}

public sealed record PresentationFullReadDraft(int Count, IReadOnlyList<PresentationFullReadSection> Sections);

public sealed record PresentationFullReadSection(string Heading, IReadOnlyList<PresentationFullReadFinding> Findings);

public sealed record PresentationFullReadFinding(IReadOnlyList<PresentationSection> Sections,
    IReadOnlyList<PresentationFullReadFinding> Duplicates);

public sealed record PresentationSection(string? Heading, IReadOnlyList<PresentationBlock> Blocks,
    IReadOnlyList<PresentationCitation> Citations, IReadOnlyList<PresentationResource> Resources,
    string ResourceNotice = "")
{
    public IReadOnlyList<PresentationInline>? HeadingInlines { get; init; }
}

public sealed record PresentationBlock(IReadOnlyList<PresentationInline> Inlines, bool IsBullet = false)
{
    /// <summary>A Markdown pipe table: rows of cells, each cell its own inline run. Null for a paragraph.</summary>
    public IReadOnlyList<IReadOnlyList<IReadOnlyList<PresentationInline>>>? TableRows { get; init; }
    public bool TableHasHeader { get; init; }
}

public sealed record PresentationInline(string Text, bool Bold = false, bool Code = false,
    int? CitationNumber = null, string? Url = null);

public sealed record PresentationCitation(int Number, string MessageId, string Label, string OriginalText)
{
    public string? GroupId { get; init; }
    public bool IsLocalAttachment { get; init; }
    public string? ConversationName { get; init; }
    public string? SenderName { get; init; }
    public DateTimeOffset? SentAt { get; init; }
}

public sealed record PresentationResource(string Title, string? Url, string Kind, int CitationNumber)
{
    public PresentationAttachment? Attachment { get; init; }
}

public sealed record PresentationAttachment(string MessageId, int? ElementPosition, string Title, bool IsImage)
{
    public string? DocumentId { get; init; }
}
