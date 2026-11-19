using System.IO;
using System.Globalization;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services;

/// <summary>Fixed user-facing causes. Never exposes arbitrary exception or provider content.</summary>
internal static class StoragePreparationFailure
{
    internal static string DescribeCapacity(long availableBytes) => "D 盘可用空间 " +
        (availableBytes / (double)StoragePressurePolicy.OneGiB).ToString("F2", CultureInfo.InvariantCulture) +
        " GiB，至少需要 5 GiB。";

    /// <summary>Startup stopped only because the drive is short of space; cleanup can resolve it.</summary>
    internal static bool IsCapacity(Exception exception) =>
        exception is StoragePreflightException storage && storage.Message.Contains(" GiB free.", StringComparison.Ordinal);

    internal static string Describe(Exception exception)
    {
        if (exception is StoragePreflightException storage)
        {
            if (IsCapacity(exception))
            {
                try { return DescribeCapacity(new DriveInfo("D").AvailableFreeSpace); }
                catch { return "D 盘可用空间不足 5 GiB。"; }
            }
            if (storage.Message.Contains("ACL", StringComparison.OrdinalIgnoreCase) ||
                storage.Message.Contains("owner", StringComparison.OrdinalIgnoreCase))
                return "D 盘助手目录的访问权限检查未通过；需要修复该目录权限后重试。";
            if (storage.Message.Contains("reparse", StringComparison.OrdinalIgnoreCase))
                return "D 盘助手目录包含不允许的链接目录；路径检查未通过。";
            if (storage.Message.Contains("drive", StringComparison.OrdinalIgnoreCase))
                return "D 盘未就绪或磁盘格式、健康检查未通过，请检查磁盘后重试。";
            return "D 盘助手目录的读取或原子写入检查未通过，请检查目录后重试。";
        }
        if (exception is UnauthorizedAccessException) return "助手目录访问被拒绝，请检查 D 盘目录权限后重试。";
        if (exception is FileNotFoundException or DirectoryNotFoundException) return "助手所需的本地文件缺失，请修复安装后重试。";
        if (exception is InvalidDataException) return "本地资料或固定版本文件校验未通过，请修复安装后重试。";
        if (exception is IOException) return "本地文件读取或写入失败；请检查磁盘及文件占用后重试。";
        return "本地准备未能完成，请重试；若仍失败，可检查运行诊断。";
    }
}
