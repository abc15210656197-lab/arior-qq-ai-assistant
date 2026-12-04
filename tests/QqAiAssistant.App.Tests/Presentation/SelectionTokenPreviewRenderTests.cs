using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.Presentation;

[Collection("Memory rendering resources")]
public sealed class SelectionTokenPreviewRenderTests(GroupMemoryManagementRenderTests.WpfHost host)
    : IClassFixture<GroupMemoryManagementRenderTests.WpfHost>
{
    [Fact]
    public void Composer_footer_renders_one_local_codex_estimate_for_the_selected_range() => host.Run(() =>
    {
        var start = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var store = new SampleArchive(Enumerable.Range(1, 120).Select(index =>
        {
            var stamp = start.AddMinutes(index);
            return new CanonicalMessage(MessageIdentity.CreateStableNative("sample", index.ToString()),
                "sample", "演示群", "sender", "演示同学", stamp, stamp, stamp,
                [new MessageElement(0, MessageElementKind.Text, $"第 {index} 条演示消息。明晚七点在教学楼讨论课程安排，请提前确认地点。")]);
        }).ToArray());
        var range = new TimeRangeViewModel(start.AddDays(-7), start.AddDays(7), start, start.AddDays(1), TimeZoneInfo.Utc);
        using var vm = new MainWindowViewModel(new LocalMessageQueryService(store),
            [new GroupOptionViewModel("sample", "演示群")], range, autoAuthorizeSelectedScope: false);
        vm.SelectedAiModel = "gpt-6.1-terra";
        vm.Groups[0].IsSelected = true;
        vm.ConfigureSelectionCostEstimates((request, token) =>
            Task.Run(() => SelectionCostEstimator.Estimate(store, request, token), token));

        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        timer.Tick += (_, _) => frame.Continue = false;
        timer.Start();
        var refresh = vm.SelectionCostRefreshTask;
        _ = refresh.ContinueWith(completed =>
        {
            _ = Application.Current.Dispatcher.InvokeAsync(() => frame.Continue = false);
        }, TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        timer.Stop();
        Assert.True(refresh.IsCompletedSuccessfully);

        var window = new MainWindow();
        try
        {
            var footer = Assert.IsType<TextBlock>(window.FindName("SelectionCostSummary"));
            var panel = Assert.IsType<StackPanel>(footer.Parent);
            Assert.IsType<Grid>(panel.Parent).Children.Remove(panel);
            var preview = new Border { Width = 1110, Child = panel, DataContext = vm, Background = Brushes.White };
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
            preview.Measure(new Size(1110, double.PositiveInfinity));
            preview.Arrange(new Rect(preview.DesiredSize));
            preview.UpdateLayout();

            Assert.Equal(vm.SelectionCostText, footer.Text);
            Assert.Contains("120 条归档消息", footer.Text, StringComparison.Ordinal);
            Assert.Contains("约", footer.Text, StringComparison.Ordinal);
            Assert.DoesNotMatch(@"\d[–－-]\d", footer.Text);
            Assert.True(footer.ActualWidth > 0 && footer.ActualHeight > 0);

            if (Environment.GetEnvironmentVariable("QQAI_RENDER_SELECTION_TOKEN_PREVIEW") == "1")
            {
                var bitmap = new RenderTargetBitmap((int)Math.Ceiling(preview.ActualWidth),
                    (int)Math.Ceiling(preview.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(preview);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                var folder = Path.Combine(QqAiAssistant.Core.Storage.FixedRuntimeLayout.ProductionRoot, "Temp", "SelectionTokenPreview");
                Directory.CreateDirectory(folder);
                using var output = File.Create(Path.Combine(folder, "composer-token-preview.png"));
                encoder.Save(output);
            }
        }
        finally { window.Close(); }
    });

    private sealed class SampleArchive(IReadOnlyList<CanonicalMessage> messages) : IMessageQueryStore
    {
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => messages;
    }
}
