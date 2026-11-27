using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;

namespace QqAiAssistant.App;

public partial class MainWindow
{
    private void ConfigureShellChrome()
    {
        // WindowStyle stays at its default (native caption) on purpose: Windows only plays its maximize, restore
        // and minimize animations for windows that have one, and without them maximizing shows the raw in-between
        // frames. WindowChrome hides the native title bar and keeps the whole window as client area.
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 32,
            ResizeBorderThickness = new Thickness(6),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false
        });
        WindowChrome.SetIsHitTestVisibleInChrome(ShellUndoButton, true);
        WindowChrome.SetIsHitTestVisibleInChrome(ShellRedoButton, true);
        WindowChrome.SetIsHitTestVisibleInChrome(ShellMinimizeButton, true);
        WindowChrome.SetIsHitTestVisibleInChrome(ShellMaximizeButton, true);
        WindowChrome.SetIsHitTestVisibleInChrome(ShellCloseButton, true);
        PreviewKeyDown += MainWindow_OnUndoRedoPreviewKeyDown;
        SourceInitialized += (_, _) =>
        {
            var source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            if (source is null) return;
            source.AddHook(WindowMaterial.ConstrainMaximizedBounds);
            source.AddHook(KeepMaximizedContentOnScreen);
            // The startup scene hands over to this window underneath its own cover, so no system animation may
            // play while it first appears. They are switched back on after the cover handoff.
            WindowMaterial.SetSystemTransitions(source.Handle, enabled: false);
            // The compositor may resize the HWND before WPF arranges the next frame.
            // Fill the exposed area with the same opaque color as the workspace shell.
            if (source.CompositionTarget is { } target && ShellSurface.Background is SolidColorBrush shell)
                target.BackgroundColor = shell.Color;
        };
        WindowMaterial.UseCompositedCorners(this);
    }

    private void EnableShellTransitions() =>
        WindowMaterial.SetSystemTransitions(new WindowInteropHelper(this).Handle, enabled: true);

    // A maximized window with the native caption style hangs over the work area by its sizing frame. Inset the
    // root by exactly that much so nothing is cut off. WM_WINDOWPOSCHANGED arrives before WPF lays out the new
    // size, so the first maximized frame is already inset and the first restored frame is not.
    private nint KeepMaximizedContentOnScreen(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int windowPosChanged = 0x0047;
        if (message != windowPosChanged) return 0;
        var dpi = VisualTreeHelper.GetDpi(this);
        var inset = WindowMaterial.MaximizedOverhang(hwnd, dpi.DpiScaleX, dpi.DpiScaleY);
        if (ShellSurface.Margin != inset) ShellSurface.Margin = inset;
        return 0;
    }

    private void MinimizeShell_OnClick(object sender, RoutedEventArgs args) => SystemCommands.MinimizeWindow(this);

    private void ToggleShellMaximized_OnClick(object sender, RoutedEventArgs args)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    private void CloseShell_OnClick(object sender, RoutedEventArgs args) => SystemCommands.CloseWindow(this);
}
