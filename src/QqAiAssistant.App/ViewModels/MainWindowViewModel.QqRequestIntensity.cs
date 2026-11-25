using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private int _qqRequestIntensityLevel = QqRequestIntensityPolicy.DefaultLevel;
    private string _qqRequestIntensityStatus = string.Empty;
    private Action<int>? _saveQqRequestIntensity;
    private Action<int>? _applyQqRequestIntensity;

    public int QqRequestIntensityMin => QqRequestIntensityPolicy.MinimumLevel;
    public int QqRequestIntensityMax => QqRequestIntensityPolicy.MaximumLevel;

    public int QqRequestIntensityLevel
    {
        get => _qqRequestIntensityLevel;
        set
        {
            var clamped = QqRequestIntensityPolicy.ClampLevel(value);
            if (!SetProperty(ref _qqRequestIntensityLevel, clamped)) return;
            _applyQqRequestIntensity?.Invoke(clamped);
            var saved = true;
            try { _saveQqRequestIntensity?.Invoke(clamped); }
            catch { saved = false; }
            QqRequestIntensityStatus = saved ? string.Empty : "请求强度已立即生效，但未能写入本机配置，请检查 D 盘权限。";
            NotifyQqRequestIntensityDisplayChanged();
        }
    }

    public string QqRequestIntensityLabel => QqRequestIntensityPolicy.ForLevel(_qqRequestIntensityLevel).Label;

    public string QqRequestIntensitySummary => QqRequestIntensityPolicy.ForLevel(_qqRequestIntensityLevel).DetailedSummary;

    public string QqRequestIntensityCompactSummary => QqRequestIntensityPolicy.ForLevel(_qqRequestIntensityLevel).CompactSummary;

    public string QqRequestIntensityRiskWarning => QqRequestIntensityPolicy.ForLevel(_qqRequestIntensityLevel).RiskWarning;

    public string QqRequestIntensityStatus
    {
        get => _qqRequestIntensityStatus;
        private set => SetProperty(ref _qqRequestIntensityStatus, value);
    }

    internal void ConfigureQqRequestIntensity(int level, Action<int>? save, Action<int>? applyLive)
    {
        _saveQqRequestIntensity = save;
        _applyQqRequestIntensity = applyLive;
        _qqRequestIntensityLevel = QqRequestIntensityPolicy.ClampLevel(level);
        _applyQqRequestIntensity?.Invoke(_qqRequestIntensityLevel);
        QqRequestIntensityStatus = string.Empty;
        OnPropertyChanged(nameof(QqRequestIntensityLevel));
        NotifyQqRequestIntensityDisplayChanged();
    }

    private void NotifyQqRequestIntensityDisplayChanged()
    {
        OnPropertyChanged(nameof(QqRequestIntensityLabel));
        OnPropertyChanged(nameof(QqRequestIntensitySummary));
        OnPropertyChanged(nameof(QqRequestIntensityCompactSummary));
        OnPropertyChanged(nameof(QqRequestIntensityRiskWarning));
    }
}
