namespace QqAiAssistant.App.Services;

public sealed partial class LiveDesktopSession
{
    public IChatHistoryStore ChatHistoryStore => new EncryptedArchiveChatHistoryStore(_archive);
}
