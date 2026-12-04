using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Services;

public sealed partial class LiveDesktopSession
{
    private readonly Lock _chatScopeGate = new();
    private readonly Dictionary<ActiveQueryScopeManager, AttachmentWorkspace?> _chatScopes = new();
    private readonly SemaphoreSlim _attachmentImports = new(1, 1);

    internal ActiveQueryScopeManager CreateChatScope()
    {
        lock (_chatScopeGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var manager = new ActiveQueryScopeManager();
            _chatScopes.Add(manager, null);
            return manager;
        }
    }

    internal void ReleaseChatScope(ActiveQueryScopeManager manager)
    {
        lock (_chatScopeGate)
        {
            if (!_chatScopes.Remove(manager, out var workspace)) return;
            manager.Revoke();
            workspace?.ClearLibrarySelections();
        }
    }

    internal void RevokeAllChatScopes()
    {
        lock (_chatScopeGate)
        {
            ScopeManager.Revoke();
            foreach (var (manager, workspace) in _chatScopes)
            {
                manager.Revoke();
                workspace?.ClearLibrarySelections();
            }
            _attachments?.ClearLibrarySelections();
        }
    }

    internal ActiveQueryScope GetActiveChatScope(Guid generation)
    {
        lock (_chatScopeGate)
        {
            var owner = FindChatScopeOwner(generation) ??
                throw new StaleScopeException("The requested chat scope generation is no longer active.");
            return owner.GetActive(generation);
        }
    }

    internal bool IsChatScopeActive(Guid generation)
    {
        lock (_chatScopeGate) return FindChatScopeOwner(generation) is not null;
    }

    private ActiveQueryScopeManager? FindChatScopeOwner(Guid generation)
    {
        if (_disposed || generation == Guid.Empty) return null;
        if (ScopeManager.GetCurrent()?.Generation == generation) return ScopeManager;
        return _chatScopes.Keys.FirstOrDefault(manager => manager.GetCurrent()?.Generation == generation);
    }

    internal LocalAiEvidenceBuilder CreateChatEvidenceBuilder(ActiveQueryScopeManager manager)
    {
        RequireChatScopeOwner(manager);
        return new(manager, _archive);
    }

    internal FullReadPlanner CreateChatFullReadPlanner(ActiveQueryScopeManager manager)
    {
        RequireChatScopeOwner(manager);
        return new(manager, _archive);
    }

    internal AttachmentWorkspace CreateChatAttachmentWorkspace(ActiveQueryScopeManager manager)
    {
        lock (_chatScopeGate)
        {
            RequireChatScopeOwner(manager);
            if (ReferenceEquals(manager, ScopeManager)) return (AttachmentWorkspace)AttachmentWorkspace;
            if (_chatScopes[manager] is { } workspace) return workspace;
            return _chatScopes[manager] = new(_archive, manager, new LocalAttachmentParser(), OriginalStore, _attachmentImports, _backgroundAttachmentOcr);
        }
    }

    internal Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<HarnessImageAsset>>> CreateChatImagePreparation(
        ActiveQueryScopeManager manager)
    {
        var workspace = CreateChatAttachmentWorkspace(manager);
        var library = (FileLibraryService)FileLibrary;
        return (ids, token) => library.PrepareImageAssetsAsync(workspace, ids, token, CaptureAttachmentAiReadingOptions().ReadGif);
    }

    private AttachmentWorkspace GetActiveChatAttachmentWorkspace(Guid generation)
    {
        lock (_chatScopeGate)
        {
            var owner = FindChatScopeOwner(generation) ??
                throw new StaleScopeException("The requested chat scope generation is no longer active.");
            return CreateChatAttachmentWorkspace(owner);
        }
    }

    private void RequireChatScopeOwner(ActiveQueryScopeManager manager)
    {
        lock (_chatScopeGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!ReferenceEquals(manager, ScopeManager) && !_chatScopes.ContainsKey(manager))
                throw new ArgumentException("The scope manager does not belong to this desktop session.", nameof(manager));
        }
    }
}
