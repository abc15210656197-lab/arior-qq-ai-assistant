namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed partial class AcademicWorkflowController
{
    private bool _clearingGroupBackgrounds;
    private Task? _groupBackgroundClearTask;

    public Task ClearGeneratedGroupBackgroundsAsync()
    {
        Task task;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_clearingGroupBackgrounds) return _groupBackgroundClearTask ?? Task.CompletedTask;
            if (_store is not { } store || _account is not { } account)
                throw new InvalidOperationException("请先连接 QQ 本机归档。");
            _clearingGroupBackgrounds = true;
            _groupBackgroundRun?.Cancel();
            _running?.Cancel();
            _itemRecheckRun?.Cancel();
            ResetCommunityRun();
            ResetLearningRun();
            var running = _groupBackgroundTask;
            _groupBackgroundStatus = "正在清除自动整理内容，保留已确认的群背景…";
            _groupBackgroundActivity = null;
            _groupBackgroundFailures.Clear();
            task = _groupBackgroundClearTask = Task.Run(async () =>
            {
                try
                {
                    // Await the old writer before deletion, even if it failed. Its saved
                    // progress is part of the explicitly requested generated-data cleanup.
                    if (running is not null)
                        try { await running.ConfigureAwait(false); }
                        catch (Exception) { }
                    lock (_gate)
                    {
                        ObjectDisposedException.ThrowIf(_disposed, this);
                        if (!ReferenceEquals(_store, store) || _account != account)
                            throw new InvalidOperationException("账号已变化，请重新操作。");
                        var cleared = store.ClearGeneratedGroupBackgrounds();
                        _groupBackgroundStatus = $"已清除 {cleared} 个群的自动整理内容；已确认的群背景已保留。";
                    }
                }
                finally
                {
                    lock (_gate)
                    {
                        _clearingGroupBackgrounds = false;
                        // A failed clear must not keep saying it is still in progress.
                        if (_groupBackgroundStatus == "正在清除自动整理内容，保留已确认的群背景…")
                            _groupBackgroundStatus = "自动整理内容未能清除，已确认的群背景未受影响，可重试。";
                        if (!_disposed) { Signal(); SignalLearning(); }
                    }
                    Changed?.Invoke();
                }
            });
        }
        Changed?.Invoke();
        return task;
    }
}
