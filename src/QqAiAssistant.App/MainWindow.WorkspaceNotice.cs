using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App;

public partial class MainWindow
{
    private bool _workspaceNoticePresentationConfigured;
    private MainWindowViewModel? _workspaceNoticePresentationSource;

    private void WorkspaceNoticeOverlay_OnLoaded(object sender, RoutedEventArgs args) => RefreshWorkspaceNoticePresentation();

    private void OnWorkspaceNoticeDataContextChanged(object sender, DependencyPropertyChangedEventArgs args) =>
        ObserveWorkspaceNotice(args.NewValue as MainWindowViewModel);

    private void ObserveWorkspaceNotice(MainWindowViewModel? source)
    {
        if (_workspaceNoticePresentationSource is not null)
            _workspaceNoticePresentationSource.PropertyChanged -= OnWorkspaceNoticePresentationChanged;
        _workspaceNoticePresentationSource = source;
        if (source is not null) source.PropertyChanged += OnWorkspaceNoticePresentationChanged;
        RefreshWorkspaceNoticePresentation();
    }

    private void OnWorkspaceNoticePresentationChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!ReferenceEquals(sender, _workspaceNoticePresentationSource)) return;
        if (args.PropertyName is not (null or nameof(MainWindowViewModel.HasWorkspaceNotice) or
            nameof(MainWindowViewModel.WorkspaceNoticeMessage) or nameof(MainWindowViewModel.WorkspaceNoticeIsError) or
            nameof(MainWindowViewModel.CanConnectFromNotice) or nameof(MainWindowViewModel.CanRetrySyncFromNotice) or
            nameof(MainWindowViewModel.CanConnectModelFromNotice) or nameof(MainWindowViewModel.CanOpenModelSettingsFromNotice) or
            nameof(MainWindowViewModel.CanContinueWithArchived) or nameof(MainWindowViewModel.CanCancelFromNotice))) return;
        if (Dispatcher.CheckAccess()) RefreshWorkspaceNoticePresentation();
        else if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            _ = Dispatcher.InvokeAsync(RefreshWorkspaceNoticePresentation, DispatcherPriority.DataBind);
    }

    private void RefreshWorkspaceNoticePresentation()
    {
        if (_closed) return;
        if (!_workspaceNoticePresentationConfigured)
        {
            _workspaceNoticePresentationConfigured = true;
            DataContextChanged += OnWorkspaceNoticeDataContextChanged;
            Closed += OnWorkspaceNoticePresentationClosed;
            _workspaceNoticePresentationSource = DataContext as MainWindowViewModel;
            if (_workspaceNoticePresentationSource is not null)
                _workspaceNoticePresentationSource.PropertyChanged += OnWorkspaceNoticePresentationChanged;
        }
        var source = _workspaceNoticePresentationSource ?? DataContext as MainWindowViewModel;
        if (source is { HasWorkspaceNotice: true })
            WorkspaceNoticeOverlay.DataContext = WorkspaceNoticeDisplay.Capture(source);
        // Keep the prior text, error decoration and action layout intact while leaving.
        RightSlideVisibility.SetIsOpen(WorkspaceNoticeOverlay, _workspaceNoticeReady && source?.HasWorkspaceNotice == true);
    }

    private void OnWorkspaceNoticePresentationClosed(object? sender, EventArgs args)
    {
        if (_workspaceNoticePresentationSource is not null)
            _workspaceNoticePresentationSource.PropertyChanged -= OnWorkspaceNoticePresentationChanged;
        _workspaceNoticePresentationSource = null;
        DataContextChanged -= OnWorkspaceNoticeDataContextChanged;
        Closed -= OnWorkspaceNoticePresentationClosed;
        RightSlideVisibility.Stop(WorkspaceNoticeOverlay);
        WorkspaceNoticeOverlay.ClearValue(DataContextProperty);
    }
}

internal sealed record WorkspaceNoticeDisplay(string WorkspaceNoticeMessage, bool WorkspaceNoticeIsError,
    bool CanConnectFromNotice, bool CanRetrySyncFromNotice, bool CanConnectModelFromNotice,
    bool CanOpenModelSettingsFromNotice, bool CanContinueWithArchived, bool CanCancelFromNotice,
    ICommand DismissWorkspaceNoticeCommand, ICommand ConnectCommand, ICommand RetrySyncFromNoticeCommand,
    ICommand ConnectAiModelCommand, ICommand OpenModelSettingsFromNoticeCommand, ICommand ContinueWithArchivedCommand,
    ICommand CancelAiCommand)
{
    internal static WorkspaceNoticeDisplay Capture(MainWindowViewModel source) => new(
        source.WorkspaceNoticeMessage, source.WorkspaceNoticeIsError, source.CanConnectFromNotice,
        source.CanRetrySyncFromNotice, source.CanConnectModelFromNotice, source.CanOpenModelSettingsFromNotice,
        source.CanContinueWithArchived, source.CanCancelFromNotice, source.DismissWorkspaceNoticeCommand,
        source.ConnectCommand, source.RetrySyncFromNoticeCommand, source.ConnectAiModelCommand,
        source.OpenModelSettingsFromNoticeCommand, source.ContinueWithArchivedCommand, source.CancelAiCommand);
}
