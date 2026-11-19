using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.Presentation;

[Collection(WpfLayoutCollection.Name)]
public sealed class ComposerModelPickerPresentationTests
{
    private static readonly XNamespace Ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void UnknownContextRemainsAnEmptyOutlineEvenIfAPreviousFractionWasNotYetReset() => InSta(() =>
    {
        var ring = new ContextUsageRing { Fraction = .75, UsedTokens = null };
        Assert.Null(ring.UsageArc(new(24, 24)));
        ring.UsedTokens = -1;
        Assert.Null(ring.UsageArc(new(24, 24)));
        ring.UsedTokens = 0; ring.Fraction = 0;
        Assert.Null(ring.UsageArc(new(24, 24)));
    });

    [Fact]
    public void KnownContextDrawsTheBoundedCurrentFractionAndAFullWindowUsesAClosedCircle() => InSta(() =>
    {
        var ring = new ContextUsageRing { Fraction = .25, UsedTokens = 250_000 };
        var quarter = Assert.IsType<StreamGeometry>(ring.UsageArc(new(24, 24)));
        Assert.InRange(quarter.Bounds.Width, 8.9, 9.1);
        Assert.InRange(quarter.Bounds.Height, 8.9, 9.1);
        ring.Fraction = 2;
        Assert.Equal(1, ring.Fraction);
        Assert.IsType<EllipseGeometry>(ring.UsageArc(new(24, 24)));
        ring.Fraction = double.NaN;
        Assert.Equal(0, ring.Fraction);
        Assert.Null(ring.UsageArc(new(24, 24)));
    });

    [Fact]
    public void NativeHostBindsOnlyTheCurrentContextPropertiesAndKeepsOneRingAcrossDataChanges() => InSta(() =>
    {
        var host = new ContentControl { Width = 24, Height = 24,
            DataContext = new RingState(1_000_000, 250_000, false, "最近一次请求 250,000 / 1,000,000", .25) };
        var ring = MainWindow.InstallContextRing(host);
        Layout(host);
        Assert.Same(ring, MainWindow.InstallContextRing(host));
        Assert.Equal(.25, ring.Fraction);
        Assert.Equal(250_000, ring.UsedTokens);
        Assert.False(ring.IsEstimated);
        Assert.NotNull(ring.UsageArc(new(24, 24)));

        host.DataContext = new RingState(1_000_000, 100_000, true, "当前请求预估 100,000 / 1,000,000", .1);
        Layout(host);
        Assert.True(ring.IsEstimated);
        Assert.Equal(.1, ring.Fraction);
        host.DataContext = new RingState(1_000_000, null, false, "上下文占用待确认", .8);
        Layout(host);
        Assert.Null(ring.UsedTokens);
        Assert.Null(ring.UsageArc(new(24, 24)));
    });

    [Fact]
    public void ProductionPopupShowsOneOverviewAndNavigatesToTheSourceAndModelSubpage() => InSta(() =>
    {
        using var fixture = CreatePopup();
        var (root, vm) = fixture;
        Layout(root);
        var overview = Named<StackPanel>(root, "ComposerModelOverview");
        var list = Named<StackPanel>(root, "ComposerModelListPage");
        var slider = Named<Slider>(root, "ComposerReasoningSlider");
        Assert.Equal(Visibility.Visible, overview.Visibility);
        Assert.Equal(Visibility.Collapsed, list.Visibility);
        Assert.True(slider.IsSnapToTickEnabled);
        Assert.Equal(1, slider.Maximum);
        Assert.Equal(.25, slider.TickFrequency);
        Assert.Equal(vm.AiReasoningOptions.Count, Named<ItemsControl>(root, "ComposerReasoningLabels").Items.Count);
        Assert.InRange(root.ActualWidth, 331.9, 332.1);
        Assert.InRange(root.ActualHeight, 299.9, 300.1);
        var overviewSize = root.RenderSize;
        RenderWhenRequested(root, "model-picker-overview.png");

        vm.OpenComposerModelListCommand.Execute(null);
        Layout(root);
        Assert.Equal(Visibility.Collapsed, overview.Visibility);
        Assert.Equal(Visibility.Visible, list.Visibility);
        Assert.Equal(2, Named<ItemsControl>(root, "ComposerProviderChoices").Items.Count);
        var choices = Named<ItemsControl>(root, "ComposerModelChoices");
        Assert.Equal(3, choices.Items.Count);
        Assert.Equal(overviewSize, root.RenderSize);
        for (var index = 0; index < choices.Items.Count; index++)
        {
            var item = Assert.IsAssignableFrom<FrameworkElement>(choices.ItemContainerGenerator.ContainerFromIndex(index));
            Assert.True(item.TranslatePoint(new(), root).Y + item.ActualHeight <= root.ActualHeight + .1,
                "Every short-catalog choice must fit inside the model popup.");
        }
        RenderWhenRequested(root, "model-picker-models.png");

        vm.ComposerModelChoices[1].SelectCommand.Execute(null);
        Layout(root);
        Assert.Equal(Visibility.Visible, overview.Visibility);
        Assert.Equal(Visibility.Collapsed, list.Visibility);
        Assert.Equal("gpt-6-astra", vm.SelectedAiModel);
    });

    [Fact]
    public void CatalogKeepsThePopupSizeAndScrollsOverflow() => InSta(() =>
    {
        using var fixture = CreatePopup();
        var (root, vm) = fixture;
        Layout(root);
        var initialSize = root.RenderSize;

        vm.OpenComposerModelListCommand.Execute(null);
        vm.AiModels.Clear();
        var status = Named<TextBlock>(root, "ComposerModelCatalogStatus");
        status.SetCurrentValue(TextBlock.TextProperty, string.Concat(Enumerable.Repeat("正在检查 Codex 订阅和模型目录。", 30)));
        Layout(root);
        Assert.Equal(initialSize, root.RenderSize);
        var scroll = Named<ScrollViewer>(root, "ComposerModelCatalogScroll");
        Assert.True(scroll.ExtentHeight > scroll.ViewportHeight);

        for (var i = 0; i < 24; i++) vm.AiModels.Add($"synthetic-model-{i}");
        Layout(root);
        Assert.Equal(initialSize, root.RenderSize);
        Assert.True(scroll.ExtentHeight > scroll.ViewportHeight);

        vm.ShowComposerModelOverviewCommand.Execute(null);
        Layout(root);
        Assert.Equal(initialSize, root.RenderSize);
    });

    [Fact]
    public void PopupUsesTheFixedComposerSlotAndOffersBothScreenEdgePlacements()
    {
        var document = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MainWindow.layout.xaml"));
        var popup = document.Descendants(Ui + "Popup").Single(element =>
            (string?)element.Attribute(Xaml + "Name") == "ComposerModelPopup");
        Assert.Equal("{Binding ElementName=ComposerActionSlot}", (string?)popup.Attribute("PlacementTarget"));
        Assert.Equal("None", (string?)popup.Attribute("PopupAnimation"));

        var positions = MainWindow.ComposerModelPlacements(new Size(332, 344), new Size(32, 32), new Point());
        Assert.Equal(new Point(-339, -352), positions[0].Point);
        Assert.Equal(new Point(-339, 40), positions[1].Point);
        var shorter = MainWindow.ComposerModelPlacements(new Size(332, 180), new Size(32, 32), new Point());
        Assert.Equal(positions[0].Point.X, shorter[0].Point.X);
        Assert.Equal(positions[0].Point.Y + 344, shorter[0].Point.Y + 180);
        Assert.Equal(positions[1].Point, shorter[1].Point);
    }

    [Fact]
    public void ChangingTheLiveSliderOptionCountDoesNotSilentlySelectTheNewModelsMaximumEffort() => InSta(() =>
    {
        using var fixture = CreatePopup();
        var (root, vm) = fixture;
        var slider = Named<Slider>(root, "ComposerReasoningSlider");
        vm.ComposerReasoningIndex = vm.ComposerReasoningMaximum;
        Layout(root);
        Assert.Equal(1, slider.Value);
        Assert.Equal("max", vm.SelectedAiReasoningOption!.Value);

        vm.SelectedAiProvider = MainWindowViewModel.QwenProvider;
        vm.AiModelCatalogTask.GetAwaiter().GetResult();
        Layout(root);
        Assert.Equal(4, vm.AiReasoningOptions.Count);
        Assert.Equal(1d / 3, slider.TickFrequency);
        Assert.Equal(0, slider.Value);
        Assert.Equal("none", vm.SelectedAiReasoningOption!.Value);
        slider.SetCurrentValue(Slider.ValueProperty, 2d / 3);
        slider.GetBindingExpression(Slider.ValueProperty)!.UpdateSource();
        Layout(root);
        Assert.Equal("medium", vm.SelectedAiReasoningOption!.Value);
        RenderWhenRequested(root, "model-picker-qwen-strength.png");
    });

    private static PopupFixture CreatePopup()
    {
        var document = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MainWindow.layout.xaml"));
        var editor = document.Descendants().Single(element => (string?)element.Attribute(Xaml + "Name") == "QuestionComposerEditor");
        var popup = editor.Descendants(Ui + "Popup").Single(element => (string?)element.Attribute(Xaml + "Name") == "ComposerModelPopup");
        var markup = new XElement(popup.Element(Ui + "Border")!);
        foreach (var handler in markup.Descendants().Attributes("IsVisibleChanged").ToArray()) handler.Remove();
        markup.SetAttributeValue(XNamespace.Xmlns + "x", Xaml.NamespaceName);
        var app = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "App.styles.xaml"));
        // Resources belong to a containing element so StaticResource attributes
        // on the production popup's root resolve before its content is parsed.
        var wrapper = new XElement(Ui + "Border", new XElement(Ui + "Border.Resources", new XElement(Ui + "ResourceDictionary",
            app.Root!.Element(Ui + "Application.Resources")!.Elements().Select(element => new XElement(element)),
            editor.Element(Ui + "Border.Resources")!.Elements().Select(element => new XElement(element)))), markup);
        wrapper.SetAttributeValue(XNamespace.Xmlns + "x", Xaml.NamespaceName);
        var root = (Border)XamlReader.Parse(wrapper.ToString());
        TextElement.SetFontFamily(root, new FontFamily("Microsoft YaHei UI, Segoe UI"));
        TextElement.SetFontSize(root, 13);
        var store = new InMemoryMessageCatalog();
        var start = DateTimeOffset.Parse("2026-10-27T00:00:00Z");
        var vm = new MainWindowViewModel(new LocalMessageQueryService(store), [], new(start, start.AddDays(1), TimeZoneInfo.Utc));
        var qwen = new QwenCatalog();
        vm.ConfigureQwenProvider(qwen, new FullReadAiService(qwen, new FullReadPlanner(new ActiveQueryScopeManager(), store)), _ => Task.FromResult(false));
        foreach (var model in new[] { "gpt-6.1-sol", "gpt-6-astra", "gpt-6-luna" }) vm.AiModels.Add(model);
        vm.SelectedAiModel = "gpt-6.1-sol";
        vm.OpenComposerModelPicker();
        root.DataContext = vm;
        return new(root, vm);
    }
    private sealed class QwenCatalog : ILocalAiClient
    {
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<AiModel>>([new(QwenAiDefaults.ModelId)]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Synthetic UI does not submit questions.");
    }
    private sealed record PopupFixture(Border Root, MainWindowViewModel ViewModel) : IDisposable
    { public void Dispose() => ViewModel.Dispose(); }
    private sealed record RingState(long ContextWindowTokens, long? ContextUsedTokens, bool ContextUsageIsEstimated,
        string ContextUsageText, double ContextUsageFraction);
    private static T Named<T>(FrameworkElement root, string name) where T : FrameworkElement => Assert.IsType<T>(root.FindName(name));
    private static void Layout(FrameworkElement root)
    {
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
        root.Measure(new(332, 1000));
        root.Arrange(new(0, 0, 332, root.DesiredSize.Height));
        root.UpdateLayout();
        // ItemsControl creates containers during its first layout pass.
        // A standalone render needs the follow-up size negotiation that a live
        // Popup receives from WPF's normal LayoutManager loop.
        root.Measure(new(332, 1000));
        root.Arrange(new(0, 0, 332, root.DesiredSize.Height));
        root.UpdateLayout();
    }
    private static void RenderWhenRequested(FrameworkElement root, string fileName)
    {
        var requested = Environment.GetEnvironmentVariable("QQ_AI_MODEL_PICKER_PREVIEW_DIR");
        if (string.IsNullOrWhiteSpace(requested)) return;
        if (!Path.IsPathFullyQualified(requested) || !string.Equals(Path.GetPathRoot(requested), @"D:\", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Synthetic model picker proofs require an explicit absolute D-drive directory.");
        var directory = Path.GetFullPath(requested); Directory.CreateDirectory(directory);
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth * 1.5), (int)Math.Ceiling(root.ActualHeight * 1.5), 144, 144, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(Path.Combine(directory, fileName)); png.Save(output);
    }
    private static void InSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() => { try { action(); } catch (Exception exception) { failure = ExceptionDispatchInfo.Capture(exception); } }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "Synthetic model picker layout timed out."); failure?.Throw();
    }
}
