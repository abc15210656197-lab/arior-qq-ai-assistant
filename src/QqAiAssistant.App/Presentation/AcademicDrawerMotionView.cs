using System.Windows;
using System.Windows.Media;

namespace QqAiAssistant.App.Presentation;

public sealed class AcademicDrawerMotionView : FrameworkElement
{
    private Drawing? _drawing;

    internal void ShowDrawing(Drawing? drawing)
    {
        _drawing = drawing;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        if (_drawing is not null) drawingContext.DrawDrawing(_drawing);
    }
}
