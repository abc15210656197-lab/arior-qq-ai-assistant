using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static QqAiAssistant.App.Tests.Services.LocalPromptBaseline;

namespace QqAiAssistant.App.Tests.Services;

public sealed class LocalPromptBaselineTests
{
    private static Input Fixture()
    {
        var at = new DateTimeOffset(2031, 5, 1, 10, 0, 0, TimeSpan.FromHours(8));
        Message First(string id, string group, int delay) => new(id, "time", "family", group, "official", at.AddMinutes(delay),
            "示例班级", "老师", "20012", "本周六下午三点在教室开班会。", [], null, ["text"]);
        return new(1, new(10, 60, 20, 1440, "offline", "medium"), new("示例学院", "男"),
            [First("a", "10101", 0), First("b", "10102", 2), First("c", "10103", 5) with { Channel = "community" },
             First("d", "10103", 1450) with { Channel = "community", Text = "时间改为下午四点。" }], []);
    }

    [Fact]
    public async Task Offline_capture_is_repeated_with_no_scores_and_no_visible_future()
    {
        var input = Fixture();
        var first = Plan(input);
        Assert.Equal(3, first.Length);
        Assert.Equal(2, first[0].Anchors.Length);
        Assert.Empty(first[1].Transcript);
        var report = await ExecuteAsync(JsonSerializer.SerializeToUtf8Bytes(input, Json));
        Assert.Single(report.Runs.Select(run => run.Fingerprint).Distinct());
        Assert.Equal(3, report.Runs.Length);
        Assert.Equal(0, report.ModelCalls);
        Assert.Equal(0, report.Scored);
        var before = await CaptureAsync(input, first[1]);
        input.Messages[3] = input.Messages[3] with { Text = "后来的内容不得进入先前的请求。" };
        Assert.Equal(before.Request, (await CaptureAsync(input, Plan(input)[1])).Request);
        var records = JsonSerializer.Serialize(report);
        Assert.DoesNotContain("示例", records);
        Assert.DoesNotContain("教室", records);
        Assert.DoesNotContain("示例班级", records);
    }

    [Fact]
    public async Task Reject_bad_receipts_channels_and_images_before_scoring()
    {
        var input = Fixture();
        Assert.Throws<InvalidDataException>(() => Plan(input with { Messages = [input.Messages[0], input.Messages[0]] }));
        Assert.Throws<InvalidDataException>(() => Plan(input with { Messages = [input.Messages[0] with { Channel = "unknown" }] }));
        var bad = input.Messages[0] with { Pictures = ["wrong"] };
        var altered = input with { Messages = [bad], Material = new() { ["wrong"] = "eA==" } };
        await Assert.ThrowsAsync<InvalidDataException>(() => CaptureAsync(altered, Plan(altered).Single()));
        var first = Plan(input)[0];
        await Assert.ThrowsAsync<InvalidDataException>(() => CaptureAsync(input, first with { At = DateTimeOffset.MinValue }));
    }

    [Fact]
    public async Task A_merged_checkpoint_has_its_own_future_free_diagnostic()
    {
        var input = Fixture();
        var probes = await PrefixesAsync(input, Plan(input));
        var only = Assert.Single(probes);
        Assert.Equal("a", only.Through);
        var first = Assert.Single(only.Requests);
        Assert.Equal("a", Assert.Single(first.Receipts));
        Assert.Equal(0, first.Context);
        input.Messages[1] = input.Messages[1] with { Text = "更晚的补充信息" };
        var changed = await PrefixesAsync(input, Plan(input));
        Assert.Equal(first.Request, Assert.Single(Assert.Single(changed).Requests).Request);
    }

    [OfflineInput]
    public async Task Replay_only_the_isolated_bundle()
    {
        static string PathOnD(string key)
        {
            var path = Environment.GetEnvironmentVariable(key);
            if (path is null || !Path.IsPathFullyQualified(path) ||
                !Path.GetFullPath(path).StartsWith(@"D:\", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Paths must be absolute on D.");
            return path;
        }
        var local = PathOnD("ARIOR_BASELINE_INPUTS");
        var output = PathOnD("ARIOR_BASELINE_REPORT");
        if (Path.GetFileName(local) != "inputs.local" || !output.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Wrong path.");
        var bytes = ProtectedData.Unprotect(File.ReadAllBytes(local), Encoding.UTF8.GetBytes("Arior.Baseline.Input.v2"),
            DataProtectionScope.CurrentUser);
        try
        {
            var run = await ExecuteAsync(bytes);
            Assert.Equal(3, run.Runs.Length);
            Assert.Equal(0, run.ModelCalls);
            var report = JsonSerializer.SerializeToUtf8Bytes(run, Json);
            if (!File.Exists(output))
            {
                using var stream = new FileStream(output, FileMode.CreateNew);
                stream.Write(report);
            }
            Assert.True(report.SequenceEqual(File.ReadAllBytes(output)));
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}

public sealed class OfflineInputAttribute : FactAttribute
{
    public OfflineInputAttribute()
    {
        if (Environment.GetEnvironmentVariable("ARIOR_BASELINE_INPUTS") is null &&
            Environment.GetEnvironmentVariable("ARIOR_BASELINE_REPORT") is null)
            Skip = "No local bundle requested.";
    }
}
