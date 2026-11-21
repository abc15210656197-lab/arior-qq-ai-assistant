using System.Windows;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App;

public partial class MainWindow
{
    private bool _academicSettingsBusy;
    private bool _academicSettingsReading;
    private int _academicSettingsRevision;

    private void ConfigureAcademicRuleEditor()
    {
        AcademicRuleAutomationStaging.Children.Remove(AcademicRuleAutomationSettings);
        AcademicReadingRules.AutomationSettings = AcademicRuleAutomationSettings;
        AcademicReadingRules.SaveRequested = SaveAcademicReadingRulesAsync;
        AcademicReadingRules.AuthorizeRequested = AuthorizeAcademicReadingRuleAsync;
        AcademicReadingRules.EditingModeChanged += UpdateAcademicRuleCadence;
        UpdateAcademicRuleCadence();
    }

    private void WorkspaceSettings_OnClick(object sender, RoutedEventArgs args)
    {
        if (DataContext is not MainWindowViewModel viewModel) return;
        if (!viewModel.LearningReviewOwner.HasPendingLearningProposals)
        {
            viewModel.OpenSettingsCommand.Execute(null);
            return;
        }
        viewModel.OpenAcademicSettings();
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            if (_closed || !AcademicLearningReview.IsVisible) return;
            var top = AcademicLearningReview.TranslatePoint(new Point(), AcademicSettingsScroll).Y;
            AcademicSettingsScroll.ScrollToVerticalOffset(Math.Max(0, AcademicSettingsScroll.VerticalOffset + top - 8));
            OpenAcademicLearningReview(viewModel.LearningReviewOwner);
        }));
    }

    private void AcademicLearningReview_OnClick(object sender, RoutedEventArgs args)
    {
        if (DataContext is MainWindowViewModel viewModel)
            OpenAcademicLearningReview(viewModel.LearningReviewOwner);
    }

    private void OpenAcademicLearningReview(MainWindowViewModel owner)
    {
        var dialog = new AcademicLearningReviewWindow(owner) { Owner = this };
        dialog.ShowDialog();
    }

    private void UpdateAcademicRuleCadence()
    {
        var mode = AcademicReadingRules.EditingMode;
        AcademicOfficialCadence.Visibility = SettingsVisibility(mode == AcademicReadingMode.Official);
        AcademicCommunityCadence.Visibility = SettingsVisibility(mode == AcademicReadingMode.Community);
    }

    private void AcademicSettingsScroll_OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (args.NewValue is true) QueueAcademicSettingsRefresh();
        else if (AcademicSettingsError is not null) SetAcademicSettingsError(null);
    }

    private void QueueAcademicSettingsRefresh()
    {
        if (_closed || !AcademicSettingsScroll.IsVisible) return;
        _academicSettingsRevision++;
        if (!_academicSettingsReading) _ = RefreshAcademicSettingsAsync();
    }

    private async Task RefreshAcademicSettingsAsync()
    {
        _academicSettingsReading = true;
        try
        {
            int revision;
            do
            {
                revision = _academicSettingsRevision;
                var source = _academicDrawerSource;
                var snapshot = source is null ? null : await Task.Run(source.GetScheduleSnapshot);
                if (_closed || !AcademicSettingsScroll.IsVisible) return;
                if (revision == _academicSettingsRevision && ReferenceEquals(source, _academicDrawerSource))
                    ApplyAcademicSettings(snapshot);
            }
            while (revision != _academicSettingsRevision);
        }
        catch (Exception)
        {
            if (!_closed && AcademicSettingsScroll.IsVisible)
            {
                ApplyAcademicSettings(null);
                SetAcademicSettingsError("暂时无法读取后台状态，请重新打开此页。");
            }
        }
        finally { _academicSettingsReading = false; }
    }

    private void ApplyAcademicSettings(AcademicDrawerSnapshot? snapshot)
    {
        AcademicReadingRules.ApplySnapshot(snapshot, DataContext as MainWindowViewModel);
        var workflow = snapshot?.Workflow;
        var isConfigured = workflow?.EnabledAtUtc is not null;
        var needsConsent = workflow?.RequiresProviderAuthorization == true;
        var canRead = workflow?.Enabled == true && !needsConsent &&
            snapshot!.ReadingScopesByRule.Values.Any(scope => scope.AuthorizedGroupIds.Count > 0);
        var previewFailures = snapshot?.PreviewFailures ?? 0;
        AcademicSettingsStatus.Text = (snapshot?.StatusText ?? "连接 QQ 后即可开启学业助手。") +
            (previewFailures > 0 ? $" · {previewFailures:N0} 条预览消息待重试" : "");
        AcademicCommunitySettingsStatus.Text = snapshot?.CommunityStatusText ?? "";
        AcademicCommunitySettingsStatus.Visibility = SettingsVisibility(AcademicCommunitySettingsStatus.Text.Length > 0);
        AcademicPauseButton.Visibility = SettingsVisibility(isConfigured && !needsConsent &&
            (workflow!.Enabled || snapshot?.IsPaused == true));
        AcademicPauseButton.Content = snapshot?.IsPaused == true ? "恢复自动整理" : "暂停自动整理";
        AcademicPauseButton.IsEnabled = !_academicSettingsBusy;
        AcademicRefreshButton.Visibility = SettingsVisibility(canRead);
        AcademicRefreshButton.Content = snapshot?.IsRefreshing == true ? "正在整理…" : "补查并重新整理已授权群";
        AcademicRefreshButton.IsEnabled = !_academicSettingsBusy && snapshot?.IsRefreshing == false;
        AcademicRetryButton.Visibility = SettingsVisibility(canRead && (workflow is { Pending: > 0 } or { Failed: > 0 }
            or { GroupIds.Count: > 0, PreviewConfirmed: false, PreviewSeeded: false } || previewFailures > 0 ||
            snapshot?.CanRetryResummary == true || snapshot?.CommunityRetryPending == true));
        AcademicRetryButton.IsEnabled = !_academicSettingsBusy && snapshot?.IsRefreshing == false;
        AcademicSettingsImportTimetableButton.IsEnabled = !_academicSettingsBusy &&
            _academicDrawerSource is AcademicWorkflowController && workflow is not null;
    }

    private static Visibility SettingsVisibility(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private async Task AuthorizeAcademicReadingRuleAsync(string ruleId, IReadOnlyList<string> expectedGroupIds, string context)
    {
        if (_academicSettingsBusy || _academicDrawerSource is not { } source || AcademicReadingRules.HasUnsavedChanges)
            throw new InvalidOperationException("请先保存规则组，等后台更新完成后再授权。");
        _academicSettingsBusy = true;
        AcademicPauseButton.IsEnabled = false;
        try
        {
            await source.AuthorizeReadingRuleAsync(ruleId, expectedGroupIds, context);
            if (!_closed && ReferenceEquals(source, _academicDrawerSource)) _academicDrawer?.SelectPendingImportPreview();
        }
        finally
        {
            _academicSettingsBusy = false;
            QueueAcademicSettingsRefresh();
        }
    }

    private async void AcademicPause_OnClick(object sender, RoutedEventArgs args) =>
        await RunAcademicSettingsActionAsync((source, snapshot) => source.SetPausedAsync(!snapshot.IsPaused),
            "未能更改后台读取状态，请重试。");

    private async void AcademicRefresh_OnClick(object sender, RoutedEventArgs args) =>
        await RunAcademicSettingsActionAsync((source, _) => source.RefreshAsync(), "未能开始补查和重新整理，原事项已保留。");

    private async void AcademicRetry_OnClick(object sender, RoutedEventArgs args) =>
        await RunAcademicSettingsActionAsync((source, _) => source.RetryAsync(), "未能重新开始整理，请检查模型连接。");

    private void AcademicSettingsImportTimetable_OnClick(object sender, RoutedEventArgs args)
    {
        if (_academicDrawerSource is AcademicWorkflowController controller) OpenNjuTimetableImport(controller);
    }

    private async Task RunAcademicSettingsActionAsync(Func<IAcademicDrawerSource, AcademicDrawerSnapshot, Task> action, string errorMessage)
    {
        if (_academicSettingsBusy || _academicDrawerSource is not { } source) return;
        _academicSettingsBusy = true;
        AcademicPauseButton.IsEnabled = AcademicRefreshButton.IsEnabled = AcademicRetryButton.IsEnabled =
            AcademicSettingsImportTimetableButton.IsEnabled = false;
        SetAcademicSettingsError(null);
        try
        {
            var snapshot = await Task.Run(source.GetScheduleSnapshot);
            if (!_closed && AcademicSettingsScroll.IsVisible && ReferenceEquals(source, _academicDrawerSource))
                await action(source, snapshot);
        }
        catch (Exception)
        {
            if (!_closed && AcademicSettingsScroll.IsVisible) SetAcademicSettingsError(errorMessage);
        }
        finally
        {
            _academicSettingsBusy = false;
            QueueAcademicSettingsRefresh();
        }
    }

    private async Task SaveAcademicReadingRulesAsync(IReadOnlyList<AcademicReadingRule> rules, string context)
    {
        if (_academicSettingsBusy || _academicDrawerSource is not { } source)
            throw new InvalidOperationException("后台正在更新，请稍后再保存。");
        await source.SaveReadingRulesAsync(rules, context);
        if (!_closed && ReferenceEquals(_academicDrawerSource, source)) QueueAcademicSettingsRefresh();
    }

    private void SetAcademicSettingsError(string? error)
    {
        AcademicSettingsError.Text = error ?? string.Empty;
        AcademicSettingsError.Visibility = SettingsVisibility(error is not null);
    }

}
