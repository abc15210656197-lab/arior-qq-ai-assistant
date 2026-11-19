using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Presentation;

internal sealed partial class AcademicFlipClock : UserControl
{
    private readonly DispatcherTimer _timer;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly DigitTile[] _digits = new DigitTile[6];

    public AcademicFlipClock() : this(() => DateTimeOffset.UtcNow) { }

    internal AcademicFlipClock(Func<DateTimeOffset> utcNow)
    {
        _utcNow = utcNow;
        InitializeComponent();
        for (var index = 0; index < _digits.Length; index++)
        {
            var digit = _digits[index] = new DigitTile { Margin = new Thickness(1.5, 0, 1.5, 0) };
            Grid.SetColumn(digit, index + index / 2);
            ClockDigitRow.Children.Add(digit);
        }

        _timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher);
        _timer.Tick += (_, _) => UpdateFromClock(animate: true);
        Loaded += (_, _) => UpdateTimer();
        Unloaded += (_, _) => Stop();
        IsVisibleChanged += (_, _) => UpdateTimer();
        UpdateTime(_utcNow(), animate: false);
    }

    internal string ClockText { get; private set; } = "";
    internal bool IsTicking => _timer.IsEnabled;

    protected override AutomationPeer OnCreateAutomationPeer() => new ClockAutomationPeer(this);

    private void UpdateTimer()
    {
        if (!IsLoaded || !IsVisible)
        {
            Stop();
            return;
        }
        if (!_timer.IsEnabled) UpdateFromClock(animate: false);
        _timer.Start();
    }

    private void UpdateFromClock(bool animate)
    {
        var now = _utcNow();
        UpdateTime(now, animate);
        _timer.Interval = TimeSpan.FromTicks(TimeSpan.TicksPerSecond - now.UtcTicks % TimeSpan.TicksPerSecond);
    }

    private void Stop()
    {
        _timer.Stop();
        foreach (var digit in _digits) digit.FinishFlip();
    }

    internal void UpdateTime(DateTimeOffset instant, bool animate)
    {
        var text = BeijingTime.Clock(instant);
        if (text == ClockText) return;
        ClockText = text;
        var shouldAnimate = animate && SystemParameters.ClientAreaAnimation;
        for (var index = 0; index < _digits.Length; index++)
            _digits[index].SetDigit(text[index + index / 2], shouldAnimate);
    }

    private sealed class ClockAutomationPeer(AcademicFlipClock owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Text;
        protected override string GetClassNameCore() => "AcademicFlipClock";
        protected override string GetNameCore() => "当前时间 " + owner.ClockText;
    }

    private sealed class DigitTile : FrameworkElement
    {
        private static readonly DependencyProperty FlipProgressProperty =
            DependencyProperty.Register("FlipProgress", typeof(double), typeof(DigitTile),
                new FrameworkPropertyMetadata(1d, FrameworkPropertyMetadataOptions.AffectsRender));

        private static readonly Brush UpperFace = ReadBrush("#492344");
        private static readonly Brush LowerFace = ReadBrush("#381934");
        private static readonly Brush FlapShade = ReadBrush("#25201018");
        private static readonly Brush DigitInk = ReadBrush("#F6DEB2");
        private static readonly Pen Rim = ReadPen("#58D6B079");
        private static readonly Pen Seam = ReadPen("#69381934");
        private static readonly Typeface DigitsTypeface =
            new(new FontFamily("Bahnschrift, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

        private char _digit;
        private char _previousDigit;

        internal void SetDigit(char digit, bool animate)
        {
            if (_digit == digit) return;
            _previousDigit = _digit;
            _digit = digit;
            FinishFlip();
            if (animate && _previousDigit != '\0')
                BeginAnimation(FlipProgressProperty,
                    new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(245)) { FillBehavior = FillBehavior.Stop });
            InvalidateVisual();
        }

        internal void FinishFlip() => BeginAnimation(FlipProgressProperty, null);

        protected override void OnRender(DrawingContext drawingContext)
        {
            base.OnRender(drawingContext);
            if (ActualHeight <= 0 || ActualWidth <= 0 || _digit == '\0') return;

            var tile = new Rect(new Size(ActualWidth, ActualHeight));
            var hinge = tile.Height / 2;
            var upper = new Rect(0, 0, tile.Width, hinge);
            var lower = new Rect(0, hinge, tile.Width, tile.Height - hinge);
            var next = Format(_digit, tile.Width);
            var progress = (double)GetValue(FlipProgressProperty);
            var previous = progress < 1 ? Format(_previousDigit, tile.Width) : next;
            var corner = new RectangleGeometry(tile, 6, 6);

            drawingContext.PushClip(corner);
            DrawFace(upper, UpperFace, next);
            DrawFace(lower, LowerFace, previous);
            // The old top rotates about the seam first; the new lower face then opens on the same hinge.
            if (progress < 1)
            {
                var oldTop = progress < 0.5;
                var scale = Math.Abs(Math.Cos(progress * Math.PI));
                if (scale > 0.001)
                {
                    drawingContext.PushTransform(new ScaleTransform(1, scale, 0, hinge));
                    DrawFace(oldTop ? upper : lower, oldTop ? UpperFace : LowerFace, oldTop ? previous : next, shade: true);
                    drawingContext.Pop();
                }
            }
            drawingContext.DrawLine(Seam, new Point(0, hinge), new Point(tile.Width, hinge));
            drawingContext.Pop();
            drawingContext.DrawRoundedRectangle(null, Rim,
                new Rect(0.5, 0.5, Math.Max(0, tile.Width - 1), Math.Max(0, tile.Height - 1)), 6, 6);

            void DrawFace(Rect half, Brush brush, FormattedText digit, bool shade = false)
            {
                drawingContext.PushClip(new RectangleGeometry(half));
                drawingContext.DrawRectangle(brush, null, half);
                drawingContext.DrawText(digit, new Point((tile.Width - digit.Width) / 2, (tile.Height - digit.Height) / 2));
                if (shade) drawingContext.DrawRectangle(FlapShade, null, half);
                drawingContext.Pop();
            }
        }

        private FormattedText Format(char digit, double width) =>
            new(digit.ToString(), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, DigitsTypeface,
                Math.Min(27, width * 0.88), DigitInk, VisualTreeHelper.GetDpi(this).PixelsPerDip);

        private static Brush ReadBrush(string hex)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            brush.Freeze();
            return brush;
        }

        private static Pen ReadPen(string hex)
        {
            var pen = new Pen(ReadBrush(hex), 1);
            pen.Freeze();
            return pen;
        }
    }
}
