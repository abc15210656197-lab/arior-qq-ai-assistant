using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Navigation;
using System.Windows.Threading;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.Services.Weather;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicWeatherCard : UserControl
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(2);
    private readonly Func<CancellationToken, Task<AcademicWeatherReading>> _readWeather;
    private readonly DispatcherTimer _refreshTimer = new(DispatcherPriority.Background);
    private DateTimeOffset _refreshAfterUtc;
    private AcademicWeatherReading? _reading;
    private CancellationTokenSource? _request;
    private bool _failed;

    public AcademicWeatherCard() : this(AcademicWeatherService.Shared.GetCurrentAsync) { }

    internal AcademicWeatherCard(Func<CancellationToken, Task<AcademicWeatherReading>> readWeather)
    {
        _readWeather = readWeather;
        InitializeComponent();
        _refreshTimer.Tick += (_, _) => ScheduleRefresh();
        Loaded += (_, _) => UpdateActivity();
        Unloaded += (_, _) => Pause();
        IsVisibleChanged += (_, _) => UpdateActivity();
        ShowReading();
    }

    private void UpdateActivity()
    {
        if (IsLoaded && IsVisible) ScheduleRefresh();
        else Pause();
    }

    private void Pause()
    {
        _refreshTimer.Stop();
        var pending = _request;
        _request = null;
        pending?.Cancel();
    }

    private void ScheduleRefresh()
    {
        _refreshTimer.Stop();
        if (!IsLoaded || !IsVisible || _request is not null) return;
        ShowReading();
        var remaining = _refreshAfterUtc - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            _ = RefreshAsync();
            return;
        }
        _refreshTimer.Interval = remaining;
        _refreshTimer.Start();
    }

    private async Task RefreshAsync()
    {
        using var request = new CancellationTokenSource();
        _request = request;
        try
        {
            var reading = await _readWeather(request.Token);
            if (_request != request) return;
            _reading = reading;
            _failed = false;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or JsonException or
            TimeoutException or OperationCanceledException)
        {
            if (_request != request) return;
            _failed = true;
        }
        finally
        {
            if (_request == request)
            {
                _request = null;
                _refreshAfterUtc = DateTimeOffset.UtcNow + (_failed ? RetryInterval : RefreshInterval);
                ScheduleRefresh();
            }
        }
    }

    private void ShowReading()
    {
        WeatherRetryText.Visibility = _failed ? Visibility.Visible : Visibility.Collapsed;
        var isWttr = _reading?.Source == AcademicWeatherSource.Wttr;
        var providerUri = isWttr ? "https://wttr.in/32.06,118.79" : "https://open-meteo.com/en/license";
        WeatherAttribution.NavigateUri = new Uri(providerUri);
        WeatherProviderName.Text = isWttr ? "wttr.in" : "Open-Meteo";
        WeatherAttribution.ToolTip = isWttr ? "天气数据由 wttr.in 提供，已转换为中文天气描述。" :
            "天气数据由 Open-Meteo 提供（CC BY 4.0），已转换为中文天气描述。";
        if (_reading is not { } reading)
        {
            ConditionText.Text = _failed ? "暂时无法获取" : "正在获取天气";
            WeatherStatusText.Text = _failed ? "稍后自动重试" : string.Empty;
            WeatherIcon.Data = WeatherGeometry(AcademicWeatherKind.Unknown, true);
            return;
        }

        ConditionText.Text = reading.Description;
        TemperatureText.Text = Degrees(reading.Temperature);
        FeelsLikeText.Text = "体感 " + Degrees(reading.FeelsLikeTemperature);
        WeatherIcon.Data = WeatherGeometry(reading.Kind, reading.IsDay);
        var measuredBeijing = BeijingTime.Of(reading.MeasuredAtUtc);
        var todayBeijing = BeijingTime.Of(DateTimeOffset.UtcNow).Date;
        var time = measuredBeijing.Date == todayBeijing
            ? measuredBeijing.ToString("HH:mm", CultureInfo.InvariantCulture)
            : measuredBeijing.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
        if (DateTimeOffset.UtcNow - reading.MeasuredAtUtc >= RefreshInterval * 3)
            WeatherStatusText.Text = "上次数据 " + time;
        else
            WeatherStatusText.Text = _failed ? time + " · 待更新" : time + " 更新";
    }

    private void RetryWeather_OnClick(object sender, RoutedEventArgs e)
    {
        if (_request is not null) return;
        _failed = false;
        _refreshAfterUtc = default;
        ScheduleRefresh();
    }

    private static string Degrees(double celsius) =>
        Math.Round(celsius, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture) + "°";

    private static Geometry WeatherGeometry(AcademicWeatherKind kind, bool daylight) => Geometry.Parse(kind switch
    {
        AcademicWeatherKind.Clear when daylight => "M12 7 A5 5 0 0 1 12 17 A5 5 0 0 1 12 7 M12 2 V4 M12 20 V22 M2 12 H4 M20 12 H22 M5 5 L6.5 6.5 M17.5 17.5 L19 19 M19 5 L17.5 6.5 M6.5 17.5 L5 19",
        AcademicWeatherKind.Clear => "M20 14 A8 8 0 0 1 10 4 A8.5 8.5 0 1 0 20 14 Z",
        AcademicWeatherKind.PartlyCloudy => "M15 8 A4 4 0 0 1 20 13 M18 4 V5 M22 7 L21 8 M11 7 L12 8 M5 19 C1 19 1 13 5 13 C6 9 13 9 14 14 C19 13 20 19 16 19 Z",
        AcademicWeatherKind.Fog => "M3 9 H17 M7 13 H21 M3 17 H17",
        AcademicWeatherKind.Rain => "M5 15 C1 15 1 9 5 9 C7 4 14 4 16 9 C22 8 24 15 18 15 Z M8 18 L7 21 M13 18 L12 21 M18 18 L17 21",
        AcademicWeatherKind.Snow => "M5 14 C1 14 1 8 5 8 C7 4 14 4 16 8 C22 7 24 14 18 14 Z M8 18 V20 M7 19 H9 M13 19 V21 M12 20 H14 M18 17 V19 M17 18 H19",
        AcademicWeatherKind.Thunderstorm => "M6 14 C1 14 2 8 6 8 C8 3 15 4 17 8 C22 8 23 14 19 14 M13 11 L9 17 H13 L11 22 L16 15 H12 Z",
        AcademicWeatherKind.Cloudy => "M6 17 C1 17 1 10 6 10 C8 5 15 5 17 10 C23 10 23 17 18 17 Z",
        _ => "M12 4 A8 8 0 0 1 12 20 A8 8 0 0 1 12 4 M8 12 H16"
    });

    private void WeatherAttribution_OnRequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        e.Handled = true;
        try { Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { }
    }
}
