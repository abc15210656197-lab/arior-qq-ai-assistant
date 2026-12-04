namespace QqAiAssistant.App.Services;

internal sealed record AttachmentAiReadingOptions(bool ReadGif = false,
    int FileTokenLimit = AttachmentAiReadingOptions.DefaultFileTokenLimit)
{
    internal const int DefaultFileTokenLimit = 100_000;
}
