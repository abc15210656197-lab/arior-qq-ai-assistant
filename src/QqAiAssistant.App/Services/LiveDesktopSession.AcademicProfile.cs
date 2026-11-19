using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Services;

public sealed partial class LiveDesktopSession
{
    internal AcademicProfileDiscovery DiscoverAcademicProfile(string accountId, AcademicProfile? profile,
        IReadOnlyList<AcademicTimetable>? timetables, string? displayName, CancellationToken token) =>
        AcademicProfileDiscoveryService.Discover(accountId, profile, timetables, displayName,
            _archive.ReadAcademicProfileSelfMessages(accountId, token), token);
}
