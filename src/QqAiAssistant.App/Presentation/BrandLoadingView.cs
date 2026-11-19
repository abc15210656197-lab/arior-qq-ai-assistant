using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace QqAiAssistant.App.Presentation;

/// <summary>The shared Arior loading loop. It runs only while a loading view is visible.</summary>
public sealed class BrandLoadingView : Control
{
    private static readonly ConditionalWeakTable<Dispatcher, SharedLoop> Loops = new();
    private SharedLoop? _loop;
    private BitmapSource? _frame;

    static BrandLoadingView() => ForegroundProperty.OverrideMetadata(typeof(BrandLoadingView),
        new FrameworkPropertyMetadata(Brushes.Black, FrameworkPropertyMetadataOptions.AffectsRender));

    public BrandLoadingView()
    {
        IsHitTestVisible = false;
        Focusable = false;
        SetResourceReference(ForegroundProperty, "BrandGoldInkBrush");
        Loaded += (_, _) => UpdateSubscription();
        Unloaded += (_, _) => Stop();
        IsVisibleChanged += (_, _) => UpdateSubscription();
    }

    protected override Size MeasureOverride(Size constraint) => new(24, 24);

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        if (Foreground is null) return;
        var size = Math.Min(ActualWidth, ActualHeight);
        if (size <= 0) return;
        var bounds = new Rect((ActualWidth - size) / 2, (ActualHeight - size) / 2, size, size);
        drawingContext.PushOpacityMask(new ImageBrush(_frame ?? BrandMotionPlayer.Logo) { Stretch = Stretch.Uniform });
        drawingContext.DrawRectangle(Foreground, null, bounds);
        drawingContext.Pop();
    }

    private void UpdateSubscription()
    {
        if (!IsLoaded || !IsVisible)
        {
            Stop();
            return;
        }
        if (_loop is not null || !SystemParameters.ClientAreaAnimation) return;
        _loop = Loops.GetValue(Dispatcher, dispatcher => new SharedLoop(dispatcher));
        _loop.Subscribe(ShowFrame);
    }

    private void Stop()
    {
        _loop?.Unsubscribe(ShowFrame);
        _loop = null;
        _frame = null;
    }

    private void ShowFrame(BitmapSource frame)
    {
        _frame = frame;
        InvalidateVisual();
    }

    private sealed class SharedLoop(Dispatcher dispatcher)
    {
        private BrandMotionPlayer? _player;
        private event Action<BitmapSource>? Frame;

        internal void Subscribe(Action<BitmapSource> show)
        {
            var idle = Frame is null;
            Frame += show;
            if (idle) _ = StartAsync();
        }

        internal void Unsubscribe(Action<BitmapSource> show)
        {
            Frame -= show;
            if (Frame is null) _player?.Stop();
        }

        private async Task StartAsync()
        {
            try
            {
                var frames = await BrandMotionPlayer.LoadLoadingAsync().ConfigureAwait(false);
                if (dispatcher.HasShutdownStarted) return;
                await dispatcher.InvokeAsync(() =>
                {
                    if (Frame is null) return;
                    _player ??= new BrandMotionPlayer(dispatcher, image =>
                    {
                        if (image is BitmapSource bitmap) Frame?.Invoke(bitmap);
                    });
                    _player.StartLoop(frames);
                });
            }
            catch (Exception error) when (error is IOException or FormatException or OperationCanceledException)
            {
                // Keep the static mark available if the embedded animation cannot be decoded.
            }
        }
    }
}
