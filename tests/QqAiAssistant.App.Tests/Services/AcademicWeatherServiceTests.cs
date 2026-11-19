using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services.Weather;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicWeatherServiceTests
{
    [Theory]
    [InlineData(0, "晴", 0)]
    [InlineData(61, "小雨", 1)]
    [InlineData(99, "雷雨伴冰雹", 1)]
    [InlineData(120, "天气状况未知", 0)]
    public async Task ReadsCurrentNanjingWeatherWithoutPersonalInputs(int code, string description, int day)
    {
        var seconds = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds();
        using var client = new HttpClient(new WeatherHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var uri = Assert.IsType<Uri>(request.RequestUri);
            Assert.Equal("https", uri.Scheme);
            Assert.Equal("api.open-meteo.com", uri.Host);
            Assert.Contains("latitude=32.06&longitude=118.79", uri.Query);
            Assert.Contains("timeformat=unixtime", uri.Query);
            Assert.Null(request.Headers.Authorization);
            Assert.Null(request.Content);
            return Task.FromResult(Response(ReadingPayload(seconds, code, day)));
        }));

        var weather = await new AcademicWeatherService(client).GetCurrentAsync();

        Assert.Equal(12.5, weather.Temperature);
        Assert.Equal(10.5, weather.FeelsLikeTemperature);
        Assert.Equal(description, weather.Description);
        Assert.Equal(day == 1, weather.IsDay);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(seconds), weather.MeasuredAtUtc);
        Assert.Equal(AcademicWeatherSource.OpenMeteo, weather.Source);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FallsBackToTheReachableProviderAndPrefersItOnTheNextRefresh(bool malformedPrimary)
    {
        var calls = new List<string>();
        var now = DateTimeOffset.UtcNow.AddMinutes(-5);
        using var client = new HttpClient(new WeatherHandler((request, _) =>
        {
            var uri = Assert.IsType<Uri>(request.RequestUri);
            calls.Add(uri.Host);
            if (uri.Host == "api.open-meteo.com")
                return Task.FromResult(malformedPrimary ? Response("{}") : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            Assert.Equal("https://wttr.in/32.06,118.79?format=j1", uri.AbsoluteUri);
            Assert.Null(request.Headers.Authorization);
            Assert.Null(request.Content);
            var response = Response(WttrPayload(now, includeLocalTimestamp: false));
            response.Headers.Date = now.AddMinutes(5);
            return Task.FromResult(response);
        }));
        var service = new AcademicWeatherService(client);

        var weather = await service.GetCurrentAsync();
        await service.GetCurrentAsync();

        Assert.Equal(new[] { "api.open-meteo.com", "wttr.in", "wttr.in" }, calls);
        Assert.Equal(AcademicWeatherSource.Wttr, weather.Source);
        Assert.Equal(16, weather.Temperature);
        Assert.Equal(14, weather.FeelsLikeTemperature);
        Assert.Equal("有霾", weather.Description);
        Assert.Equal(now.ToUnixTimeSeconds() / 60, weather.MeasuredAtUtc.ToUnixTimeSeconds() / 60);
    }

    [Fact]
    public async Task RejectsStaleBackupWeatherInsteadOfPresentingItAsCurrent()
    {
        var old = DateTimeOffset.UtcNow.AddHours(-8);
        using var client = new HttpClient(new WeatherHandler((request, _) =>
            Task.FromResult(request.RequestUri!.Host == "wttr.in"
                ? Response(WttrPayload(old, includeLocalTimestamp: true)) : Response("{}"))));

        await Assert.ThrowsAsync<InvalidDataException>(() => new AcademicWeatherService(client).GetCurrentAsync());
    }

    [Theory]
    [InlineData("{}", 0)]
    [InlineData("{\"current\":{\"temperature_2m\":12,\"weather_code\":0,\"is_day\":1,\"time\":1}}", 0)]
    [InlineData(null, 16)]
    public async Task RejectsWeatherMissingFieldsOrDatedTooFarInTheFuture(string? payload, int minutesAhead)
    {
        var future = DateTimeOffset.UtcNow.AddMinutes(minutesAhead).ToUnixTimeSeconds();
        using var client = new HttpClient(new WeatherHandler((_, _) =>
            Task.FromResult(Response(payload ?? ReadingPayload(future, 0, 1)))));

        await Assert.ThrowsAsync<InvalidDataException>(() => new AcademicWeatherService(client).GetCurrentAsync());
    }

    [Fact]
    public async Task CancellationReachesNetworkWait()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new HttpClient(new WeatherHandler(async (request, token) =>
        {
            Assert.Equal("api.open-meteo.com", request.RequestUri!.Host);
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Response("{}");
        }));
        using var cancellation = new CancellationTokenSource();
        var request = new AcademicWeatherService(client).GetCurrentAsync(cancellation.Token);
        await started.Task;

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
    }

    private static HttpResponseMessage Response(string payload) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(payload, Encoding.UTF8, "application/json")
    };

    private static string ReadingPayload(long seconds, int code, int day) => JsonSerializer.Serialize(new
    {
        current = new
        {
            temperature_2m = 12.5,
            apparent_temperature = 10.5,
            weather_code = code,
            is_day = day,
            time = seconds
        }
    });

    private static string WttrPayload(DateTimeOffset observed, bool includeLocalTimestamp)
    {
        var local = observed.ToOffset(TimeSpan.FromHours(8));
        return JsonSerializer.Serialize(new
        {
            current_condition = new[]
            {
                new
                {
                    temp_C = "16", FeelsLikeC = "14", weatherCode = "149",
                    localObsDateTime = includeLocalTimestamp ? local.ToString("yyyy-MM-dd hh:mm tt", CultureInfo.InvariantCulture) : null,
                    observation_time = observed.UtcDateTime.ToString("hh:mm tt", CultureInfo.InvariantCulture)
                }
            },
            weather = new[]
            {
                new
                {
                    date = local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    astronomy = new[] { new { sunrise = "06:33 AM", sunset = "05:05 PM" } }
                }
            }
        });
    }

    private sealed class WeatherHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> onSend)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            onSend(request, cancellationToken);
    }
}
