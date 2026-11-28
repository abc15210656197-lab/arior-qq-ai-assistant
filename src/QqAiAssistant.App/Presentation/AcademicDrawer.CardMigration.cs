using System.Windows;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicDrawer
{
    private void ApplyCardMigrationProgress(AcademicDrawerSnapshot snapshot)
    {
        if (snapshot.CardMigration is not { } progress ||
            (!progress.HasWork && !progress.IsRunning && progress.Status is null))
        {
            CardMigrationPanel.Visibility = Visibility.Collapsed;
            return;
        }
        CardMigrationPanel.Visibility = Visibility.Visible;

        var lines = new List<string>();
        if (progress.Status is { } status) lines.Add(status);
        if (progress.LocalChecked + progress.LocalPending > 0)
            lines.Add($"本机核对 {progress.LocalChecked:N0}/{progress.LocalChecked + progress.LocalPending:N0} 张" +
                (progress.UncheckableSources > 0 ? $"，{progress.UncheckableSources:N0} 条来源无法核对" : ""));
        var modelTotal = progress.Written + progress.ModelPending + progress.Failed;
        if (modelTotal > 0)
        {
            lines.Add($"展示文字 {progress.Written:N0}/{modelTotal:N0} 张" +
                (progress.Failed > 0 ? $"，{progress.Failed:N0} 张待重试" : ""));
            if (progress.SourceUnavailable > 0) lines.Add($"{progress.SourceUnavailable:N0} 张缺少本机原文");
            if (progress.InputTooLarge > 0) lines.Add($"{progress.InputTooLarge:N0} 张原文超过单次整理上限");
            if (!progress.CanSend) lines.Add("先开启学业整理并确认读取范围，才能补写展示文字。");
            else if (progress.QuotaUntil is { } quota) lines.Add($"模型额度预计 {quota.ToLocalTime():MM-dd HH:mm} 恢复。");
            else if (!progress.IsRunning && progress.ModelPending + progress.Failed > 0)
                lines.Add($"开始后会由 {progress.Provider} 为待整理卡片逐张补写展示文字，使用模型额度。");
        }
        CardMigrationStatus.Text = string.Join(" · ", lines);
        StartCardMigrationButton.Visibility = progress.IsRunning || !progress.HasWork ? Visibility.Collapsed : Visibility.Visible;
        StartCardMigrationButton.IsEnabled = progress.LocalPending > 0 || progress.CanSend && progress.QuotaUntil is null;
        StartCardMigrationButton.Content = progress.Failed > 0 ? "重试未完成" :
            progress.Status is null ? "整理旧卡片" : "继续整理";
        PauseCardMigrationButton.Visibility = progress.IsRunning ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void StartCardMigration_OnClick(object sender, RoutedEventArgs e) =>
        await RunAsync(_source.StartCardMigrationAsync, "旧卡片整理暂时无法开始。");

    private async void PauseCardMigration_OnClick(object sender, RoutedEventArgs e) =>
        await RunAsync(_source.PauseCardMigrationAsync, "旧卡片整理暂时无法暂停。");
}
