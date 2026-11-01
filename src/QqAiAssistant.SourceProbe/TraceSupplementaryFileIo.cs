namespace QqAiAssistant.SourceProbe;

/// <summary>Fixed typed FileIO callbacks verified in TraceEvent 3.2.8 metadata.</summary>
internal enum TraceSupplementaryFileIoKind
{
    DirectoryEnumeration = 72,
    Flush = 73,
    QueryInfo = 74,
    FileSystemControl = 75,
    OperationEnd = 76,
    DirectoryNotify = 77,
}

/// <summary>
/// Numeric callback counts only. In particular, OperationEnd status is not read
/// or used as proof that an earlier write succeeded. FSControl is not a whitelist
/// of safe control codes: every observed control remains a potential mutation.
/// </summary>
internal static class TraceSupplementaryFileIo
{
    public static bool MayMutate(TraceSupplementaryFileIoKind kind) => kind switch
    {
        TraceSupplementaryFileIoKind.Flush or TraceSupplementaryFileIoKind.FileSystemControl => true,
        TraceSupplementaryFileIoKind.DirectoryEnumeration or TraceSupplementaryFileIoKind.QueryInfo or
            TraceSupplementaryFileIoKind.OperationEnd or TraceSupplementaryFileIoKind.DirectoryNotify => false,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public static void Count(LoginTraceReport report, TraceSupplementaryFileIoKind kind)
    {
        switch (kind)
        {
            case TraceSupplementaryFileIoKind.DirectoryEnumeration: report.DirectoryEnumerationOperations++; break;
            case TraceSupplementaryFileIoKind.Flush: report.FlushOperations++; break;
            case TraceSupplementaryFileIoKind.QueryInfo: report.QueryInfoOperations++; break;
            case TraceSupplementaryFileIoKind.FileSystemControl: report.FileSystemControlOperations++; break;
            case TraceSupplementaryFileIoKind.OperationEnd: report.OperationEndEvents++; break;
            case TraceSupplementaryFileIoKind.DirectoryNotify: report.DirectoryNotifyOperations++; break;
            default: throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }
}
