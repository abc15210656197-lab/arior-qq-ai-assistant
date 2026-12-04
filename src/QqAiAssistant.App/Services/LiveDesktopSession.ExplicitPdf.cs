using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Services;

public sealed partial class LiveDesktopSession
{
    internal Task<HarnessFileReadLease> OpenSelectedPdfVisualAsync(AttachmentDocumentInfo info, CancellationToken token) =>
        CreateChatPdfVisualOpen(ScopeManager)(info, token);

    internal Func<AttachmentDocumentInfo, CancellationToken, Task<HarnessFileReadLease>> CreateChatPdfVisualOpen(
        ActiveQueryScopeManager manager)
    {
        var workspace = CreateChatAttachmentWorkspace(manager);
        var library = (FileLibraryService)FileLibrary;
        return (info, token) => library.OpenSelectedPdfVisualAsync(workspace, info, _fullReadPreparedVisuals,
            () => RequireChatScopeOwner(manager), token);
    }
}
