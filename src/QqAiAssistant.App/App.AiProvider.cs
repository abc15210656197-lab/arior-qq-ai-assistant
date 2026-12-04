using System.ComponentModel;
using System.IO;
using System.Windows.Threading;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Platform.Windows.Security;

namespace QqAiAssistant.App;

public partial class App
{
    private TimeRangePreference? _pendingTimeRangePreference;
    private Task _pendingProviderPreference = Task.CompletedTask;

    private string? EffectivePreferredCodexModel(ClientPreferences preferences) =>
        preferences.ReadEffectiveWorkspacePreferences().Model;

    private TimeRangePreference? EffectiveLastTimeRange(ClientPreferences preferences) =>
        preferences.ReadEffectiveWorkspacePreferences().TimeRange;

    private bool EffectivePublicWebEnabled(ClientPreferences preferences) =>
        preferences.ReadEffectiveWorkspacePreferences().PublicWeb;

    private void ConfigureChatAiProvider(MainWindowViewModel viewModel, ClientPreferences preferences)
    {
        viewModel.ConfigurePreferredCodexModel(EffectivePreferredCodexModel(preferences));
        viewModel.ConfigureGlobalAiProviderSettings(SwitchGlobalAiProviderAsync);
        viewModel.ApplyGlobalAiProvider(preferences.GlobalAiProvider, loadModels: false);
        viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainWindowViewModel.SelectedAiModel))
                RememberSelectedModel(viewModel, preferences);
            else if (args.PropertyName == nameof(MainWindowViewModel.PublicWebEnabled))
                RememberPublicWeb(viewModel, preferences);
        };
        ObserveTimeRangePreference(viewModel.TimeRange);
    }

    private void RememberSelectedModel(MainWindowViewModel viewModel, ClientPreferences preferences)
    {
        if (_chatShutdownStarted) return;
        if (viewModel.IsQwenProvider)
        {
            RememberApiModel(viewModel);
            return;
        }
        if (viewModel.SelectedAiModel is not { } model || !viewModel.AiModels.Contains(model)) return;
        if (string.Equals(EffectivePreferredCodexModel(preferences) ?? LocalAiDefaults.PreferredModelId, model, StringComparison.Ordinal))
            return;
        _ = ObserveWorkspacePreferenceAsync(() => preferences.SavePreferredCodexModelAsync(model));
    }

    private void RememberPublicWeb(MainWindowViewModel viewModel, ClientPreferences preferences)
    {
        if (_chatShutdownStarted) return;
        var enabled = viewModel.PublicWebEnabled;
        if (EffectivePublicWebEnabled(preferences) == enabled) return;
        _ = ObserveWorkspacePreferenceAsync(() => preferences.SavePublicWebEnabledAsync(enabled));
    }

    private void ObserveTimeRangePreference(TimeRangeViewModel timeRange)
    {
        TimeRangePreference? pending = null;
        var debounce = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(350)
        };
        void PersistNow()
        {
            debounce.Stop();
            if (_chatShutdownStarted || pending is null || !ReferenceEquals(_pendingTimeRangePreference, pending)) return;
            pending = null;
            FlushPendingTimeRangePreference();
        }
        void RememberRange()
        {
            if (_chatShutdownStarted) return;
            debounce.Stop();
            var snapshot = timeRange.CapturePreference();
            if (snapshot is null)
            {
                if (ReferenceEquals(_pendingTimeRangePreference, pending)) _pendingTimeRangePreference = null;
                pending = null;
                return;
            }
            pending = _pendingTimeRangePreference = snapshot;
            if (!timeRange.IsTimelineInteracting) debounce.Start();
        }
        debounce.Tick += (_, _) => PersistNow();
        timeRange.RangeChanged += (_, _) => RememberRange();
        timeRange.PropertyChanged += (_, args) =>
        {
            if (_chatShutdownStarted) return;
            if (args.PropertyName == nameof(TimeRangeViewModel.IsTimelineInteracting))
            {
                if (!timeRange.IsTimelineInteracting) PersistNow();
            }
            else if (args.PropertyName is nameof(TimeRangeViewModel.FollowNow) or nameof(TimeRangeViewModel.SelectedPreset))
            {
                RememberRange();
            }
        };
    }

    private void FlushPendingTimeRangePreference()
    {
        if (_clientPreferences is not { } preferences || _pendingTimeRangePreference is not { } range) return;
        _pendingTimeRangePreference = null;
        if (Equals(EffectiveLastTimeRange(preferences), range)) return;
        _ = ObserveWorkspacePreferenceAsync(() => preferences.SaveLastTimeRangeAsync(range));
    }

    private void FlushWorkspacePreferencesOnClose(MainWindowViewModel? activeViewModel)
    {
        if (_clientPreferences is not { } preferences || (activeViewModel ?? _primaryChatViewModel) is not { } visible)
        {
            FlushPendingTimeRangePreference();
            return;
        }

        _pendingTimeRangePreference = null;
        _ = SaveVisibleWorkspacePreferencesAsync(preferences, visible);
    }

    internal static Task SaveVisibleWorkspacePreferencesAsync(ClientPreferences preferences, MainWindowViewModel visible)
    {
        var model = !visible.IsQwenProvider && visible.SelectedAiModel is { } selected && visible.AiModels.Contains(selected)
            ? selected : null;
        return ObserveWorkspacePreferenceAsync(() => preferences.SaveVisibleWorkspaceAsync(model, visible.PublicWebEnabled,
            visible.TimeRange.CapturePreference()));
    }

    private static async Task ObserveWorkspacePreferenceAsync(Func<Task> save)
    {
        try { await save().ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        { /* Non-critical workspace state memory never crashes the interactive session. */ }
    }

    private async Task<bool> SwitchGlobalAiProviderAsync(string provider, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_chatShutdownStarted || _clientPreferences is not { } preferences || _academicWorkflow is not { } workflow)
            return false;
        var useQwen = provider == MainWindowViewModel.QwenProvider;
        if (useQwen && !IsQwenChatConfigured())
        {
            if (!await ConfigureQwenKeyAsync(token) || !IsQwenChatConfigured()) return false;
            token.ThrowIfCancellationRequested();
            if (_chatShutdownStarted) return false;
        }
        if (useQwen)
        {
            using var verification = CancellationTokenSource.CreateLinkedTokenSource(token);
            verification.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                // Listing the service's models confirms the address and key without spending a reply.
                await _qwenClient!.GetModelsAsync(verification.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new LocalAiException("timeout", "API 连接验证超时，请稍后重试。");
            }
            token.ThrowIfCancellationRequested();
        }
        if (_chatShutdownStarted) return false;
        var priorCommit = _pendingProviderPreference;
        var commit = CommitProviderAsync();
        _pendingProviderPreference = commit;
        return await commit;

        async Task<bool> CommitProviderAsync()
        {
            try { await priorCommit; }
            catch { /* The earlier command owns its error and rollback. */ }
            var previous = preferences.GlobalAiProvider;
            if (provider == previous) return true;
            await preferences.SaveGlobalAiProviderAsync(provider);
            try { workflow.SelectProviderRecipient(useQwen); }
            catch
            {
                await preferences.SaveGlobalAiProviderAsync(previous);
                throw;
            }
            _primaryChatViewModel?.ApplyGlobalAiProvider(provider);
            foreach (var entry in _chatThreads)
            {
                if (!ReferenceEquals(entry.ViewModel, _primaryChatViewModel)) entry.ViewModel.ApplyGlobalAiProvider(provider);
            }
            return true;
        }
    }

    private bool HasQwenWorkspaceCredential()
    {
        try { return _qwenCredentials?.IsConfigured == true; }
        catch (QwenCredentialException) { return false; }
    }
}
