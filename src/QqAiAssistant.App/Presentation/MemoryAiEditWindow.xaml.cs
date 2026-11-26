using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Presentation;

internal partial class MemoryAiEditWindow : Window
{
    private readonly Func<string, string, CancellationToken, Task<MemoryEditProposal>> _propose;
    private readonly Action<string> _apply;
    private readonly OwnedWindowMotion _motion;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private CancellationTokenSource? _running;
    private bool _closed;
    private long _started;

    internal MemoryAiEditWindow(string target, string text,
        Func<string, string, CancellationToken, Task<MemoryEditProposal>> propose, Action<string> apply)
    {
        InitializeComponent();
        _propose = propose;
        _apply = apply;
        TargetLabel.Text = target;
        Preview.Text = text;
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            ResizeBorderThickness = new Thickness(6),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false
        });
        SourceInitialized += (_, _) =>
        {
            var source = (HwndSource)PresentationSource.FromVisual(this);
            if (source.CompositionTarget is { } composition && Background is SolidColorBrush canvas)
                composition.BackgroundColor = canvas.Color;
        };
        WindowMaterial.UseCompositedCorners(this);
        MaxHeight = Math.Max(MinHeight, SystemParameters.WorkArea.Height - 28);
        MaxWidth = Math.Max(MinWidth, SystemParameters.WorkArea.Width - 28);
        Status.Text = "只发送这条正文、它所属的群名（回答还包括对应的问题）和你的修改要求。";
        _timer.Tick += (_, _) => Status.Text = "AI 正在修改 · 已等待 " + Stopwatch.GetElapsedTime(_started).ToString(@"mm\:ss");
        Closed += (_, _) => { _closed = true; _running?.Cancel(); _timer.Stop(); };
        _motion = OwnedWindowMotion.Attach(this);
    }

    private async void Generate_OnClick(object sender, RoutedEventArgs args)
    {
        if (_running is not null) return;
        var draft = Instruction.Text;
        var instruction = draft.Trim();
        if (instruction.Length == 0) { Status.Text = "先写下希望怎么修改。"; Instruction.Focus(); return; }
        using var operation = new CancellationTokenSource();
        _running = operation;
        Generate.IsEnabled = Apply.IsEnabled = false;
        Preview.IsReadOnly = true;
        // The read-only preview is blurred; caching it keeps the loading motion off the blur's per-frame path.
        PreviewSurface.CacheMode = new BitmapCache();
        Stop.Visibility = Visibility.Visible;
        if (InputManager.Current.MostRecentInputDevice is KeyboardDevice) Stop.Focus();
        _started = Stopwatch.GetTimestamp();
        Status.Text = "正在发送修改要求…";
        _timer.Start();
        try
        {
            var result = await _propose(Preview.Text, instruction, operation.Token);
            if (_closed) return;
            operation.Token.ThrowIfCancellationRequested();
            Preview.Text = result.Text;
            Conversation.Text += (Conversation.Text.Length == 0 ? "" : "\n\n") + "你：" + instruction + "\nAI：" + result.Explanation;
            if (Instruction.Text == draft) Instruction.Clear();
            ConversationScroll.ScrollToBottom();
            Status.Text = "修改已生成。可继续提出要求，或检查后应用到编辑框。";
        }
        catch (OperationCanceledException) { if (!_closed) Status.Text = "已停止，当前正文保留。"; }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (!_closed) Status.Text = error is ArgumentException or InvalidDataException or InvalidOperationException
                ? error.Message : "本次 AI 修改失败，当前正文保留。可以重试。";
        }
        finally
        {
            _timer.Stop();
            _running = null;
            if (!_closed)
            {
                var restoreFocus = Stop.IsKeyboardFocused;
                Generate.IsEnabled = Apply.IsEnabled = true;
                Preview.IsReadOnly = false;
                PreviewSurface.CacheMode = null;
                Stop.Visibility = Visibility.Collapsed;
                if (restoreFocus) Instruction.Focus();
            }
        }
    }

    private void Apply_OnClick(object sender, RoutedEventArgs args)
    {
        if (Encoding.UTF8.GetByteCount(Preview.Text) > Services.AriorMemoryDocument.MaximumUtf8Bytes || Preview.Text.Contains('\0'))
        { Status.Text = "正文超过 48 KiB，请缩短后应用。"; return; }
        var proposed = Preview.Text;
        _motion.Dismiss(() => { _apply(proposed); DialogResult = true; });
    }
    private void Stop_OnClick(object sender, RoutedEventArgs args) => _running?.Cancel();
    private void Close_OnClick(object sender, RoutedEventArgs args) => Close();
    private void Header_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs args)
    { if (args.LeftButton == MouseButtonState.Pressed && args.OriginalSource is not System.Windows.Controls.Button) DragMove(); }
}
