using System.Globalization;

namespace QqAiAssistant.App.ViewModels;

public sealed class TimeRangeViewModel : ObservableObject
{
    private const string DisplayFormat = "yyyy-MM-dd HH:mm";

    private readonly DateTimeOffset _availableStartUtc;
    private readonly DateTimeOffset _availableEndUtc;
    private DateTimeOffset _startLocalInclusive;
    private DateTimeOffset _endLocalExclusive;
    private string _startLocalText;
    private string _endLocalText;

    public TimeRangeViewModel(
        DateTimeOffset availableStart,
        DateTimeOffset availableEnd,
        TimeZoneInfo? displayTimeZone = null)
        : this(
            availableStart,
            availableEnd,
            availableStart,
            availableEnd,
            displayTimeZone)
    {
    }

    public TimeRangeViewModel(
        DateTimeOffset availableStart,
        DateTimeOffset availableEnd,
        DateTimeOffset startInclusive,
        DateTimeOffset endExclusive,
        TimeZoneInfo? displayTimeZone = null)
    {
        DisplayTimeZone = displayTimeZone ?? TimeZoneInfo.Local;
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
    }

    public event EventHandler? RangeChanged;

    public TimeZoneInfo DisplayTimeZone { get; }

    public string DisplayTimeZoneName => DisplayTimeZone.DisplayName;

    public DateTimeOffset AvailableStartLocal =>
        TimeZoneInfo.ConvertTime(_availableStartUtc, DisplayTimeZone);

    public DateTimeOffset AvailableEndLocal =>
        TimeZoneInfo.ConvertTime(_availableEndUtc, DisplayTimeZone);

    public DateTimeOffset StartLocalInclusive
    {
        get => _startLocalInclusive;
        set => SetRangeCore(
            value,
            _endLocalExclusive,
            synchronizeStartText: true,
            synchronizeEndText: false);
    }

    public DateTimeOffset EndLocalExclusive
    {
        get => _endLocalExclusive;
        set => SetRangeCore(
            _startLocalInclusive,
            value,
            synchronizeStartText: false,
            synchronizeEndText: true);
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
        DateTimeOffset endExclusive) =>
        SetRangeCore(
            startInclusive,
            endExclusive,
            synchronizeStartText: true,
            synchronizeEndText: true);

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
