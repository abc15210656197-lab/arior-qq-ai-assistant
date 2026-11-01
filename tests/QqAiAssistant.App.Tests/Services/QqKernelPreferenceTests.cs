using System.Text;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.Services;

public sealed class QqKernelPreferenceTests
{
    [Theory]
    [InlineData("""{"schema":"qq-ai-kernel/v1","kernel":"snowluma"}""", QqKernel.SnowLuma)]
    [InlineData("""{"schema":"qq-ai-kernel/v1","kernel":"napcat"}""", QqKernel.NapCat)]
    public void ParsesOnlyTheTwoKnownKernels(string json, QqKernel expected) =>
        Assert.Equal(expected, QqKernelPreference.Parse(Encoding.UTF8.GetBytes(json)));

    [Theory]
    [InlineData("""{"schema":"qq-ai-kernel/v1","kernel":"other"}""")]
    [InlineData("""{"schema":"qq-ai-kernel/v2","kernel":"napcat"}""")]
    [InlineData("""{"schema":"qq-ai-kernel/v1","kernel":"napcat","extra":true}""")]
    [InlineData("""[]""")]
    public void RejectsUnknownShapes(string json) =>
        Assert.ThrowsAny<Exception>(() => QqKernelPreference.Parse(Encoding.UTF8.GetBytes(json)));

    [Fact]
    public void SelectorSavesTheChoiceAndSaysWhenItApplies()
    {
        using var viewModel = new MainWindowViewModel(new LocalMessageQueryService(new InMemoryMessageCatalog()), [],
            new TimeRangeViewModel(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow, TimeZoneInfo.Utc, allowSampleFallback: false));
        var saved = new List<QqKernel>();
        viewModel.ConfigureQqKernelPreference(saved.Add);
        var other = QqLoginSessions.Current == QqKernel.SnowLuma ? MainWindowViewModel.NapCatKernelLabel : MainWindowViewModel.SnowLumaKernelLabel;

        viewModel.SelectedQqKernel = other;

        Assert.Equal(other, viewModel.SelectedQqKernel);
        Assert.Single(saved);
        Assert.Contains("重启助手后", viewModel.QqKernelStatus, StringComparison.Ordinal);
    }

    [Fact]
    public void FailedSaveKeepsTheRunningKernel()
    {
        using var viewModel = new MainWindowViewModel(new LocalMessageQueryService(new InMemoryMessageCatalog()), [],
            new TimeRangeViewModel(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow, TimeZoneInfo.Utc, allowSampleFallback: false));
        viewModel.ConfigureQqKernelPreference(_ => throw new IOException("synthetic"));
        var before = viewModel.SelectedQqKernel;

        viewModel.SelectedQqKernel = before == MainWindowViewModel.SnowLumaKernelLabel
            ? MainWindowViewModel.NapCatKernelLabel : MainWindowViewModel.SnowLumaKernelLabel;

        Assert.Equal(before, viewModel.SelectedQqKernel);
        Assert.Contains("未能保存", viewModel.QqKernelStatus, StringComparison.Ordinal);
    }
}
