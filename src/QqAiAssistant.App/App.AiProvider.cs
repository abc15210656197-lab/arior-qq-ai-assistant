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
    private readonly Lock _workspacePreferenceSaveGate = new();
    private Task _workspacePreferenceSaveTask = Task.CompletedTask;
    private string? _latestPreferredCodexModel;
    private TimeRangePreference? _latestTimeRangePreference;
    private bool? _latestPublicWebEnabled;

    private string? EffectivePreferredCodexModel(ClientPreferences preferences) =>
        _latestPreferredCodexModel ?? preferences.PreferredCodexModel;

    private TimeRangePreference? EffectiveLastTimeRange(ClientPreferences preferences) =>
        _latestTimeRangePreference ?? preferences.LastTimeRange;

    private bool EffectivePublicWebEnabled(ClientPreferences preferences) =>
        _latestPublicWebEnabled ?? preferences.PublicWebEnabled;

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
        ObserveTimeRangePreference(viewModel.TimeRange, preferences);
    }

    private void RememberSelectedModel(MainWindowViewModel viewModel, ClientPreferences preferences)
    {
        if (viewModel.IsQwenProvider)
        {
            RememberApiModel(viewModel);
            return;
        }
        if (viewModel.SelectedAiModel is not { } model || !viewModel.AiModels.Contains(model)) return;
        if (string.Equals(EffectivePreferredCodexModel(preferences) ?? LocalAiDefaults.PreferredModelId, model, StringComparison.Ordinal))
            return;
        _latestPreferredCodexModel = model;
        QueueWorkspacePreferenceSave(() => preferences.SavePreferredCodexModel(model));
    }

    private void RememberPublicWeb(MainWindowViewModel viewModel, ClientPreferences preferences)
    {
        var enabled = viewModel.PublicWebEnabled;
        if (EffectivePublicWebEnabled(preferences) == enabled) return;
        _latestPublicWebEnabled = enabled;
        QueueWorkspacePreferenceSave(() => preferences.SavePublicWebEnabled(enabled));
    }

    private void ObserveTimeRangePreference(TimeRangeViewModel timeRange, ClientPreferences preferences)
    {
        var dirty = false;
        var debounce = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(350)
        };
        void PersistNow()
        {
            debounce.Stop();
            dirty = false;
            if (_chatShutdownStarted || !timeRange.IsValid) return;
            if (timeRange.CapturePreference() is { } snapshot && !Equals(EffectiveLastTimeRange(preferences), snapshot))
            {
                _latestTimeRangePreference = snapshot;
                QueueWorkspacePreferenceSave(() => preferences.SaveLastTimeRange(snapshot));
            }
        }
        debounce.Tick += (_, _) => PersistNow();
        timeRange.RangeChanged += (_, _) =>
        {
            if (_chatShutdownStarted) return;
            if (timeRange.IsTimelineInteracting) { dirty = true; debounce.Stop(); return; }
            dirty = true;
            debounce.Stop();
            debounce.Start();
        };
        timeRange.PropertyChanged += (_, args) =>
        {
            if (_chatShutdownStarted) return;
            if (args.PropertyName == nameof(TimeRangeViewModel.IsTimelineInteracting))
            {
                if (!timeRange.IsTimelineInteracting && dirty) PersistNow();
            }
            else if (args.PropertyName is nameof(TimeRangeViewModel.FollowNow) or nameof(TimeRangeViewModel.SelectedPreset))
            {
                if (timeRange.IsTimelineInteracting) { dirty = true; debounce.Stop(); return; }
                dirty = true;
                debounce.Stop();
                debounce.Start();
            }
        };
    }

    private void FlushWorkspacePreferencesOnClose(MainWindowViewModel? activeViewModel)
    {
        if (_clientPreferences is not { } preferences) return;
        var source = activeViewModel ?? _primaryChatViewModel;
        if (source is null) return;
        if (!source.IsQwenProvider && source.SelectedAiModel is { } model && source.AiModels.Contains(model) &&
            !string.Equals(preferences.PreferredCodexModel ?? LocalAiDefaults.PreferredModelId, model, StringComparison.Ordinal))
        {
            QueueWorkspacePreferenceSave(() => preferences.SavePreferredCodexModel(model));
        }
        var publicWeb = source.PublicWebEnabled;
        if (preferences.PublicWebEnabled != publicWeb)
        {
            QueueWorkspacePreferenceSave(() => preferences.SavePublicWebEnabled(publicWeb));
        }
        if (source.TimeRange.CapturePreference() is { } range && !Equals(preferences.LastTimeRange, range))
        {
            QueueWorkspacePreferenceSave(() => preferences.SaveLastTimeRange(range));
        }
    }

    private void QueueWorkspacePreferenceSave(Action save)
    {
        lock (_workspacePreferenceSaveGate)
        {
            _workspacePreferenceSaveTask = _workspacePreferenceSaveTask.ContinueWith(_ =>
            {
                try { save(); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
                { /* Non-critical workspace state memory never crashes the interactive session. */ }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    private Task WaitForWorkspacePreferenceSavesAsync()
    {
        lock (_workspacePreferenceSaveGate) return _workspacePreferenceSaveTask;
    }

    private async Task<bool> SwitchGlobalAiProviderAsync(string provider, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_chatShutdownStarted || _clientPreferences is not { } preferences || _academicWorkflow is not { } workflow)
            return false;
        var previous = preferences.GlobalAiProvider;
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
        if (provider == previous) return true;

        preferences.SaveGlobalAiProvider(provider);
        try
        {
            workflow.SelectProviderRecipient(useQwen);
        }
        catch
        {
            preferences.SaveGlobalAiProvider(previous);
            throw;
        }
        _primaryChatViewModel?.ApplyGlobalAiProvider(provider);
        foreach (var entry in _chatThreads)
        {
            if (!ReferenceEquals(entry.ViewModel, _primaryChatViewModel)) entry.ViewModel.ApplyGlobalAiProvider(provider);
        }
        return true;
    }

    private bool HasQwenWorkspaceCredential()
    {
        try { return _qwenCredentials?.IsConfigured == true; }
        catch (QwenCredentialException) { return false; }
    }
}
