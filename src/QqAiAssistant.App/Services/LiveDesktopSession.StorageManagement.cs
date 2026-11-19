using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services;

public sealed partial class LiveDesktopSession
{
    private IStorageManagementService? _storageManagement;
    public IStorageManagementService StorageManagement => _storageManagement ??= new StorageManagementService(
        _archive, _runtime, (Attachments.FileLibraryService)FileLibrary, OriginalStore,
        new ProtectedArtifactStore(_runtime, ProtectedArtifactArea.HarnessCheckpoints), () =>
        {
            RevokeAllChatScopes();
            PublishCatalog();
        }, AcquireStorageMaintenance);

    private IDisposable AcquireStorageMaintenance()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_operation.Wait(0)) throw new ArchiveStoragePlanException("正在连接或补查消息，请结束或暂停后再清理。", "busy");
        try
        {
            RevokeAllChatScopes();
            return new StorageOperationLease(_operation);
        }
        catch { _operation.Release(); throw; }
    }
    private sealed class StorageOperationLease(SemaphoreSlim gate) : IDisposable
    {
        private bool _disposed;
        public void Dispose() { if (_disposed) return; _disposed = true; gate.Release(); }
    }
}
