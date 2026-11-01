namespace QqAiAssistant.App.Presentation;

public sealed record PresentationDocument(IReadOnlyList<PresentationSection> Sections,
    IReadOnlyList<PresentationCitation> Citations, string CopyText);

public sealed record PresentationSection(string? Heading, IReadOnlyList<PresentationBlock> Blocks,
    IReadOnlyList<PresentationCitation> Citations, IReadOnlyList<PresentationResource> Resources,
    string ResourceNotice = "");

public sealed record PresentationBlock(IReadOnlyList<PresentationInline> Inlines, bool IsBullet = false);

public sealed record PresentationInline(string Text, bool Bold = false, bool Code = false,
    int? CitationNumber = null, string? Url = null);

public sealed record PresentationCitation(int Number, string MessageId, string Label, string OriginalText);

public sealed record PresentationResource(string Title, string? Url, string Kind, int CitationNumber);
