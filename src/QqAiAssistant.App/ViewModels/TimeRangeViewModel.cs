using System.Globalization;

namespace QqAiAssistant.App.ViewModels;

public sealed class TimeRangeViewModel : ObservableObject
{
    private const string DisplayFormat = "yyyy-MM-dd HH:mm";
    private const string CustomPreset = "自定义";
    private const string CustomHint = "拖动滑块或填写精确时间，查询范围限于当前已加载消息。";

    private readonly DateTimeOffset _availableStartUtc;
    private readonly DateTimeOffset _availableEndUtc;
    private readonly TimeProvider _timeProvider;
    private readonly bool _allowSampleFallback;
    private DateTimeOffset _startLocalInclusive;
    private DateTimeOffset _endLocalExclusive;
    private string _startLocalText;
    private string _endLocalText;
    private string _selectedPreset = CustomPreset;
    private string _presetHint = CustomHint;
    private bool _followNow;
    private bool _isTimelineInteracting;

    public TimeRangeViewModel(
        DateTimeOffset availableStart,
        DateTimeOffset availableEnd,
        TimeZoneInfo? displayTimeZone = null,
        TimeProvider? timeProvider = null,
        bool allowSampleFallback = true)
        : this(
            availableStart,
            availableEnd,
            availableStart,
            availableEnd,
            displayTimeZone,
            timeProvider,
            allowSampleFallback)
    {
    }

    public TimeRangeViewModel(
        DateTimeOffset availableStart,
        DateTimeOffset availableEnd,
        DateTimeOffset startInclusive,
        DateTimeOffset endExclusive,
        TimeZoneInfo? displayTimeZone = null,
        TimeProvider? timeProvider = null,
        bool allowSampleFallback = true)
    {
        DisplayTimeZone = displayTimeZone ?? TimeZoneInfo.Local;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _allowSampleFallback = allowSampleFallback;
        if (!allowSampleFallback) _presetHint = "指定参考时间；不代表对应日期已收录或完整。";
        _availableStartUtc = availableStart.ToUniversalTime();
        _availableEndUtc = availableEnd.ToUniversalTime();
        if (_availableEndUtc <= _availableStartUtc)
        {
            throw new ArgumentException(
                "The available end must be later than the available start.",
                nameof(availableEnd));
        }

        SliderMaximum = (_availableEndUtc - _availableStartUtc).TotalMinutes;
        SliderStepMinutes = ChooseSliderStep(SliderMaximum);
        _startLocalInclusive = NormalizeAndClamp(startInclusive);
        _endLocalExclusive = NormalizeAndClamp(endExclusive);
        _startLocalText = FormatLocal(_startLocalInclusive);
        _endLocalText = FormatLocal(_endLocalExclusive);
        TodayCommand = new RelayCommand(() => SelectCalendarPreset("今天", 1));
        LastThreeDaysCommand = new RelayCommand(() => SelectCalendarPreset("近 3 天", 3));
        LastSevenDaysCommand = new RelayCommand(() => SelectCalendarPreset("近 7 天", 7));
        CustomCommand = new RelayCommand(SelectCustomPreset);
        AllAvailableCommand = new RelayCommand(() =>
        {
            SetRange(_availableStartUtc, _availableEndUtc);
            PresetHint = _allowSampleFallback
                ? $"全部已加载消息：{FormatLocal(AvailableStartLocal)} ～ {FormatLocal(AvailableEndLocal)}。"
                : "已选择整个可指定时间窗口；不代表这些日期的 QQ 历史已收录或完整。";
        });
    }

    public event EventHandler? RangeChanged;

    public TimeZoneInfo DisplayTimeZone { get; }

    public string DisplayTimeZoneName => DisplayTimeZone.DisplayName;

    public RelayCommand TodayCommand { get; }

    public RelayCommand LastThreeDaysCommand { get; }

    public RelayCommand LastSevenDaysCommand { get; }

    public RelayCommand CustomCommand { get; }

    public RelayCommand AllAvailableCommand { get; }

    public string SelectedPreset
    {
        get => _selectedPreset;
        private set => SetProperty(ref _selectedPreset, value);
    }

    public string PresetHint
    {
        get => _presetHint;
        private set => SetProperty(ref _presetHint, value);
    }

    /// <summary>Resolved on an explicit refresh/question, never by a timer during an AI request.</summary>
    public bool FollowNow
    {
        get => _followNow;
        set
        {
            if (!SetProperty(ref _followNow, value)) return;
            if (value) RefreshFollowingNow();
        }
    }

    public bool IsTimelineInteracting
    {
        get => _isTimelineInteracting;
        private set => SetProperty(ref _isTimelineInteracting, value);
    }

    public void BeginTimelineInteraction() => IsTimelineInteracting = true;

    public void EndTimelineInteraction() => IsTimelineInteracting = false;

    public DateTimeOffset CaptureUtcNow() => _timeProvider.GetUtcNow();

    public void RefreshFollowingNow()
    {
        if (!FollowNow) return;
        var now = _timeProvider.GetUtcNow();
        var days = SelectedPreset switch { "今天" => 1, "近 3 天" => 3, "近 7 天" => 7, _ => 0 };
        // An invalid custom start must not silently revert to its previous valid value.
        if (days == 0 && !TryParseLocal(StartLocalText, out _)) return;
        var start = days == 0 ? StartUtcInclusive : CalendarBoundary(
            TimeZoneInfo.ConvertTime(now, DisplayTimeZone).Date.AddDays(1 - days));
        PresetHint = "截至本次操作时刻；提问或刷新前自动更新，运行中的回答范围保持固定。";
        SetRangeCore(start, now, synchronizeStartText: true, synchronizeEndText: true);
    }

    public DateTimeOffset AvailableStartLocal =>
        TimeZoneInfo.ConvertTime(_availableStartUtc, DisplayTimeZone);

    public DateTimeOffset AvailableEndLocal =>
        TimeZoneInfo.ConvertTime(_availableEndUtc, DisplayTimeZone);

    public DateTimeOffset StartLocalInclusive
    {
        get => _startLocalInclusive;
        set
        {
            SelectCustomPreset();
            SetRangeCore(
                value,
                _endLocalExclusive,
                synchronizeStartText: true,
                synchronizeEndText: false);
        }
    }

    public DateTimeOffset EndLocalExclusive
    {
        get => _endLocalExclusive;
        set
        {
            FollowNow = false;
            SelectCustomPreset();
            SetRangeCore(
                _startLocalInclusive,
                value,
                synchronizeStartText: false,
                synchronizeEndText: true);
        }
    }

    public string StartLocalText
    {
        get => _startLocalText;
        set
        {
            if (!SetProperty(ref _startLocalText, value ?? string.Empty))
            {
                return;
            }

            SelectCustomPreset();
            if (TryParseLocal(_startLocalText, out var parsed))
            {
                SetRangeCore(
                    parsed,
                    _endLocalExclusive,
                    synchronizeStartText: true,
                    synchronizeEndText: false,
                    raiseRangeChanged: false);
            }

            NotifyRangeStateChanged();
        }
    }

    public string EndLocalText
    {
        get => _endLocalText;
        set
        {
            if (!SetProperty(ref _endLocalText, value ?? string.Empty))
            {
                return;
            }

            FollowNow = false;
            SelectCustomPreset();
            if (TryParseLocal(_endLocalText, out var parsed))
            {
                SetRangeCore(
                    _startLocalInclusive,
                    parsed,
                    synchronizeStartText: false,
                    synchronizeEndText: true,
                    raiseRangeChanged: false);
            }

            NotifyRangeStateChanged();
        }
    }

    public DateTimeOffset StartUtcInclusive =>
        StartLocalInclusive.ToUniversalTime();

    public DateTimeOffset EndUtcExclusive =>
        EndLocalExclusive.ToUniversalTime();

    public double SliderMinimum => 0;

    public double SliderMaximum { get; }

    public double SliderStepMinutes { get; }

    public double SliderLargeChangeMinutes =>
        Math.Min(SliderMaximum, SliderStepMinutes * 4);

    public double StartSliderValue
    {
        get => ToSliderValue(StartUtcInclusive);
        set
        {
            EnsureFinite(value, nameof(value));
            var upperBound = Math.Max(
                SliderMinimum,
                EndSliderValue - MinimumSliderGap);
            var effective = Math.Clamp(value, SliderMinimum, upperBound);
            StartLocalInclusive = FromSliderValue(effective);
        }
    }

    public double EndSliderValue
    {
        get => ToSliderValue(EndUtcExclusive);
        set
        {
            EnsureFinite(value, nameof(value));
            var lowerBound = Math.Min(
                SliderMaximum,
                StartSliderValue + MinimumSliderGap);
            var effective = Math.Clamp(value, lowerBound, SliderMaximum);
            EndLocalExclusive = FromSliderValue(effective);
        }
    }

    public bool AreTextInputsValid =>
        TryParseLocal(StartLocalText, out _) &&
        TryParseLocal(EndLocalText, out _);

    public bool IsValid =>
        AreTextInputsValid && EndUtcExclusive > StartUtcInclusive;

    public string ValidationMessage => !AreTextInputsValid
        ? $"请按 {DisplayFormat} 输入有效的本地时间。"
        : IsValid
            ? string.Empty
            : "结束时间必须晚于开始时间。";

    public string RangeExplanation =>
        $"按本地时区“{DisplayTimeZoneName}”显示；查询采用半开区间 [起始, 结束)，结束时刻本身不包含。";

    public void SetRange(
        DateTimeOffset startInclusive,
        DateTimeOffset endExclusive)
    {
        FollowNow = false;
        SelectCustomPreset();
        SetRangeCore(
            startInclusive,
            endExclusive,
            synchronizeStartText: true,
            synchronizeEndText: true);
    }

    public Services.TimeRangePreference? CapturePreference()
    {
        if (!IsValid) return null;
        if (SelectedPreset is "今天" or "近 3 天" or "近 7 天")
            return new Services.TimeRangePreference(Services.TimeRangePreference.PresetMode,
                Preset: SelectedPreset, FollowNow: FollowNow);
        if (FollowNow)
        {
            var minutes = Math.Clamp(Math.Round((EndUtcExclusive - StartUtcInclusive).TotalMinutes), 1, 3650d * 1440d);
            return new Services.TimeRangePreference(Services.TimeRangePreference.RelativeMode,
                LookbackMinutes: minutes, FollowNow: true);
        }
        return new Services.TimeRangePreference(Services.TimeRangePreference.FixedMode,
            StartUtc: StartUtcInclusive, EndUtc: EndUtcExclusive, FollowNow: false);
    }

    public void ApplyPreference(Services.TimeRangePreference? preference)
    {
        if (preference is null)
        {
            LastSevenDaysCommand.Execute(null);
            FollowNow = true;
            return;
        }
        if (string.Equals(preference.Mode, Services.TimeRangePreference.PresetMode, StringComparison.Ordinal))
        {
            FollowNow = preference.FollowNow;
            switch (preference.Preset)
            {
                case "今天": TodayCommand.Execute(null); break;
                case "近 3 天": LastThreeDaysCommand.Execute(null); break;
                default: LastSevenDaysCommand.Execute(null); break;
            }
            if (preference.FollowNow) FollowNow = true;
            return;
        }
        if (string.Equals(preference.Mode, Services.TimeRangePreference.RelativeMode, StringComparison.Ordinal) &&
            preference.LookbackMinutes is >= 1 and <= 3650d * 1440d)
        {
            var now = _timeProvider.GetUtcNow();
            var rawStart = now.AddMinutes(-preference.LookbackMinutes.Value);
            var startTicks = rawStart.UtcTicks - (rawStart.UtcTicks % TimeSpan.TicksPerMinute);
            var startUtc = new DateTimeOffset(startTicks, TimeSpan.Zero);
            if (startUtc >= now) startUtc = now.AddMinutes(-1);
            SetRange(startUtc, now);
            FollowNow = true;
            return;
        }
        if (string.Equals(preference.Mode, Services.TimeRangePreference.FixedMode, StringComparison.Ordinal) &&
            preference.StartUtc is { } start && preference.EndUtc is { } end && end > start)
        {
            SetRange(start, end);
            if (IsValid) return;
        }
        LastSevenDaysCommand.Execute(null);
        FollowNow = true;
    }

    private void SelectCustomPreset()
    {
        SelectedPreset = CustomPreset;
        PresetHint = _allowSampleFallback ? CustomHint : "填写或拖动指定参考时间；查询仅使用已收录原文，补查历史可能不完整。";
    }

    private void SelectCalendarPreset(string label, int dayCount)
    {
        var now = _timeProvider.GetUtcNow();
        var today = TimeZoneInfo.ConvertTime(now, DisplayTimeZone).Date;
        var desiredStart = CalendarBoundary(today.AddDays(1 - dayCount));
        var desiredEnd = FollowNow ? now : CalendarBoundary(today.AddDays(1));
        var start = NormalizeAndClamp(desiredStart);
        var end = NormalizeAndClamp(desiredEnd);

        SelectedPreset = label;
        if (end <= start && _allowSampleFallback)
        {
            // The exclusive end may be midnight; its preceding instant belongs
            // to the last loaded calendar day rather than the following day.
            var latestDay = TimeZoneInfo.ConvertTime(
                _availableEndUtc.AddTicks(-1), DisplayTimeZone).Date;
            start = NormalizeAndClamp(CalendarBoundary(latestDay));
            end = NormalizeAndClamp(CalendarBoundary(latestDay.AddDays(1)));
            PresetHint = $"{label}没有已加载消息，显示最新样例日 {latestDay:yyyy-MM-dd}。";
        }
        else if (end <= start)
        {
            PresetHint = $"{label}不在可指定时间窗口内，请调整精确日期；不会替换成旧记录。";
        }
        else if (start.ToUniversalTime() != desiredStart.ToUniversalTime() ||
                 end.ToUniversalTime() != desiredEnd.ToUniversalTime())
        {
            PresetHint = _allowSampleFallback
                ? $"{label}按显示时区的自然日计算；仅显示与当前已加载范围重合的部分。"
                : $"{label}按显示时区的自然日计算，已限制在可指定日期窗口内；这不是已收录范围。";
        }
        else
        {
            PresetHint = FollowNow ? $"{label}按自然日起点计算，截至本次操作时刻；提问或刷新前更新。" :
                $"{label}按显示时区的自然日计算，结束于次日零点（不包含）。";
        }

        SetRangeCore(
            start,
            end,
            synchronizeStartText: true,
            synchronizeEndText: true);
    }

    private DateTimeOffset CalendarBoundary(DateTime date)
    {
        var local = DateTime.SpecifyKind(date, DateTimeKind.Unspecified);
        // Some time zones move their clocks at midnight. Advance to the first
        // valid minute of that date and choose the first occurrence if repeated.
        while (DisplayTimeZone.IsInvalidTime(local))
        {
            local = local.AddMinutes(1);
        }

        var offset = DisplayTimeZone.IsAmbiguousTime(local)
            ? DisplayTimeZone.GetAmbiguousTimeOffsets(local).Max()
            : DisplayTimeZone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset);
    }

    private double MinimumSliderGap =>
        Math.Min(SliderStepMinutes, SliderMaximum);

    private void SetRangeCore(
        DateTimeOffset startInclusive,
        DateTimeOffset endExclusive,
        bool synchronizeStartText,
        bool synchronizeEndText,
        bool raiseRangeChanged = true)
    {
        var normalizedStart = NormalizeAndClamp(startInclusive);
        var normalizedEnd = NormalizeAndClamp(endExclusive);
        var startChanged = normalizedStart != _startLocalInclusive;
        var endChanged = normalizedEnd != _endLocalExclusive;

        _startLocalInclusive = normalizedStart;
        _endLocalExclusive = normalizedEnd;
        if (startChanged)
        {
            OnPropertyChanged(nameof(StartLocalInclusive));
            OnPropertyChanged(nameof(StartUtcInclusive));
            OnPropertyChanged(nameof(StartSliderValue));
        }
        if (endChanged)
        {
            OnPropertyChanged(nameof(EndLocalExclusive));
            OnPropertyChanged(nameof(EndUtcExclusive));
            OnPropertyChanged(nameof(EndSliderValue));
        }

        var startTextChanged = synchronizeStartText &&
            SetProperty(
                ref _startLocalText,
                FormatLocal(_startLocalInclusive),
                nameof(StartLocalText));
        var endTextChanged = synchronizeEndText &&
            SetProperty(
                ref _endLocalText,
                FormatLocal(_endLocalExclusive),
                nameof(EndLocalText));
        if (!startChanged && !endChanged && !startTextChanged && !endTextChanged)
        {
            return;
        }

        NotifyRangeValidationProperties();
        if (raiseRangeChanged)
        {
            RangeChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void NotifyRangeStateChanged()
    {
        NotifyRangeValidationProperties();
        RangeChanged?.Invoke(this, EventArgs.Empty);
    }

    private void NotifyRangeValidationProperties()
    {
        OnPropertyChanged(nameof(AreTextInputsValid));
        OnPropertyChanged(nameof(IsValid));
        OnPropertyChanged(nameof(ValidationMessage));
    }

    private DateTimeOffset NormalizeAndClamp(DateTimeOffset value)
    {
        var utc = value.ToUniversalTime();
        if (utc < _availableStartUtc)
        {
            utc = _availableStartUtc;
        }
        else if (utc > _availableEndUtc)
        {
            utc = _availableEndUtc;
        }

        return TimeZoneInfo.ConvertTime(utc, DisplayTimeZone);
    }

    private bool TryParseLocal(string text, out DateTimeOffset value)
    {
        if (!DateTime.TryParseExact(
                text.Trim(),
                DisplayFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces,
                out var parsed))
        {
            value = default;
            return false;
        }

        var local = DateTime.SpecifyKind(parsed, DateTimeKind.Unspecified);
        if (DisplayTimeZone.IsInvalidTime(local))
        {
            value = default;
            return false;
        }

        var offset = DisplayTimeZone.IsAmbiguousTime(local)
            ? DisplayTimeZone.GetAmbiguousTimeOffsets(local).Max()
            : DisplayTimeZone.GetUtcOffset(local);
        value = new DateTimeOffset(local, offset);
        return true;
    }

    private string FormatLocal(DateTimeOffset value) =>
        TimeZoneInfo.ConvertTime(value, DisplayTimeZone)
            .ToString(DisplayFormat, CultureInfo.InvariantCulture);

    private double ToSliderValue(DateTimeOffset value)
    {
        var minutes = (value.ToUniversalTime() - _availableStartUtc).TotalMinutes;
        return Math.Clamp(minutes, SliderMinimum, SliderMaximum);
    }

    private DateTimeOffset FromSliderValue(double value)
    {
        var utc = value >= SliderMaximum
            ? _availableEndUtc
            : _availableStartUtc.AddMinutes(value);
        return TimeZoneInfo.ConvertTime(utc, DisplayTimeZone);
    }

    private static double ChooseSliderStep(double totalMinutes) =>
        totalMinutes switch
        {
            <= 3 * 24 * 60 => 30,
            <= 60 * 24 * 60 => 60,
            _ => 24 * 60
        };

    private static void EnsureFinite(double value, string parameterName)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(parameterName);
        }
    }
}
