using System.IO;

namespace QqAiAssistant.App.Services.Harness;

/// <summary>Reviewed, version-pinned engine shipped with this application. No executable discovery or download at runtime.</summary>
public static class HarnessEngineArtifact
{
    public const string Version = "1.19.4-qqai.3";
    public const string Sha256 = "025FC4738DF3A40AF62E344247E375F595B9F9814D51AC8850F3F5F99DA057FE";
    public static string ExecutablePath => Path.Combine(AppContext.BaseDirectory, "ThirdParty", "Harness", "qqai-opencode.exe");
}
