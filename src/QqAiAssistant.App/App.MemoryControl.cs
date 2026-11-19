using System.IO;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App;

public partial class App
{
    private MemoryControlService? _memoryControl;

    private void StartMemoryControl(IAcademicDrawerSource source)
    {
        var session = _liveSession ?? throw new InvalidOperationException("Arior control requires the desktop session.");
        _memoryControl = new MemoryControlService(source, Dispatcher,
            Path.GetFileName(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
            session.RetryExactGroupBackfillAsync, session.ListUnfinishedGroupBackfills);
    }

    private async Task DisposeMemoryControlAsync()
    {
        var service = _memoryControl;
        _memoryControl = null;
        if (service is not null) await service.DisposeAsync();
    }
}
