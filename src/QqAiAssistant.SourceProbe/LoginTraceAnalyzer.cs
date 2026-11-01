using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.SourceProbe;

/// <summary>
/// Three streaming ETL passes; no TraceLog/ETLX, XML export, command lines,
/// message-file reads, login inference, or approval-marker creation.
/// </summary>
internal static class LoginTraceAnalyzer
{
    private const string TraceRoot = @"D:\QQ-AI-Assistant\Temp\login-path-traces\";
    private const int MaximumFileNameEntries = 9750;
    private const int MaximumOutputPaths = 200;
    private const int MaximumThreads = 32768;
    private const long MaximumEventsPerPass = 100_000_000;
    private static readonly Guid ClassicFileProvider = new("90cbdc39-4a3e-11d1-84f4-0000f80464e3");
    private static readonly Guid ModernFileProvider = new("edd08927-9cc4-4e65-b970-c2560fb5c289");

    public static LoginTraceReport Analyze(string tracePath, int rootPid)
    {
        var report = new LoginTraceReport();
        try
        {
            if (rootPid <= 0 || tracePath.Length > 1024 || !Path.IsPathFullyQualified(tracePath)) throw new ArgumentException();
            var path = Path.GetFullPath(tracePath);
            if (!path.StartsWith(TraceRoot, StringComparison.OrdinalIgnoreCase) ||
                !Path.GetExtension(path).Equals(".etl", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException();
            WindowsStorageProbe.ValidateReadOnlyManagedPath(Path.GetDirectoryName(path)!);
            if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new ArgumentException();
            using var readGuard = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (readGuard.Length is <= 0 or > 8L * 1024 * 1024 * 1024) throw new ArgumentException();
            using var timeLimit = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            var processes = new TraceProcessCatalog();
            var pathMapper = new TracePathMapper();
            using (var source = new ETWTraceEventSource(path))
            {
                var kernel = CreateKernelParser(source);
                kernel.ProcessStart += data => ObserveProcessEvent(report, processes, TraceProcessEventKind.Start,
                    data.ProcessID, data.ParentID, data.TimeStampRelativeMSec, rootPid);
                kernel.ProcessDCStart += data => ObserveProcessEvent(report, processes, TraceProcessEventKind.StartRundown,
                    data.ProcessID, data.ParentID, data.TimeStampRelativeMSec, rootPid);
                kernel.ProcessStop += data => ObserveProcessEvent(report, processes, TraceProcessEventKind.Stop,
                    data.ProcessID, data.ParentID, data.TimeStampRelativeMSec, rootPid);
                kernel.ProcessDCStop += data => ObserveProcessEvent(report, processes, TraceProcessEventKind.EndRundown,
                    data.ProcessID, data.ParentID, data.TimeStampRelativeMSec, rootPid);
                kernel.SysConfigVolumeMapping += data => pathMapper.Add(data.NtPath, data.DosPath, true);
                var processed = ProcessBounded(source, timeLimit.Token, report);
                report.ProcessCatalogLimitEvents = processes.LimitEvents;
                report.VolumeMappingLimitEvents = pathMapper.MappingLimitEvents;
                if (!processed) return report;
            }
            report.ProcessCatalogLimitEvents = processes.LimitEvents;
            if (!processes.SelectTree(rootPid))
            {
                report.RootProcessInstances = processes.RootInstances;
                report.Status = processes.RootInstances == 0
                    ? report.RootPidObservedOnlyInEndRundown ? "root-observed-only-at-end-no-lifetime-attribution" : "root-process-not-observed"
                    : "root-pid-reused-or-ambiguous";
                return report;
            }
            report.RootProcessInstances = processes.RootInstances;
            report.TreeProcessInstances = processes.TreeInstances;
            report.RootWasRundownOnly = processes.RootWasRundownOnly;
            var references = new TargetTraceFileReferences(MaximumFileNameEntries);
            if (!CollectTargetFileReferences(path, processes, references, timeLimit.Token, report)) return report;
            AnalyzeFileOperations(path, processes, pathMapper, references, timeLimit.Token, report);
            report.VolumeMappingLimitEvents = pathMapper.MappingLimitEvents;
            if (report.Completed) report.Status = "bounded-startup-observations-not-login-path-acceptance";
        }
        catch (Exception)
        {
            // Never print an ETL exception or payload; it may contain unrelated
            // process metadata, local paths, or identifying account information.
            report.Completed = false;
            report.Status = "analysis-failed-no-sensitive-error-details";
        }
        return report;
    }

    /// <summary>
    /// Pure event routing shared with synthetic tests. DCEnd/DCStop is an
    /// end-of-session snapshot, not a process start or exit. An endpoint-only
    /// observation must never invent the PID's earlier lifetime or descendants.
    /// </summary>
    internal static void ObserveProcessEvent(LoginTraceReport report, TraceProcessCatalog processes,
        TraceProcessEventKind kind, int pid, int parentPid, double time, int rootPid)
    {
        switch (kind)
        {
            case TraceProcessEventKind.Start:
                report.ProcessStartEvents++;
                processes.Start(pid, parentPid, time, false);
                break;
            case TraceProcessEventKind.StartRundown:
                report.ProcessStartRundownEvents++;
                processes.Start(pid, parentPid, time, true);
                break;
            case TraceProcessEventKind.Stop:
                report.ProcessStopEvents++;
                processes.Stop(pid, time);
                break;
            case TraceProcessEventKind.EndRundown:
                report.ProcessEndRundownEvents++;
                if (pid == rootPid) report.RootPidObservedInEndRundown = true;
                return; // Deliberately no catalog.Start or catalog.Stop.
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
        if (pid == rootPid) report.RootPidObservedInOtherProcessEvents = true;
    }

    private static KernelTraceEventParser CreateKernelParser(ETWTraceEventSource source)
    {
        // Microsoft's default historical filename/thread tracking is unbounded.
        // Disable it and keep our own bounded maps instead.
        var parser = new KernelTraceEventParser(source, KernelTraceEventParser.ParserTrackingOptions.None);
        parser.KernelPathToUserPathMapper = path => path;
        return parser;
    }

    private static bool ProcessBounded(ETWTraceEventSource source, CancellationToken token, LoginTraceReport report)
    {
        report.StreamingPassesStarted++;
        long events = 0;
        source.AllEvents += _ =>
        {
            if (++events < MaximumEventsPerPass) return;
            report.EventLimitReached = true;
            source.StopProcessing();
        };
        using var registration = token.Register(source.StopProcessing);
        var processed = source.Process();
        report.DroppedEvents = Math.Max(report.DroppedEvents, Math.Max(0, source.EventsLost));
        if (processed && !token.IsCancellationRequested && !report.EventLimitReached)
        {
            report.StreamingPassesCompleted++;
            return true;
        }
        report.Status = token.IsCancellationRequested ? "analysis-time-limit" : "analysis-event-limit-or-interrupted";
        report.Completed = false;
        return false;
    }

    private static bool CollectTargetFileReferences(string path, TraceProcessCatalog processes,
        TargetTraceFileReferences references, CancellationToken token, LoginTraceReport report)
    {
        var threads = new TraceThreadOwners(MaximumThreads);
        using var source = new ETWTraceEventSource(path);
        var kernel = CreateKernelParser(source);
        void Reference(TraceEvent data, ulong fileKey)
        {
            var pid = threads.Owner(data.ProcessID, data.ThreadID);
            if (!processes.Contains(pid, data.TimeStampRelativeMSec)) return;
            report.TargetReferenceOperations++;
            if (fileKey == 0) report.TargetReferenceZeroFileKeyOperations++;
            references.Add(fileKey);
        }
        kernel.ThreadStartGroup += data => threads.Start(data.ThreadID, data.ProcessID);
        kernel.ThreadStop += data => threads.Stop(data.ThreadID);
        kernel.FileIOWrite += data => Reference(data, data.FileKey);
        kernel.FileIODelete += data => Reference(data, data.FileKey);
        kernel.FileIORename += data => Reference(data, data.FileKey);
        kernel.FileIOSetInfo += data => Reference(data, data.FileKey);
        kernel.FileIOFlush += data => Reference(data, data.FileKey);
        kernel.FileIOFSControl += data => Reference(data, data.FileKey);
        // No names or payload strings are retained in the reference pass.
        // Unknown events are not classified as safe merely for being absent here.
        report.ReferencePassCompleted = ProcessBounded(source, token, report);
        report.ReferencedFileKeys = references.Count;
        report.FileKeyReferenceLimitEvents = references.LimitEvents;
        report.ReferencePassThreadMapEvictions = threads.Evictions;
        return report.ReferencePassCompleted;
    }

    private static void AnalyzeFileOperations(string path, TraceProcessCatalog processes, TracePathMapper mapper,
        TargetTraceFileReferences references, CancellationToken token, LoginTraceReport report)
    {
        var names = new TargetTraceFileNames(references, MaximumFileNameEntries);
        var threads = new TraceThreadOwners(MaximumThreads);
        var unknown = new TraceUnhandledFileIoCounter();
        var output = new Dictionary<string, TraceOutsideDPath>(StringComparer.OrdinalIgnoreCase);
        using var source = new ETWTraceEventSource(path);
        var kernel = CreateKernelParser(source);

        int Owner(TraceEvent data) => threads.Owner(data.ProcessID, data.ThreadID);
        void Operation(TraceEvent data, string kind, string? name, bool mayMutate)
        {
            var pid = Owner(data);
            if (pid <= 0) { report.UnattributedOperationEventsAllProcesses++; return; }
            if (!processes.Contains(pid, data.TimeStampRelativeMSec)) return;
            switch (kind)
            {
                case "write": report.WriteOperations++; break;
                case "createOrOpen": report.CreateOrOpenOperations++; break;
                case "delete": report.DeleteOperations++; break;
                case "rename": report.RenameOperations++; report.RenameDestinationUnresolved++; break;
                case "setInfo": report.SetInfoOperations++; break;
                case "flush": TraceSupplementaryFileIo.Count(report, TraceSupplementaryFileIoKind.Flush); break;
                case "fsControl": TraceSupplementaryFileIo.Count(report, TraceSupplementaryFileIoKind.FileSystemControl); break;
            }
            if (kind == "createOrOpen" && mayMutate) report.CreateDispositionMayMutateOperations++;
            if (name is null) { report.UnmappedNameOperationsInTree++; return; }
            var mapped = mapper.Map(name);
            if (mapped.NonFileSystem) { report.NonFileSystemOperationsInTree++; return; }
            if (mapped.Path is null) { report.UnmappedVolumeOrPathOperationsInTree++; return; }
            if (mapped.CurrentMachineFallback) report.CurrentDeviceMapFallbackOperationsInTree++;
            if (!mayMutate) return;
            report.PotentialMutationOperations++;
            if (mapped.Path.StartsWith(@"D:\", StringComparison.OrdinalIgnoreCase)) { report.MappedDMutationOperations++; return; }
            report.MappedNonDMutationOperations++;
            var sanitized = TracePathMapper.Sanitize(mapped.Path);
            if (!output.TryGetValue(sanitized, out var entry))
            {
                if (output.Count >= MaximumOutputPaths) { report.OutputPathLimitEvents++; return; }
                output[sanitized] = entry = new TraceOutsideDPath(sanitized);
            }
            entry.Operations++;
            switch (kind)
            {
                case "write": entry.WriteOperations++; break;
                case "createOrOpen": entry.CreateDispositionMayMutateOperations++; break;
                case "delete": entry.DeleteOperations++; break;
                case "rename": entry.RenameOperations++; break;
                case "setInfo": entry.SetInfoOperations++; break;
                case "flush": entry.FlushOperations++; break;
                case "fsControl": entry.FileSystemControlOperations++; break;
            }
        }

        void CountSupplementary(TraceEvent data, TraceSupplementaryFileIoKind kind)
        {
            var pid = Owner(data);
            if (pid <= 0) { report.UnattributedSupplementaryFileIoEventsAllProcesses++; return; }
            if (processes.Contains(pid, data.TimeStampRelativeMSec)) TraceSupplementaryFileIo.Count(report, kind);
        }

        kernel.ThreadStartGroup += data => threads.Start(data.ThreadID, data.ProcessID);
        kernel.ThreadStop += data => threads.Stop(data.ThreadID);
        kernel.FileIOName += data => { if (references.Contains(data.FileKey)) names.RememberFileKey(data.FileKey, data.FileName); };
        kernel.FileIOFileCreate += data => { if (references.Contains(data.FileKey)) names.RememberFileKey(data.FileKey, data.FileName); };
        kernel.FileIOFileRundown += data => { if (references.Contains(data.FileKey)) names.RememberFileKey(data.FileKey, data.FileName); };
        kernel.FileIOFileDelete += data => names.RemoveFileKey(data.FileKey);
        kernel.FileIOCleanup += data => names.RemoveFileObject(data.FileObject);
        kernel.FileIOClose += data => names.RemoveFileObject(data.FileObject);
        kernel.FileIORead += _ => { }; // Known non-mutation, not an unhandled write.
        kernel.FileIOCreate += data =>
        {
            var inTree = processes.Contains(Owner(data), data.TimeStampRelativeMSec);
            var name = inTree ? data.FileName : null;
            names.ObserveCreate(data.FileObject, name, inTree);
            var disposition = (int)data.CreateDisposition;
            var mayMutate = disposition is 0 or 2 or 3 or 4 or 5 || ((int)data.CreateOptions & 0x1000) != 0;
            Operation(data, "createOrOpen", name, mayMutate);
        };
        kernel.FileIOWrite += data => Operation(data, "write", names.Resolve(data.FileKey, data.FileObject), true);
        kernel.FileIODelete += data => Operation(data, "delete", names.Resolve(data.FileKey, data.FileObject), true);
        kernel.FileIORename += data => Operation(data, "rename", names.Resolve(data.FileKey, data.FileObject), true);
        kernel.FileIOSetInfo += data => Operation(data, "setInfo", names.Resolve(data.FileKey, data.FileObject), true);
        kernel.FileIOFlush += data => Operation(data, "flush", names.Resolve(data.FileKey, data.FileObject),
            TraceSupplementaryFileIo.MayMutate(TraceSupplementaryFileIoKind.Flush));
        kernel.FileIOFSControl += data => Operation(data, "fsControl", names.Resolve(data.FileKey, data.FileObject),
            TraceSupplementaryFileIo.MayMutate(TraceSupplementaryFileIoKind.FileSystemControl));
        // These typed callbacks retain counts, not directory names, query payloads,
        // notification payloads, IRP pointers, or completion status values.
        kernel.FileIODirEnum += data => CountSupplementary(data, TraceSupplementaryFileIoKind.DirectoryEnumeration);
        kernel.FileIOQueryInfo += data => CountSupplementary(data, TraceSupplementaryFileIoKind.QueryInfo);
        kernel.FileIOOperationEnd += data => CountSupplementary(data, TraceSupplementaryFileIoKind.OperationEnd);
        kernel.FileIODirNotify += data => CountSupplementary(data, TraceSupplementaryFileIoKind.DirectoryNotify);
        source.UnhandledEvents += data =>
        {
            if (data.ProviderGuid != ClassicFileProvider && data.ProviderGuid != ModernFileProvider && data.TaskGuid != ClassicFileProvider) return;
            var inTree = processes.Contains(Owner(data), data.TimeStampRelativeMSec);
            report.UnhandledFileIoEventsAllProcesses++;
            if (inTree) report.UnhandledFileIoEventsInTree++;
            try
            {
                unknown.Observe(new TraceUnhandledFileIoKind(data.ProviderGuid, data.TaskGuid,
                    checked((ushort)data.ID), checked((byte)data.Opcode)), inTree);
            }
            catch (OverflowException)
            {
                // Never truncate an unknown identifier into a different kind or
                // expose the original event/payload when conversion is invalid.
                report.UnhandledFileIoMetadataConversionFailures++;
                source.StopProcessing();
            }
        };
        report.Completed = ProcessBounded(source, token, report);
        if (report.UnhandledFileIoMetadataConversionFailures != 0)
        {
            report.Completed = false;
            report.Status = "unhandled-event-metadata-out-of-range";
        }
        report.DroppedEvents = Math.Max(report.DroppedEvents, Math.Max(0, source.EventsLost));
        report.FileNameMapEvictions = names.Evictions;
        report.ThreadMapEvictions = threads.Evictions;
        report.UnhandledFileIoKindOverflowAllEvents = unknown.OverflowAllEvents;
        report.UnhandledFileIoKindOverflowTreeEvents = unknown.OverflowTreeEvents;
        report.UnhandledFileIoKinds = unknown.Snapshot();
        report.NonDPaths = output.Values.OrderBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase).ToArray();
    }
}

internal sealed class LoginTraceReport
{
    public string Mode => "bounded-local-etl-file-operation-diagnostic";
    public string TraceEventVersion => "3.2.8";
    public string Status { get; set; } = "not-analyzed";
    public bool Completed { get; set; }
    public bool LoginObserved => false;
    public bool PathsVerified => false;
    public bool CompletenessAsserted => false;
    public string OperationMeaning => "observed-operation-attempts-not-successful-writes;create-includes-open;flush-and-fscontrol-potential-mutations;operation-end-not-success-proof;rename-destination-not-available";
    public int MaximumRetainedPathEntries => 10000;
    public int MaximumReferencedFileKeys => 9750;
    public int StreamingPassesStarted { get; set; }
    public int StreamingPassesCompleted { get; set; }
    public bool ReferencePassCompleted { get; set; }
    public int ReferencedFileKeys { get; set; }
    public long TargetReferenceOperations { get; set; }
    public long TargetReferenceZeroFileKeyOperations { get; set; }
    public long FileKeyReferenceLimitEvents { get; set; }
    public long ReferencePassThreadMapEvictions { get; set; }
    public int RootProcessInstances { get; set; }
    public int TreeProcessInstances { get; set; }
    public bool RootWasRundownOnly { get; set; }
    public long ProcessStartEvents { get; set; }
    public long ProcessStartRundownEvents { get; set; }
    public long ProcessStopEvents { get; set; }
    public long ProcessEndRundownEvents { get; set; }
    public bool RootPidObservedInEndRundown { get; internal set; }
    public bool RootPidObservedOnlyInEndRundown => RootPidObservedInEndRundown && !RootPidObservedInOtherProcessEvents;
    internal bool RootPidObservedInOtherProcessEvents { get; set; }
    public long DroppedEvents { get; set; }
    public bool EventLimitReached { get; set; }
    public long ProcessCatalogLimitEvents { get; set; }
    public long VolumeMappingLimitEvents { get; set; }
    public long FileNameMapEvictions { get; set; }
    public long ThreadMapEvictions { get; set; }
    public long OutputPathLimitEvents { get; set; }
    public long UnattributedOperationEventsAllProcesses { get; set; }
    public long UnattributedSupplementaryFileIoEventsAllProcesses { get; set; }
    public long UnhandledFileIoEventsAllProcesses { get; set; }
    public long UnhandledFileIoEventsInTree { get; set; }
    public int MaximumUnhandledFileIoKinds => TraceUnhandledFileIoCounter.MaximumKinds;
    public long UnhandledFileIoKindOverflowAllEvents { get; set; }
    public long UnhandledFileIoKindOverflowTreeEvents { get; set; }
    public long UnhandledFileIoMetadataConversionFailures { get; set; }
    public IReadOnlyList<TraceUnhandledFileIoCount> UnhandledFileIoKinds { get; set; } = [];
    public long WriteOperations { get; set; }
    public long CreateOrOpenOperations { get; set; }
    public long CreateDispositionMayMutateOperations { get; set; }
    public long DeleteOperations { get; set; }
    public long RenameOperations { get; set; }
    public long SetInfoOperations { get; set; }
    public long DirectoryEnumerationOperations { get; set; }
    public long FlushOperations { get; set; }
    public long QueryInfoOperations { get; set; }
    public long FileSystemControlOperations { get; set; }
    public long OperationEndEvents { get; set; }
    public long DirectoryNotifyOperations { get; set; }
    public long RenameDestinationUnresolved { get; set; }
    public long UnmappedNameOperationsInTree { get; set; }
    public long UnmappedVolumeOrPathOperationsInTree { get; set; }
    public long NonFileSystemOperationsInTree { get; set; }
    public long CurrentDeviceMapFallbackOperationsInTree { get; set; }
    public long PotentialMutationOperations { get; set; }
    public long MappedDMutationOperations { get; set; }
    public long MappedNonDMutationOperations { get; set; }
    public IReadOnlyList<TraceOutsideDPath> NonDPaths { get; set; } = [];
}

internal enum TraceProcessEventKind { Start, StartRundown, Stop, EndRundown }

internal sealed class TraceOutsideDPath(string path)
{
    public string Path { get; } = path;
    public long Operations { get; set; }
    public long WriteOperations { get; set; }
    public long CreateDispositionMayMutateOperations { get; set; }
    public long DeleteOperations { get; set; }
    public long RenameOperations { get; set; }
    public long SetInfoOperations { get; set; }
    public long FlushOperations { get; set; }
    public long FileSystemControlOperations { get; set; }
}
