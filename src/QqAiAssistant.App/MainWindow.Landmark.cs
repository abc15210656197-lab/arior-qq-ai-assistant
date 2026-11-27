using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App;

public partial class MainWindow
{
    private const double LandmarkFramesPerSecond = 25;
    private Task<WorkspaceLandmarkFrames?> _workspaceLandmarkLoading = Task.FromResult<WorkspaceLandmarkFrames?>(null);
    private WorkspaceLandmarkFrames? _workspaceLandmark;
    private BitmapSource[]? _playingLandmarkFrames;
    private long _landmarkStarted;
    private bool _landmarkExitRequested;
    private CancellationTokenSource? _greetingExit;

    internal void PrepareWorkspaceLandmark(Task<WorkspaceLandmarkFrames?> loading)
    {
        _workspaceLandmarkLoading = loading;
    }

    private void PlayFirstQuestionLandmarkExit()
    {
        if (_closed || _landmarkExitRequested) return;
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.InvokeAsync(PlayFirstQuestionLandmarkExit);
            return;
        }
        _landmarkExitRequested = true;
        FadeGreetingOut();
        if (_workspaceLandmark is null) return;
        if (SystemParameters.ClientAreaAnimation) PlayLandmarkFrames(_workspaceLandmark.Exit);
        else ClearWorkspaceLandmark();
    }

    private async void FadeGreetingOut()
    {
        CancelGreetingAnimation();
        _greetingExit?.Cancel();
        using var exit = CancellationTokenSource.CreateLinkedTokenSource(_transitionsLifetime.Token);
        _greetingExit = exit;
        try { await FadeAsync(WorkspaceGreetingText, 0, 180, exit.Token); }
        catch (OperationCanceledException) { }
        finally { if (ReferenceEquals(_greetingExit, exit)) _greetingExit = null; }
    }

    /// <summary>The first question failed or was cancelled before any turn stayed: show the welcome again.</summary>
    private async void RestoreWelcomeAfterEmptiedThread()
    {
        if (_closed) return;
        var viewModel = _chatViewModel;
        // Opening history clears and refills the same thread in one step: wait for that to settle.
        try { await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background, _transitionsLifetime.Token); }
        catch (OperationCanceledException) { return; }
        if (_closed || !ReferenceEquals(viewModel, _chatViewModel) || _chatViewModel is not { IsChatEmpty: true } ||
            !_landmarkExitRequested || _newChatTransitionRunning) return;
        _landmarkExitRequested = false;
        _greetingExit?.Cancel();
        CancelGreetingAnimation();
        StopLandmarkPlayback();
        WorkspaceGreetingText.BeginAnimation(OpacityProperty, null);
        ChatLandmarkImage.BeginAnimation(OpacityProperty, null);
        PlayNewChatAcademicPeek();
        try { await RevealEmptyWorkspaceAsync(_transitionsLifetime.Token); }
        catch (OperationCanceledException) { }
    }

    private void ResetThreadWelcome(MainWindowViewModel viewModel, bool deferWelcome = false)
    {
        _greetingExit?.Cancel();
        CancelGreetingAnimation();
        StopLandmarkPlayback();
        ChatLandmarkImage.BeginAnimation(OpacityProperty, null);
        _landmarkExitRequested = !viewModel.IsChatEmpty;
        var showWelcome = viewModel.IsChatEmpty && !deferWelcome;
        WorkspaceGreetingText.Text = showWelcome ? viewModel.WorkspaceGreeting : string.Empty;
        WorkspaceGreetingText.Opacity = showWelcome ? 1 : 0;
        ChatLandmarkImage.Source = showWelcome ? _workspaceLandmark?.Still : null;
        ChatLandmarkImage.Opacity = showWelcome ? 1 : 0;
    }

    private void PlayLandmarkFrames(BitmapSource[] frames)
    {
        if (_playingLandmarkFrames is null) CompositionTarget.Rendering += RenderLandmarkFrame;
        _playingLandmarkFrames = frames;
        _landmarkStarted = Stopwatch.GetTimestamp();
        ChatLandmarkImage.Source = frames[0];
    }

    private void RenderLandmarkFrame(object? sender, EventArgs args)
    {
        if (_playingLandmarkFrames is not { } frames) return;
        var index = (int)(Stopwatch.GetElapsedTime(_landmarkStarted).TotalSeconds * LandmarkFramesPerSecond);
        if (index < frames.Length)
        {
            if (!ReferenceEquals(ChatLandmarkImage.Source, frames[index])) ChatLandmarkImage.Source = frames[index];
            return;
        }
        StopLandmarkPlayback();
        if (_landmarkExitRequested) ClearWorkspaceLandmark();
        else ChatLandmarkImage.Source = _workspaceLandmark?.Still ?? frames[^1];
    }

    private void StopLandmarkPlayback()
    {
        CompositionTarget.Rendering -= RenderLandmarkFrame;
        _playingLandmarkFrames = null;
    }

    private void DisposeWorkspaceLandmark()
    {
        ClearWorkspaceLandmark();
        _workspaceLandmark = null;
    }

    private void ClearWorkspaceLandmark()
    {
        StopLandmarkPlayback();
        ChatLandmarkImage.Source = null;
    }
}
