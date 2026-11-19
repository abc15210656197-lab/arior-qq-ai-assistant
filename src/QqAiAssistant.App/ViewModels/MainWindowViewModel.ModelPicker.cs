using System.Collections.Specialized;
using System.ComponentModel;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.ViewModels;

public sealed record ComposerModelChoice(string Label, bool IsSelected, RelayCommand SelectCommand);

public sealed partial class MainWindowViewModel
{
    private bool _composerModelPickerInitialized;
    private bool _isComposerModelListVisible;
    private RelayCommand? _openComposerModelListCommand;
    private RelayCommand? _showComposerModelOverviewCommand;

    public bool IsComposerModelListVisible
    {
        get => _isComposerModelListVisible;
        private set
        {
            if (!SetProperty(ref _isComposerModelListVisible, value)) return;
            OnPropertyChanged(nameof(IsComposerModelOverviewVisible));
        }
    }
    public bool IsComposerModelOverviewVisible => !IsComposerModelListVisible;
    public bool ComposerModelsEmpty => AiModels.Count == 0;
    public int ComposerReasoningMaximum => Math.Max(0, AiReasoningOptions.Count - 1);
    // A fixed visual range avoids WPF coercing an old index into a different
    // model's effort when its supported option count changes during binding.
    public double ComposerReasoningTickFrequency => ComposerReasoningMaximum == 0 ? 1 : 1d / ComposerReasoningMaximum;
    public double ComposerReasoningFraction
    {
        get => ComposerReasoningMaximum == 0 ? 0 : ComposerReasoningIndex / ComposerReasoningMaximum;
        set
        {
            if (!double.IsFinite(value) || value is < 0 or > 1) return;
            ComposerReasoningIndex = Math.Round(value * ComposerReasoningMaximum, MidpointRounding.AwayFromZero);
        }
    }
    public double ComposerReasoningIndex
    {
        get
        {
            for (var index = 0; index < AiReasoningOptions.Count; index++)
                if (AiReasoningOptions[index].Value == SelectedAiReasoningOption?.Value) return index;
            return 0;
        }
        set
        {
            if (!CanChangeAiReasoning || !double.IsFinite(value) || value < 0 || value > ComposerReasoningMaximum) return;
            SelectedAiReasoningOption = AiReasoningOptions[(int)Math.Round(value, MidpointRounding.AwayFromZero)];
        }
    }

    public IReadOnlyList<ComposerModelChoice> ComposerProviderChoices => HasGlobalAiProviderSettings
        ? AiProviders.Select(provider =>
        {
            // The same two connections as in settings; choosing one here switches the whole app.
            var command = provider == QwenProvider ? UseGlobalQwenCommand! : UseGlobalCodexCommand!;
            return new ComposerModelChoice(provider == QwenProvider ? "API" : "Codex",
                provider == QwenProvider ? IsGlobalQwenProvider : IsGlobalCodexProvider,
                new RelayCommand(() => { if (!_disposed && CanChangeAiProvider) command.Execute(null); },
                    () => !_disposed && CanChangeAiProvider && command.CanExecute(null)));
        }).ToArray()
        : (_applicationAiProvider is null ? AiProviders : [SelectedAiProvider]).Select(provider =>
        new ComposerModelChoice(provider, SelectedAiProvider == provider, new RelayCommand(() =>
        {
            if (_disposed || !CanChangeAiProvider || !AiProviders.Contains(provider)) return;
            SelectedAiProvider = provider;
        }, () => _applicationAiProvider is null && !_disposed && CanChangeAiProvider))).ToArray();

    public IReadOnlyList<ComposerModelChoice> ComposerModelChoices => AiModels.Select(model =>
        new ComposerModelChoice(model, SelectedAiModel == model, new RelayCommand(() =>
        {
            if (_disposed || !CanChangeAiProvider || !AiModels.Contains(model)) return;
            SelectedAiModel = model;
            IsComposerModelListVisible = false;
        }, () => !_disposed && CanChangeAiProvider && AiModels.Contains(model)))).ToArray();

    public RelayCommand OpenComposerModelListCommand => _openComposerModelListCommand ??= new(
        () => IsComposerModelListVisible = true, () => !_disposed);
    public RelayCommand ShowComposerModelOverviewCommand => _showComposerModelOverviewCommand ??= new(
        () => IsComposerModelListVisible = false, () => !_disposed);

    /// <summary>The popup opens on its overview; subscriptions are owned by the existing VM lifetime.</summary>
    public void OpenComposerModelPicker()
    {
        if (_disposed) return;
        if (!_composerModelPickerInitialized)
        {
            _composerModelPickerInitialized = true;
            PropertyChanged += ComposerModelPickerChanged;
            AiModels.CollectionChanged += ComposerModelCatalogChanged;
            _lifetime.Token.Register(() =>
            {
                PropertyChanged -= ComposerModelPickerChanged;
                AiModels.CollectionChanged -= ComposerModelCatalogChanged;
            });
        }
        IsComposerModelListVisible = false;
        RefreshComposerModelPicker();
    }

    private void ComposerModelCatalogChanged(object? sender, NotifyCollectionChangedEventArgs args) => RefreshComposerModelPicker();
    private void ComposerModelPickerChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(SelectedAiProvider) or nameof(AiProviders) or nameof(SelectedAiModel) or
            nameof(SelectedAiReasoningOption) or nameof(AiReasoningOptions) or nameof(CanChangeAiProvider) or nameof(CanChangeAiReasoning))
            RefreshComposerModelPicker();
    }
    private void RefreshComposerModelPicker()
    {
        if (_disposed) return;
        foreach (var property in new[] { nameof(ComposerProviderChoices), nameof(ComposerModelChoices), nameof(ComposerModelsEmpty),
            nameof(ComposerReasoningMaximum), nameof(ComposerReasoningTickFrequency), nameof(ComposerReasoningIndex),
            nameof(ComposerReasoningFraction) }) OnPropertyChanged(property);
    }
}
