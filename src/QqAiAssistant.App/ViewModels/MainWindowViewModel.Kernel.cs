using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    internal const string SnowLumaKernelLabel = "SnowLuma 2.3.2（默认）";
    internal const string NapCatKernelLabel = "NapCat 4.18.38";
    private string? _selectedQqKernel;
    private string? _qqKernelStatus;
    private Action<QqKernel>? _saveQqKernel;

    public IReadOnlyList<string> QqKernelOptions { get; } = [SnowLumaKernelLabel, NapCatKernelLabel];

    public string SelectedQqKernel
    {
        get => _selectedQqKernel ??= Label(QqLoginSessions.Current);
        set
        {
            if (value is null || !QqKernelOptions.Contains(value) || value == SelectedQqKernel) return;
            var kernel = value == SnowLumaKernelLabel ? QqKernel.SnowLuma : QqKernel.NapCat;
            try { (_saveQqKernel ?? QqKernelPreference.Save)(kernel); }
            catch
            {
                QqKernelStatus = "内核选择未能保存，仍使用 " + Label(QqLoginSessions.Current) + "；请检查 D 盘配置。";
                OnPropertyChanged(nameof(SelectedQqKernel));
                return;
            }
            _selectedQqKernel = value;
            OnPropertyChanged(nameof(SelectedQqKernel));
            QqKernelStatus = kernel == QqLoginSessions.Current
                ? "正在使用 " + value + "。"
                : "已保存。重启助手后改用 " + value + "；本次仍使用 " + Label(QqLoginSessions.Current) + "。";
        }
    }

    public string QqKernelStatus
    {
        get => _qqKernelStatus ??= QqLoginSessions.Current == QqKernel.SnowLuma
            ? "SnowLuma 接入本机已登录的 QQ。它需要先收到某个会话的新消息才能为该会话翻页补查，安静的群与关闭期间的私聊可能补不回；遇到问题可切回 NapCat。"
            : "NapCat 使用助手管理的 QQ 登录，可读取本机较深的历史。";
        private set => SetProperty(ref _qqKernelStatus, value);
    }

    /// <summary>Test seam; production saves to the protected local preference file.</summary>
    internal void ConfigureQqKernelPreference(Action<QqKernel> save) => _saveQqKernel = save;

    private static string Label(QqKernel kernel) => kernel == QqKernel.SnowLuma ? SnowLumaKernelLabel : NapCatKernelLabel;
}
