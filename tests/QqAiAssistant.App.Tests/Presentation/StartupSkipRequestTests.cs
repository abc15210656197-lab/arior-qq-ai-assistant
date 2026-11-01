using QqAiAssistant.App.Presentation;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class StartupSkipRequestTests
{
    [Fact]
    public void SkipRecordsIntentWithoutCancellingMandatoryLocalLifetime()
    {
        using var local = new CancellationTokenSource();
        using var skip = new StartupSkipRequest();
        using var online = CancellationTokenSource.CreateLinkedTokenSource(local.Token, skip.OnlineCancellation);
        Assert.False(skip.IsRequested);
        Assert.True(skip.Request());
        Assert.True(skip.IsRequested);
        Assert.True(online.IsCancellationRequested);
        Assert.False(local.IsCancellationRequested);
        Assert.False(skip.Request());
    }

    [Fact]
    public void SkipChosenBeforeLocalPreparationStillCancelsLaterOnlineWork()
    {
        using var skip = new StartupSkipRequest();
        skip.Request();
        using var online = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None, skip.OnlineCancellation);
        Assert.True(online.IsCancellationRequested);
    }
}
