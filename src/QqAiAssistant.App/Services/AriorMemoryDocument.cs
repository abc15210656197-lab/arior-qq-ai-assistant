using System.IO;
using System.Text;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Security;

namespace QqAiAssistant.App.Services;

/// <summary>User-authored question preferences, stored as UTF-8 Markdown in the private runtime state directory.</summary>
public sealed class AriorMemoryDocument
{
    private const string DataDirectory = FixedRuntimeLayout.ProductionRoot + @"\Data";
    private const string StateDirectory = DataDirectory + @"\State";
    public const string FilePath = StateDirectory + @"\Arior-memory.md";
    public const int MaximumUtf8Bytes = 48 * 1024;
    public const string DefaultTemplate = """
        # Arior 记忆文档

        ## 背景资料
        在这里记录希望 Arior 在每次提问时参考的背景。

        ## 回答规则
        - 优先回答当前问题。事实有出处时标明来源，无法核实时说明缺什么。
        - 遇到多个课程、班级或日期时分别列清楚。

        ## 偏好
        - 默认使用简明中文，保留必要的步骤和术语。
        """;

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly Lock Sync = new();

    public string Read()
    {
        lock (Sync)
        {
            CheckDirectory();
            return ReadCurrent();
        }
    }

    /// <summary>Creates a first document only when the fixed path is absent.</summary>
    public bool EnsureCreated(string markdown)
    {
        lock (Sync)
        {
            CheckDirectory();
            if (CheckFile(FilePath)) return false;
            return Write(Encode(markdown), replace: false);
        }
    }

    internal bool SaveIfUnchanged(string markdown, string expected)
    {
        var bytes = Encode(markdown);
        lock (Sync)
        {
            CheckDirectory();
            var existed = CheckFile(FilePath);
            if (!string.Equals(existed ? ReadVerified() : string.Empty, expected, StringComparison.Ordinal))
                return false;
            return Write(bytes, replace: existed);
        }
    }

    internal static byte[] Encode(string markdown)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        if (markdown.Length > MaximumUtf8Bytes || markdown.Contains('\0') || Utf8.GetByteCount(markdown) > MaximumUtf8Bytes)
            throw new InvalidDataException("记忆文档必须是 48 KiB 以内的 UTF-8 文本。");
        return Utf8.GetBytes(markdown);
    }

    internal static string Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith("\uFEFF"u8)) bytes = bytes[3..];
        if (bytes.Length > MaximumUtf8Bytes || bytes.Contains((byte)0))
            throw new InvalidDataException("记忆文档必须是 48 KiB 以内的 UTF-8 文本。");
        return Utf8.GetString(bytes);
    }

    private static string ReadCurrent() => CheckFile(FilePath) ? ReadVerified() : string.Empty;

    private static string ReadVerified()
    {
        using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var length = stream.Length;
        if (length > MaximumUtf8Bytes + 3) throw new InvalidDataException("记忆文档超过 48 KiB。");
        var bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        return Decode(bytes);
    }

    private static bool Write(byte[] bytes, bool replace)
    {
        var pending = Path.Combine(StateDirectory, ".arior-memory-" + Guid.NewGuid().ToString("N") + ".tmp");
        var pendingCreated = false;
        try
        {
            using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                pendingCreated = true;
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            CheckDirectory();
            if (!CheckFile(pending)) throw new IOException("无法保存记忆文档。");
            if (replace)
            {
                if (!CheckFile(FilePath)) throw new IOException("记忆文档已移动。");
                File.Replace(pending, FilePath, destinationBackupFileName: null);
            }
            else
            {
                try { File.Move(pending, FilePath); }
                catch (IOException) when (CheckFile(FilePath)) { return false; }
            }
            pendingCreated = false;
            if (!CheckFile(FilePath) || !string.Equals(ReadVerified(), Decode(bytes), StringComparison.Ordinal))
                throw new IOException("记忆文档保存后未能验证。");
            return true;
        }
        finally
        {
            if (pendingCreated)
            {
                try
                {
                    CheckDirectory();
                    if (CheckFile(pending)) File.Delete(pending);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
                { /* An unexpected path is left untouched. */ }
            }
        }
    }

    private static void CheckDirectory()
    {
        const FileAttributes directory = FileAttributes.Directory | FileAttributes.ReparsePoint;
        if ((File.GetAttributes(FixedRuntimeLayout.ProductionRoot) & directory) != FileAttributes.Directory ||
            !WindowsAcl.Inspect(FixedRuntimeLayout.ProductionRoot).IsAcceptable ||
            (File.GetAttributes(DataDirectory) & directory) != FileAttributes.Directory ||
            !WindowsAcl.InspectManagedChild(DataDirectory).IsAcceptable ||
            (File.GetAttributes(StateDirectory) & directory) != FileAttributes.Directory ||
            !WindowsAcl.InspectManagedChild(StateDirectory).IsAcceptable)
            throw new InvalidDataException("记忆文档所在目录未通过权限检查。");
    }

    private static bool CheckFile(string path)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 ||
            !WindowsAcl.InspectManagedChild(path).IsAcceptable)
            throw new InvalidDataException("记忆文档未通过权限检查。");
        return true;
    }
}
