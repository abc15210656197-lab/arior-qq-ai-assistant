using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace QqAiAssistant.App.Services.Weather;

internal enum AcademicWeatherKind { Clear, PartlyCloudy, Cloudy, Fog, Rain, Snow, Thunderstorm, Unknown }
internal enum AcademicWeatherSource { OpenMeteo, Wttr }

internal sealed record AcademicWeatherReading(double Temperature, double FeelsLikeTemperature, string Description,
    AcademicWeatherKind Kind, bool IsDay, DateTimeOffset MeasuredAtUtc)
{
    public AcademicWeatherSource Source { get; init; }
}

internal sealed class AcademicWeatherService(HttpClient client)
{
    private static readonly Uri OpenMeteoEndpoint = new("https://api.open-meteo.com/v1/forecast?latitude=32.06&longitude=118.79" +
        "&current=temperature_2m,apparent_temperature,weather_code,is_day&timeformat=unixtime&timezone=GMT" +
        "&temperature_unit=celsius&forecast_days=1");
    private static readonly Uri WttrEndpoint = new("https://wttr.in/32.06,118.79?format=j1");
    private const int PrimaryResponseBytes = 16 * 1024;
    private const int AlternateResponseBytes = 128 * 1024;
    private const string ClockFormat = "hh:mm tt";
    private static readonly TimeSpan NanjingOffset = TimeSpan.FromHours(8);
    private int _preferredSource;

    internal static AcademicWeatherService Shared { get; } = new(new HttpClient(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    }));

    internal async Task<AcademicWeatherReading> GetCurrentAsync(CancellationToken cancellationToken = default)
    {
        var first = (AcademicWeatherSource)Volatile.Read(ref _preferredSource);
        var second = first == AcademicWeatherSource.OpenMeteo ? AcademicWeatherSource.Wttr : AcademicWeatherSource.OpenMeteo;
        AcademicWeatherReading reading;
        try { reading = await ReadAsync(first, cancellationToken).ConfigureAwait(false); }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or JsonException or TimeoutException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            reading = await ReadAsync(second, cancellationToken).ConfigureAwait(false);
        }
        cancellationToken.ThrowIfCancellationRequested();
        Volatile.Write(ref _preferredSource, (int)reading.Source);
        return reading;
    }

    private async Task<AcademicWeatherReading> ReadAsync(AcademicWeatherSource source, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var openMeteo = source == AcademicWeatherSource.OpenMeteo;
        deadline.CancelAfter(TimeSpan.FromSeconds(openMeteo ? 4 : 8));
        var token = deadline.Token;
        try
        {
            using var response = await client.GetAsync(openMeteo ? OpenMeteoEndpoint : WttrEndpoint,
                HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await response.Content.LoadIntoBufferAsync(openMeteo ? PrimaryResponseBytes : AlternateResponseBytes, token).ConfigureAwait(false);
            using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            if (!openMeteo)
            {
                var reply = await JsonSerializer.DeserializeAsync<WttrResponse>(stream, cancellationToken: token).ConfigureAwait(false);
                return ReadWttr(reply?.Data ?? reply, response.Headers.Date ?? now, now);
            }

            var forecast = await JsonSerializer.DeserializeAsync<WeatherResponse>(stream, cancellationToken: token).ConfigureAwait(false);
            if (forecast?.Current is not { Temperature: { } temperature, FeelsLike: { } feelsLike, Code: >= 0 and var code,
                    IsDay: 0 or 1, Time: > 0 and var seconds } current || seconds > now.AddMinutes(15).ToUnixTimeSeconds())
                throw InvalidReading();
            return Reading(temperature, feelsLike, Describe(code), current.IsDay == 1,
                DateTimeOffset.FromUnixTimeSeconds(seconds), now, source);
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("The current weather request timed out.", error);
        }
    }

    private static AcademicWeatherReading ReadWttr(WttrResponse? reply, DateTimeOffset responseTime, DateTimeOffset now)
    {
        if (reply?.Current is not
            [{ Temperature: { } temperature, FeelsLike: { } feelsLike, Code: >= 0 and var code } current, ..])
            throw InvalidReading();

        DateTimeOffset observed;
        if (DateTime.TryParseExact(current.LocalObserved, "yyyy-MM-dd hh:mm tt",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
        {
            var beijingNow = now.ToOffset(NanjingOffset).DateTime;
            if (local < beijingNow.AddHours(-6) || local > beijingNow.AddMinutes(15)) throw InvalidReading();
            observed = new DateTimeOffset(local, NanjingOffset).ToUniversalTime();
        }
        else
        {
            if (!TryClock(current.ObservedUtc, out var clock) || responseTime < now.AddHours(-6) || responseTime > now.AddMinutes(15))
                throw InvalidReading();
            observed = new DateTimeOffset(responseTime.UtcDateTime.Date + clock.ToTimeSpan(), TimeSpan.Zero);
            if (observed > responseTime.AddMinutes(15)) observed = observed.AddDays(-1);
        }

        var beijing = observed.ToOffset(NanjingOffset);
        var date = beijing.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var astronomy = reply?.Days?.FirstOrDefault(day => day?.Date == date)?.Astronomy?.FirstOrDefault();
        var daylight = !TryClock(astronomy?.Sunrise, out var sunrise) || !TryClock(astronomy?.Sunset, out var sunset) ||
            TimeOnly.FromDateTime(beijing.DateTime).IsBetween(sunrise, sunset);
        return Reading(temperature, feelsLike, DescribeWttr(code), daylight, observed, now, AcademicWeatherSource.Wttr);
    }

    private static bool TryClock(string? value, out TimeOnly time) =>
        TimeOnly.TryParseExact(value, ClockFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out time);

    private static AcademicWeatherReading Reading(double temperature, double feelsLike,
        (AcademicWeatherKind Kind, string Description) condition, bool daylight, DateTimeOffset observed,
        DateTimeOffset now, AcademicWeatherSource source)
    {
        if (temperature is < -100 or > 100 || !double.IsFinite(temperature) ||
            feelsLike is < -100 or > 100 || !double.IsFinite(feelsLike) ||
            observed > now.AddMinutes(15) || observed < now.AddHours(-6))
            throw InvalidReading();
        return new(temperature, feelsLike, condition.Description, condition.Kind, daylight, observed) { Source = source };
    }

    private static InvalidDataException InvalidReading() => new("The weather response does not contain a valid current reading.");

    private static (AcademicWeatherKind Kind, string Description) DescribeWttr(int code) => code switch
    {
        113 => (AcademicWeatherKind.Clear, "晴"),
        116 => (AcademicWeatherKind.PartlyCloudy, "多云"),
        119 or 122 => (AcademicWeatherKind.Cloudy, "阴"),
        143 or 248 or 260 => (AcademicWeatherKind.Fog, "有雾"),
        149 or 150 or 151 => (AcademicWeatherKind.Fog, "有霾"),
        182 or 185 or 281 or 284 or 311 or 314 or 317 or 320 or 350 or 362 or 365 or 374 or 377 => (AcademicWeatherKind.Rain, "雨夹雪或冻雨"),
        176 or 263 or 266 or 293 or 296 or 353 => (AcademicWeatherKind.Rain, "小雨"),
        299 or 302 or 356 => (AcademicWeatherKind.Rain, "中雨"),
        305 or 308 or 359 => (AcademicWeatherKind.Rain, "大雨"),
        179 or 227 or 230 or 323 or 326 or 329 or 332 or 335 or 338 or 368 or 371 => (AcademicWeatherKind.Snow, "有雪"),
        200 or 386 or 389 or 392 or 395 => (AcademicWeatherKind.Thunderstorm, "有雷雨"),
        _ => (AcademicWeatherKind.Unknown, "天气状况未知")
    };

    private static (AcademicWeatherKind Kind, string Description) Describe(int code) => code switch
    {
        0 => (AcademicWeatherKind.Clear, "晴"),
        1 or 2 => (AcademicWeatherKind.PartlyCloudy, "多云"),
        3 => (AcademicWeatherKind.Cloudy, "阴"),
        45 or 48 => (AcademicWeatherKind.Fog, "有雾"),
        51 or 53 or 55 => (AcademicWeatherKind.Rain, "毛毛雨"),
        56 or 57 or 66 or 67 => (AcademicWeatherKind.Rain, "冻雨"),
        61 or 80 => (AcademicWeatherKind.Rain, "小雨"),
        63 or 81 => (AcademicWeatherKind.Rain, "中雨"),
        65 or 82 => (AcademicWeatherKind.Rain, "大雨"),
        71 or 77 or 85 => (AcademicWeatherKind.Snow, "小雪"),
        73 => (AcademicWeatherKind.Snow, "中雪"),
        75 or 86 => (AcademicWeatherKind.Snow, "大雪"),
        95 => (AcademicWeatherKind.Thunderstorm, "雷阵雨"),
        96 or 99 => (AcademicWeatherKind.Thunderstorm, "雷雨伴冰雹"),
        _ => (AcademicWeatherKind.Unknown, "天气状况未知")
    };

    private sealed record WeatherResponse([property: JsonPropertyName("current")] CurrentWeather? Current);

    private sealed record CurrentWeather(
        [property: JsonPropertyName("temperature_2m")] double? Temperature,
        [property: JsonPropertyName("apparent_temperature")] double? FeelsLike,
        [property: JsonPropertyName("weather_code")] int? Code,
        [property: JsonPropertyName("is_day")] int? IsDay,
        [property: JsonPropertyName("time")] long? Time);

    private sealed record WttrResponse(
        [property: JsonPropertyName("data")] WttrResponse? Data,
        [property: JsonPropertyName("current_condition")] WttrCurrent?[]? Current,
        [property: JsonPropertyName("weather")] WttrDay?[]? Days);

    private sealed record WttrCurrent(
        [property: JsonPropertyName("temp_C"), JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] double? Temperature,
        [property: JsonPropertyName("FeelsLikeC"), JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] double? FeelsLike,
        [property: JsonPropertyName("weatherCode"), JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] int? Code,
        [property: JsonPropertyName("localObsDateTime")] string? LocalObserved,
        [property: JsonPropertyName("observation_time")] string? ObservedUtc);

    private sealed record WttrDay(
        [property: JsonPropertyName("date")] string? Date,
        [property: JsonPropertyName("astronomy")] WttrAstronomy?[]? Astronomy);

    private sealed record WttrAstronomy(
        [property: JsonPropertyName("sunrise")] string? Sunrise,
        [property: JsonPropertyName("sunset")] string? Sunset);
}
