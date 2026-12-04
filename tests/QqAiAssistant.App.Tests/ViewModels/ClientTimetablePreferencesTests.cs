using System.IO;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed class ClientTimetablePreferencesTests
{
    [Fact]
    public async Task ExitDrainPersistsTheLatestValueAndKeepsOtherChangedFields()
    {
        var directory = Path.Combine(@"D:\QQ-AI-Assistant\Temp\dev", $"client-preferences-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, "client-preferences.json");
        try
        {
            File.WriteAllText(file, """
                {"schema":"qq-ai-client-preferences/v1","autoReceive":true,"questionAfterMaterials":true}
                """);
            var preferences = ClientPreferences.LoadFromDirectory(directory);
            var firstName = preferences.SaveDisplayNameAsync("旧名字");
            var timetable = preferences.SaveShowTimetableAsync(false);
            var firstReception = preferences.SaveAutoReceiveAsync(false);
            var latestName = preferences.SaveDisplayNameAsync("新名字");
            var latestReception = preferences.SaveAutoReceiveAsync(true);
            var parallelism = preferences.SaveGroupMemoryParallelismAsync(5);
            Assert.Equal(5, preferences.GroupMemoryParallelism);

            await preferences.DrainSavesAsync();
            Assert.All(new[] { firstName, timetable, firstReception, latestName, latestReception, parallelism },
                save => Assert.True(save.IsCompletedSuccessfully));
            var reloaded = ClientPreferences.LoadFromDirectory(directory);
            Assert.Equal("新名字", reloaded.DisplayName);
            Assert.True(reloaded.AutoReceiveEnabled);
            Assert.False(reloaded.ShowTimetable);
            Assert.True(reloaded.QuestionAfterMaterials);
            Assert.Equal(5, reloaded.GroupMemoryParallelism);
        }
        finally
        {
            File.Delete(file);
            Directory.Delete(directory);
        }
    }

    [Fact]
    public void ExistingPreferencesShowTimetableWithoutChangingReceptionOrName()
    {
        var old = """{"schema":"qq-ai-client-preferences/v1","autoReceive":false}"""u8.ToArray();
        var named = """{"schema":"qq-ai-client-preferences/v1","autoReceive":true,"displayName":" 林同学 "}"""u8.ToArray();

        Assert.True(new ClientPreferences().ShowTimetable);
        Assert.Equal((false, "Brad", true), ClientPreferences.ParseState(old));
        Assert.Equal((true, "林同学", true), ClientPreferences.ParseState(named));
        Assert.Equal((true, "林同学"), ClientPreferences.Parse(named));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void TimetableVisibilityIsIndependentOfReceptionPreference(bool reception, bool showTimetable)
    {
        var bytes = Encoding.UTF8.GetBytes("{\"schema\":\"qq-ai-client-preferences/v1\",\"autoReceive\":" +
            reception.ToString().ToLowerInvariant() + ",\"displayName\":\"林同学\",\"showTimetable\":" +
            showTimetable.ToString().ToLowerInvariant() + "}");

        Assert.Equal((reception, "林同学", showTimetable), ClientPreferences.ParseState(bytes));
        Assert.Equal(reception, ClientPreferences.ParseAutoReceive(bytes));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("0")]
    [InlineData("\"false\"")]
    public void InvalidVisibilityCannotSilentlyChooseADisplayState(string invalid)
    {
        var bytes = Encoding.UTF8.GetBytes("{\"schema\":\"qq-ai-client-preferences/v1\",\"autoReceive\":false,\"showTimetable\":" + invalid + "}");
        Assert.Throws<InvalidDataException>(() => ClientPreferences.ParseState(bytes));
    }

    [Fact]
    public void LegacyQuestionReviewPreferencesAreIgnoredAndMaterialPreferencesStillLoad()
    {
        var old = """{"schema":"qq-ai-client-preferences/v1","autoReceive":false}"""u8.ToArray();
        Assert.Equal(new QuestionMaterialDefaults(), ClientPreferences.ParseQuestionDefaults(old));

        var partial = """{"schema":"qq-ai-client-preferences/v1","autoReceive":true,"questionDefaults":{"officialReview":false,"otherReview":"obsolete","otherFiles":true}}"""u8.ToArray();
        Assert.Equal(new QuestionMaterialDefaults(OtherFiles: true), ClientPreferences.ParseQuestionDefaults(partial));
        Assert.Equal((true, "Brad", true), ClientPreferences.ParseState(partial));

        var invalid = """{"schema":"qq-ai-client-preferences/v1","autoReceive":true,"questionDefaults":{"officialImages":"yes"}}"""u8.ToArray();
        Assert.Throws<InvalidDataException>(() => ClientPreferences.ParseQuestionDefaults(invalid));
    }

    [Fact]
    public void RewritingLegacyPreferencesDropsOnlyTheObsoleteQuestionReviewFields()
    {
        var directory = Path.Combine(@"D:\QQ-AI-Assistant\Temp\dev", $"client-preferences-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, "client-preferences.json");
        try
        {
            File.WriteAllText(file, """
                {"schema":"qq-ai-client-preferences/v1","autoReceive":true,"questionAfterMaterials":true,
                 "questionDefaults":{"officialReview":false,"otherReview":"obsolete","otherFiles":true}}
                """);
            var preferences = ClientPreferences.LoadFromDirectory(directory);
            Assert.True(preferences.AutoReceiveEnabled);
            Assert.True(preferences.QuestionAfterMaterials);
            Assert.True(preferences.QuestionDefaults.OtherFiles);
            preferences.SaveShowTimetable(false);

            using var saved = JsonDocument.Parse(File.ReadAllBytes(file));
            var material = saved.RootElement.GetProperty("questionDefaults");
            Assert.False(material.TryGetProperty("officialReview", out _));
            Assert.False(material.TryGetProperty("otherReview", out _));
            Assert.True(material.GetProperty("otherFiles").GetBoolean());
            Assert.True(saved.RootElement.GetProperty("questionAfterMaterials").GetBoolean());
            Assert.False(saved.RootElement.GetProperty("showTimetable").GetBoolean());
        }
        finally
        {
            File.Delete(file);
            Directory.Delete(directory);
        }
    }

    [Fact]
    public void LoadingAndSavingKeepSupportedFieldsAndIgnoreUnknownFields()
    {
        WithPreferenceFile("""
            {"schema":"qq-ai-client-preferences/v1","autoReceive":true,"displayName":" 林同学 ",
             "showTimetable":false,"questionDefaults":{"officialFiles":false,"otherFiles":true,"future":{"a":1,"a":2}},
             "questionAfterMaterials":true,"groupMemoryParallelism":0,"globalAiProvider":"qwen","qqRequestIntensity":"5",
             "preferredCodexModel":" gpt-6.1-terra ","lastTimeRange":{"mode":"unknown"},"publicWebEnabled":false,
             "futurePreference":{"details":27}}
            """, (preferences, file) =>
        {
            Assert.True(preferences.AutoReceiveEnabled);
            Assert.Equal("林同学", preferences.DisplayName);
            Assert.False(preferences.ShowTimetable);
            Assert.False(preferences.QuestionDefaults.OfficialFiles);
            Assert.True(preferences.QuestionDefaults.OtherFiles);
            Assert.True(preferences.QuestionAfterMaterials);
            Assert.Equal(ClientPreferences.DefaultGroupMemoryParallelism, preferences.GroupMemoryParallelism);
            Assert.Equal(MainWindowViewModel.QwenProvider, preferences.GlobalAiProvider);
            Assert.Equal(new ClientPreferences().QqRequestIntensity, preferences.QqRequestIntensity);
            Assert.Equal("gpt-6.1-terra", preferences.PreferredCodexModel);
            Assert.Null(preferences.LastTimeRange);
            Assert.False(preferences.PublicWebEnabled);

            preferences.SaveShowTimetable(true);

            using var saved = JsonDocument.Parse(File.ReadAllBytes(file));
            Assert.True(saved.RootElement.GetProperty("showTimetable").GetBoolean());
            Assert.False(saved.RootElement.TryGetProperty("futurePreference", out _));
            Assert.False(saved.RootElement.GetProperty("questionDefaults").TryGetProperty("future", out _));
            var reloaded = ClientPreferences.LoadFromDirectory(Path.GetDirectoryName(file)!);
            Assert.Equal(preferences.QuestionDefaults, reloaded.QuestionDefaults);
            Assert.Equal(preferences.PreferredCodexModel, reloaded.PreferredCodexModel);
            Assert.Equal(preferences.PublicWebEnabled, reloaded.PublicWebEnabled);
            Assert.Equal(preferences.GlobalAiProvider, reloaded.GlobalAiProvider);
        });
    }

    [Fact]
    public void InvalidMaterialPreferenceDisablesReceptionButKeepsEarlierCoreFields()
    {
        WithPreferenceFile("""
            {"schema":"qq-ai-client-preferences/v1","autoReceive":true,"displayName":"已读取","showTimetable":false,
             "questionDefaults":{"officialImages":"yes"},"questionAfterMaterials":true,"globalAiProvider":"qwen"}
            """, (preferences, _) =>
        {
            Assert.False(preferences.AutoReceiveEnabled);
            Assert.Equal("已读取", preferences.DisplayName);
            Assert.False(preferences.ShowTimetable);
            Assert.Equal(new QuestionMaterialDefaults(), preferences.QuestionDefaults);
            Assert.False(preferences.QuestionAfterMaterials);
            Assert.Equal(MainWindowViewModel.CodexProvider, preferences.GlobalAiProvider);
        });
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("""{"schema":"unknown","autoReceive":true,"displayName":"ignored","showTimetable":false}""")]
    [InlineData("""{"schema":"qq-ai-client-preferences/v1","autoReceive":"true","displayName":"ignored","showTimetable":false}""")]
    [InlineData("""{"schema":"qq-ai-client-preferences/v1","autoReceive":true,"displayName":"ignored","showTimetable":0}""")]
    [InlineData("""{"schema":"qq-ai-client-preferences/v1","autoReceive":true,"displayName":"ignored","showTimetable":false,"future":1,"future":2}""")]
    public void InvalidCorePreferencesUseDefaultsAndDisableReception(string json)
    {
        WithPreferenceFile(json, (preferences, _) =>
        {
            Assert.False(preferences.AutoReceiveEnabled);
            Assert.Equal(ClientPreferences.DefaultDisplayName, preferences.DisplayName);
            Assert.True(preferences.ShowTimetable);
            Assert.Equal(new QuestionMaterialDefaults(), preferences.QuestionDefaults);
        });
    }

    private static void WithPreferenceFile(string json, Action<ClientPreferences, string> check)
    {
        var directory = Path.Combine(@"D:\QQ-AI-Assistant\Temp\dev", $"client-preferences-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, "client-preferences.json");
        try
        {
            File.WriteAllText(file, json);
            check(ClientPreferences.LoadFromDirectory(directory), file);
        }
        finally
        {
            File.Delete(file);
            Directory.Delete(directory);
        }
    }

    [Fact]
    public void DuplicateVisibilityIsRejected()
    {
        var bytes = """{"schema":"qq-ai-client-preferences/v1","autoReceive":false,"showTimetable":false,"showTimetable":true}"""u8.ToArray();
        Assert.Throws<InvalidDataException>(() => ClientPreferences.ParseState(bytes));
    }

    [Theory]
    [InlineData("{}", 3)]
    [InlineData("{\"groupMemoryParallelism\":1}", 1)]
    [InlineData("{\"groupMemoryParallelism\":6}", 6)]
    [InlineData("{\"groupMemoryParallelism\":0}", 3)]
    [InlineData("{\"groupMemoryParallelism\":7}", 3)]
    public void GroupMemoryParallelismRestoresValidValuesAndDefaultsForOlderFiles(string json, int expected)
    {
        Assert.Equal(expected, ClientPreferences.ParseGroupMemoryParallelism(Encoding.UTF8.GetBytes(json)));
    }

    [Theory]
    [InlineData("{}", MainWindowViewModel.CodexProvider)]
    [InlineData("{\"globalAiProvider\":\"codex\"}", MainWindowViewModel.CodexProvider)]
    [InlineData("{\"globalAiProvider\":\"qwen\"}", MainWindowViewModel.QwenProvider)]
    [InlineData("{\"globalAiProvider\":\"unknown\"}", MainWindowViewModel.CodexProvider)]
    [InlineData("{\"globalAiProvider\":false}", MainWindowViewModel.CodexProvider)]
    public void GlobalAiProviderRestoresSavedSelectionAndDefaultsForOlderFiles(string json, string expected)
    {
        Assert.Equal(expected, ClientPreferences.ParseGlobalAiProvider(Encoding.UTF8.GetBytes(json)));
    }

    [Theory]
    [InlineData("{}", 3)]
    [InlineData("{\"qqRequestIntensity\":1}", 1)]
    [InlineData("{\"qqRequestIntensity\":5}", 5)]
    [InlineData("{\"qqRequestIntensity\":6}", 6)]
    [InlineData("{\"qqRequestIntensity\":0}", 3)]
    [InlineData("{\"qqRequestIntensity\":7}", 3)]
    [InlineData("{\"qqRequestIntensity\":\"fast\"}", 3)]
    public void QqRequestIntensityRestoresValidValuesAndDefaultsForOlderFiles(string json, int expected)
    {
        Assert.Equal(expected, ClientPreferences.ParseQqRequestIntensity(Encoding.UTF8.GetBytes(json)));
    }
}
