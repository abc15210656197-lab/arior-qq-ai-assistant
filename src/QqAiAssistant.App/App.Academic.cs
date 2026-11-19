using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App;

public partial class App
{
    private AcademicWorkflowController? _academicWorkflow;

    private Task ShowAcademicEvidenceAsync(AcademicSource source) => MainWindow is MainWindow window
        ? window.NavigateToInboxMessageAsync(source.GroupId, source.MessageId)
        : Task.CompletedTask;
}
