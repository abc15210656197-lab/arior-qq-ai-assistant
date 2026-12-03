using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows.Media;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.ViewModels;

public enum AiLoadingStepKind
{
    General,
    Memory,
    Route,
    Sync,
    Media,
    Plan,
    Read,
    Repair,
    Review,
    Arrange,
    Web,
    Render
}

public sealed class AiLoadingStepViewModel : ObservableObject
{
    private string _activeTitle;
    private string _completedTitle;
    private string _detail;
    private string _mediaProgressText = string.Empty;
    private string _elapsedText = string.Empty;
    private bool _isActive = true;
    private bool _showTopLine;
    private bool _showBottomLine;
    private bool _showActiveTail = true;
    private double _stepOpacity = 1.0;

    internal AiLoadingStepViewModel(
        string key,
        AiLoadingStepKind kind,
        string activeTitle,
        string completedTitle,
        long startedTimestamp,
        string? detail = null,
        bool isPlaceholder = false,
        bool keepActive = false)
    {
        Key = key;
        Kind = kind;
        _activeTitle = activeTitle;
        _completedTitle = completedTitle;
        _detail = detail ?? string.Empty;
        StartedTimestamp = startedTimestamp;
        IsPlaceholder = isPlaceholder;
        KeepActive = keepActive;
    }

    public string Key { get; }
    public AiLoadingStepKind Kind { get; }
    internal long StartedTimestamp { get; }
    internal bool IsPlaceholder { get; }
    internal bool KeepActive { get; }
    internal string CompletedTitle => _completedTitle;

    public string DisplayText => _isActive ? _activeTitle : _completedTitle;

    public string Detail
    {
        get => _detail;
        private set
        {
            if (!SetProperty(ref _detail, value ?? string.Empty)) return;
            OnPropertyChanged(nameof(HasDetail));
        }
    }

    public bool HasDetail => !string.IsNullOrWhiteSpace(_detail);

    public string MediaProgressText
    {
        get => _mediaProgressText;
        internal set => SetProperty(ref _mediaProgressText, value);
    }

    public string ElapsedText
    {
        get => _elapsedText;
        private set
        {
            if (!SetProperty(ref _elapsedText, value ?? string.Empty)) return;
            OnPropertyChanged(nameof(HasElapsed));
            OnPropertyChanged(nameof(ElapsedBadge));
        }
    }

    public bool HasElapsed => !_isActive && !string.IsNullOrWhiteSpace(_elapsedText);
    public string ElapsedBadge => HasElapsed ? $"  ·  {_elapsedText}" : string.Empty;

    public bool IsActive
    {
        get => _isActive;
        private set
        {
            if (!SetProperty(ref _isActive, value)) return;
            OnPropertyChanged(nameof(IsCompleted));
            OnPropertyChanged(nameof(DisplayText));
            OnPropertyChanged(nameof(HasElapsed));
            OnPropertyChanged(nameof(ElapsedBadge));
        }
    }

    public bool IsCompleted => !_isActive;

    public bool ShowTopLine
    {
        get => _showTopLine;
        internal set => SetProperty(ref _showTopLine, value);
    }

    public bool ShowBottomLine
    {
        get => _showBottomLine;
        internal set => SetProperty(ref _showBottomLine, value);
    }

    public bool ShowActiveTail
    {
        get => _showActiveTail;
        internal set => SetProperty(ref _showActiveTail, value);
    }

    public double StepOpacity
    {
        get => _stepOpacity;
        internal set => SetProperty(ref _stepOpacity, value);
    }

    private static readonly Dictionary<AiLoadingStepKind, Geometry> CachedIcons = BuildIconCache();

    public Geometry IconGeometry => CachedIcons[Kind];

    internal static Geometry ResolveIcon(string? kindName) =>
        Enum.TryParse<AiLoadingStepKind>(kindName, ignoreCase: false, out var kind) &&
        CachedIcons.TryGetValue(kind, out var geometry)
            ? geometry
            : CachedIcons[AiLoadingStepKind.General];

    private static Dictionary<AiLoadingStepKind, Geometry> BuildIconCache()
    {
        static Geometry Frozen(string data)
        {
            var geometry = Geometry.Parse(data);
            geometry.Freeze();
            return geometry;
        }
        return new Dictionary<AiLoadingStepKind, Geometry>
        {
            [AiLoadingStepKind.Memory] = Frozen("M8,3 A2.3,2.3 0 1 1 8,7.6 A2.3,2.3 0 1 1 8,3 M3.5,13 C3.8,10.4 5.7,9.2 8,9.2 C10.3,9.2 12.2,10.4 12.5,13 M13,2.4 L13,5.2 M11.6,3.8 L14.4,3.8"),
            [AiLoadingStepKind.Route] = Frozen("M3,12 L7.2,7.8 L13.2,7.8 M10.6,5.4 L13.2,7.8 L10.6,10.2 M7.2,7.8 L11.2,3.8"),
            [AiLoadingStepKind.Sync] = Frozen("M12.6,6.4 A4.8,4.8 0 1 0 11.7,11.1 M12.6,3.4 L12.6,6.4 L9.6,6.4"),
            [AiLoadingStepKind.Media] = Frozen("M2.6,4 A1,1 0 0 1 3.6,3 L12.4,3 A1,1 0 0 1 13.4,4 L13.4,12 A1,1 0 0 1 12.4,13 L3.6,13 A1,1 0 0 1 2.6,12 Z M3.2,11.2 L6.5,7.8 L9.3,10.3 L11.1,8.6 L13,10.6 M5.6,5.6 A0.6,0.6 0 1 1 5.6,6.8 A0.6,0.6 0 1 1 5.6,5.6"),
            [AiLoadingStepKind.Plan] = Frozen("M3,4.5 L4.8,4.5 M7.2,4.5 L13,4.5 M3,8 L4.8,8 M7.2,8 L13,8 M3,11.5 L4.8,11.5 M7.2,11.5 L11.4,11.5"),
            [AiLoadingStepKind.Read] = Frozen("M3.6,2.5 L9.8,2.5 L12.4,5.1 L12.4,13.5 L3.6,13.5 Z M9.6,2.5 L9.6,5.3 L12.4,5.3 M5.6,8.1 L10.4,8.1 M5.6,10.7 L9.2,10.7"),
            [AiLoadingStepKind.Repair] = Frozen("M7.2,3 A4.2,4.2 0 1 1 7.2,11.4 A4.2,4.2 0 1 1 7.2,3 M10.4,10.4 L13.4,13.4"),
            [AiLoadingStepKind.Review] = Frozen("M8,2.3 L12.5,4.1 L12.5,7.9 C12.5,10.8 10.6,12.7 8,13.7 C5.4,12.7 3.5,10.8 3.5,7.9 L3.5,4.1 Z M5.8,8.1 L7.3,9.6 L10.4,6.4"),
            [AiLoadingStepKind.Arrange] = Frozen("M8,2.8 L13.4,5.8 L8,8.8 L2.6,5.8 Z M2.6,8.6 L8,11.6 L13.4,8.6 M2.6,11.2 L8,14 L13.4,11.2"),
            [AiLoadingStepKind.Web] = Frozen("M8,2.5 A5.5,5.5 0 1 1 8,13.5 A5.5,5.5 0 1 1 8,2.5 M2.8,8 L13.2,8 M8,2.5 C6,4.7 6,11.3 8,13.5 M8,2.5 C10,4.7 10,11.3 8,13.5"),
            [AiLoadingStepKind.Render] = Frozen("M8,2.2 C8.5,5.6 10.4,7.5 13.8,8 C10.4,8.5 8.5,10.4 8,13.8 C7.5,10.4 5.6,8.5 2.2,8 C5.6,7.5 7.5,5.6 8,2.2 Z"),
            [AiLoadingStepKind.General] = Frozen("M8,3 C8.4,5.8 10.2,7.6 13,8 C10.2,8.4 8.4,10.2 8,13 C7.6,10.2 5.8,8.4 3,8 C5.8,7.6 7.6,5.8 8,3 Z")
        };
    }

    internal void UpdateActive(string activeTitle, string? completedTitle = null, string? detail = null)
    {
        if (!string.IsNullOrWhiteSpace(activeTitle) && !string.Equals(_activeTitle, activeTitle, StringComparison.Ordinal))
        {
            _activeTitle = activeTitle;
            if (_isActive) OnPropertyChanged(nameof(DisplayText));
        }
        if (!string.IsNullOrWhiteSpace(completedTitle)) _completedTitle = completedTitle;
        if (detail is not null) Detail = detail;
    }

    internal void MarkCompleted(string? completedTitleOverride, string? completedDetail, string elapsedText)
    {
        if (!string.IsNullOrWhiteSpace(completedTitleOverride)) _completedTitle = completedTitleOverride;
        MediaProgressText = string.Empty;
        Detail = completedDetail ?? string.Empty;
        ElapsedText = elapsedText;
        IsActive = false;
    }
}

/// <summary>
/// Maintains a concise, anti-spam footprint trail for an active AI request:
/// completed steps fade smoothly upward while the active step stays highlighted at the bottom.
/// </summary>
internal sealed class AiLoadingTrail
{
    private const int MaximumVisibleSteps = 12;
    private readonly Func<long> _getTimestamp;
    private readonly Func<long, long, TimeSpan> _getElapsed;

    public AiLoadingTrail()
        : this(Stopwatch.GetTimestamp, Stopwatch.GetElapsedTime)
    {
    }

    internal AiLoadingTrail(Func<long> getTimestamp, Func<long, long, TimeSpan> getElapsed)
    {
        _getTimestamp = getTimestamp;
        _getElapsed = getElapsed;
    }

    public ObservableCollection<AiLoadingStepViewModel> Steps { get; } = [];

    public void Reset(string? placeholderTitle = null)
    {
        Steps.Clear();
        if (!string.IsNullOrWhiteSpace(placeholderTitle))
        {
            Steps.Add(new AiLoadingStepViewModel(
                "placeholder", AiLoadingStepKind.General, placeholderTitle, placeholderTitle,
                _getTimestamp(), isPlaceholder: true));
            RecalculateVisuals();
        }
    }

    public void Clear() => Steps.Clear();

    public AiLoadingStepViewModel EnterStep(string key, AiLoadingStepKind kind, string activeTitle, string completedTitle,
        string? detail = null, bool keepActive = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (keepActive && Steps.FirstOrDefault(step => step.IsActive && step.KeepActive && step.Key == key) is { } parallel)
        {
            parallel.UpdateActive(activeTitle, completedTitle, detail);
            return parallel;
        }
        if (Steps.Count > 0 && Steps[^1].IsActive)
        {
            var current = Steps[^1];
            if (string.Equals(current.Key, key, StringComparison.Ordinal))
            {
                current.UpdateActive(activeTitle, completedTitle, detail);
                return current;
            }
            if (current.IsPlaceholder)
            {
                Steps.RemoveAt(Steps.Count - 1);
            }
            else if (!current.KeepActive)
            {
                var elapsed = _getElapsed(current.StartedTimestamp, _getTimestamp());
                current.MarkCompleted(null, null, FormatElapsed(elapsed));
            }
        }

        var step = new AiLoadingStepViewModel(key, kind, activeTitle, completedTitle, _getTimestamp(), detail,
            keepActive: keepActive);
        Steps.Add(step);
        while (Steps.Count > MaximumVisibleSteps)
            Steps.Remove(Steps.First(item => !item.IsActive || !item.KeepActive));
        RecalculateVisuals();
        return step;
    }

    public void UpdateActive(string? activeTitle = null, string? detail = null, string? completedTitle = null)
    {
        if (Steps.Count == 0 || !Steps[^1].IsActive) return;
        var current = Steps[^1];
        current.UpdateActive(activeTitle ?? current.DisplayText, completedTitle, detail);
    }

    public void CompleteStep(string key, string? completedTitleOverride = null, string? completedDetail = null,
        TimeSpan? elapsedOverride = null)
    {
        if (Steps.Count == 0) return;
        var current = Steps[^1];
        if (!current.IsActive || current.IsPlaceholder || !string.Equals(current.Key, key, StringComparison.Ordinal))
        {
            var parallel = Steps.FirstOrDefault(step => step.IsActive && step.KeepActive && step.Key == key);
            if (parallel is null) return;
            current = parallel;
        }
        var elapsed = elapsedOverride ?? _getElapsed(current.StartedTimestamp, _getTimestamp());
        current.MarkCompleted(completedTitleOverride, completedDetail, FormatElapsed(elapsed));
        RecalculateVisuals();
    }

    public ChatHistoryProcessingStep[] CaptureCompletedSnapshot(TimeSpan totalElapsed, string? fallbackTitle = null)
    {
        var now = _getTimestamp();
        var result = new List<ChatHistoryProcessingStep>(Math.Max(1, Steps.Count));
        foreach (var step in Steps)
        {
            if (step.IsPlaceholder) continue;
            var rawTitle = step.IsActive
                ? (string.IsNullOrWhiteSpace(step.CompletedTitle) ? step.DisplayText : step.CompletedTitle)
                : step.DisplayText;
            var title = SanitizeText(rawTitle, 256);
            if (string.IsNullOrWhiteSpace(title)) continue;
            var detail = SanitizeOptionalText(step.Detail, 512);
            var rawElapsed = step.IsActive
                ? FormatElapsed(_getElapsed(step.StartedTimestamp, now))
                : step.ElapsedText;
            var elapsed = SanitizeOptionalText(rawElapsed, 32);
            result.Add(new ChatHistoryProcessingStep(step.Kind.ToString(), title, detail, elapsed));
        }

        if (result.Count == 0)
        {
            var title = SanitizeText(string.IsNullOrWhiteSpace(fallbackTitle) ? "已完成本次处理" : fallbackTitle, 256);
            var elapsed = SanitizeOptionalText(FormatElapsed(totalElapsed), 32);
            result.Add(new ChatHistoryProcessingStep(nameof(AiLoadingStepKind.General), title, null, elapsed));
        }

        return result.Count <= 24 ? [.. result] : [.. result.TakeLast(24)];
    }

    private static string SanitizeText(string value, int maxLength)
    {
        var clean = value.Replace("\0", string.Empty, StringComparison.Ordinal).Trim();
        return clean.Length <= maxLength ? clean : clean[..maxLength];
    }

    private static string? SanitizeOptionalText(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var clean = SanitizeText(value, maxLength);
        return clean.Length == 0 ? null : clean;
    }

    internal static string FormatElapsed(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.FromMilliseconds(100)) return string.Empty;
        if (elapsed.TotalSeconds < 60) return $"{elapsed.TotalSeconds:F1}s";
        var totalSeconds = (int)Math.Round(elapsed.TotalSeconds);
        return $"{totalSeconds / 60}分{totalSeconds % 60:D2}秒";
    }

    private void RecalculateVisuals()
    {
        var count = Steps.Count;
        if (count == 0) return;
        var lastIndex = count - 1;
        var hasActiveTail = Steps[lastIndex].IsActive;
        for (var i = 0; i < count; i++)
        {
            var step = Steps[i];
            step.ShowTopLine = i > 0;
            step.ShowBottomLine = i < lastIndex;
            step.ShowActiveTail = i == lastIndex && step.IsActive;
            if (step.IsActive)
            {
                step.StepOpacity = 1.0;
            }
            else
            {
                var distance = hasActiveTail ? lastIndex - i : lastIndex - i + 1;
                step.StepOpacity = distance switch
                {
                    <= 1 => 0.74,
                    2 => 0.58,
                    _ => 0.45
                };
            }
        }
    }
}
