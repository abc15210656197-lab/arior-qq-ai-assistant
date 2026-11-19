using System.Windows;
using System.Windows.Controls;

namespace QqAiAssistant.App.Presentation;

public sealed class StreamingAnswerView : ContentControl
{
    public static readonly DependencyProperty MarkdownProperty = DependencyProperty.Register(nameof(Markdown),
        typeof(string), typeof(StreamingAnswerView), new PropertyMetadata(string.Empty, OnMarkdownChanged));

    private bool _rendering;
    private long _revision;
    public event EventHandler? PreviewUpdated;

    public StreamingAnswerView()
    {
        Focusable = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
    }

    public string Markdown
    {
        get => (string)GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    private static void OnMarkdownChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args) =>
        ((StreamingAnswerView)sender).QueueRender();

    private void QueueRender()
    {
        _revision++;
        if (string.IsNullOrEmpty(Markdown)) Content = null;
        StartRender();
    }

    private void StartRender()
    {
        if (_rendering || string.IsNullOrEmpty(Markdown)) return;
        _rendering = true;
        _ = RenderAsync(Markdown, _revision);
    }

    private async Task RenderAsync(string markdown, long revision)
    {
        PresentationDocument? document = null;
        try
        {
            document = await Task.Run(() => AnswerPresentationBuilder.BuildStreaming(markdown)).ConfigureAwait(false);
        }
        finally
        {
            // Deliver explicitly on the owning dispatcher even when the host did not install a
            // synchronization context. A cleared or superseded snapshot cannot reappear.
            _ = Dispatcher.InvokeAsync(() =>
            {
                _rendering = false;
                if (revision != _revision)
                {
                    StartRender();
                    return;
                }
                if (document is null) return;
                if (Content is AnswerView answer) answer.UpdateStreamingDocument(document);
                else Content = new AnswerView(document, streaming: true);
                PreviewUpdated?.Invoke(this, EventArgs.Empty);
            });
        }
    }
}
