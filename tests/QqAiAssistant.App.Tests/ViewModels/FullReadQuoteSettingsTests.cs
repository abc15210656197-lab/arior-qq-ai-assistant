using System.Runtime.ExceptionServices;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Threading;
using System.Xml.Linq;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Tests.Presentation;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.ViewModels;

[Collection(WpfLayoutCollection.Name)]
public sealed class FullReadQuoteSettingsTests
{
    [Fact]
    public void SettingsSelectorUpdatesOpenChatsAndPersistsBothChoices()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { CheckSelectorRoundTrip(); }
            catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void FailedSaveRetainsTheEffectiveSetting()
    {
        var setting = new FullReadQuoteSetting(false, _ => throw new IOException());

        setting.SelectedIndex = 1;

        Assert.Equal(0, setting.SelectedIndex);
        Assert.NotEmpty(setting.SaveError);
    }

    private static void CheckSelectorRoundTrip()
    {
        var directory = Path.Combine(@"D:\QQ-AI-Assistant\Temp\dev", $"full-read-quote-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, "client-preferences.json");
        try
        {
            Assert.False(ClientPreferences.LoadFromDirectory(directory).StopOnDuplicateFullReadQuotes);
            File.WriteAllText(file, """{"schema":"qq-ai-client-preferences/v1","autoReceive":false,"displayName":"旧设置"}""");

            var layout = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MainWindow.layout.xaml"));
            XNamespace ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
            var markup = layout.Descendants(ui + "TabItem").Single(tab => (string?)tab.Attribute("Header") == "模型与授权")
                .Descendants(ui + "ComboBox").Single(box => (string?)box.Attribute("AutomationProperties.Name") == "全量总结遇到重复引文时");

            using var primary = CreateViewModel();
            using var additional = CreateViewModel();
            var preferences = ClientPreferences.LoadFromDirectory(directory);
            primary.FullReadQuoteHandling = new(preferences.StopOnDuplicateFullReadQuotes, preferences.SaveStopOnDuplicateFullReadQuotes);
            additional.FullReadQuoteHandling = primary.FullReadQuoteHandling;
            var selector = (ComboBox)XamlReader.Parse(markup.ToString());
            selector.DataContext = primary;
            selector.Dispatcher.Invoke(() => { }, DispatcherPriority.DataBind);

            Assert.Equal(0, selector.SelectedIndex);
            Assert.False(primary.StopOnDuplicateFullReadQuotes);
            Assert.False(additional.StopOnDuplicateFullReadQuotes);

            selector.SetCurrentValue(ComboBox.SelectedIndexProperty, 1);
            Assert.True(primary.StopOnDuplicateFullReadQuotes);
            Assert.True(additional.StopOnDuplicateFullReadQuotes);
            var reloaded = ClientPreferences.LoadFromDirectory(directory);
            Assert.True(reloaded.StopOnDuplicateFullReadQuotes);
            Assert.False(reloaded.AutoReceiveEnabled);
            Assert.Equal("旧设置", reloaded.DisplayName);
            reloaded.SaveShowTimetable(false);
            Assert.True(ClientPreferences.LoadFromDirectory(directory).StopOnDuplicateFullReadQuotes);

            primary.FullReadQuoteHandling = new(reloaded.StopOnDuplicateFullReadQuotes, reloaded.SaveStopOnDuplicateFullReadQuotes);
            additional.FullReadQuoteHandling = primary.FullReadQuoteHandling;
            selector.Dispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
            Assert.Equal(1, selector.SelectedIndex);
            selector.SetCurrentValue(ComboBox.SelectedIndexProperty, 0);
            Assert.False(additional.StopOnDuplicateFullReadQuotes);
            Assert.False(ClientPreferences.LoadFromDirectory(directory).StopOnDuplicateFullReadQuotes);
            Assert.False(ClientPreferences.LoadFromDirectory(directory).ShowTimetable);
        }
        finally
        {
            File.Delete(file);
            Directory.Delete(directory);
        }
    }

    private static MainWindowViewModel CreateViewModel()
    {
        var begin = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        return new(new LocalMessageQueryService(new EmptyStore()), [], new TimeRangeViewModel(begin, begin.AddDays(1), TimeZoneInfo.Utc));
    }

    private sealed class EmptyStore : IMessageQueryStore
    {
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => [];
    }
}
