using System.IO;
using System.Text.Json;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Security;

namespace QqAiAssistant.App.Services;

/// <summary>Non-content run metadata only, for verifying explicitly requested desktop initialization.</summary>
internal sealed record MemoryInitializationReceiptState(
    Guid LaunchId, int ProcessId, DateTimeOffset RequestedAtUtc, DateTimeOffset ObservedAtUtc,
    string Phase, bool RunObserved, int VisibleGroups, int BackgroundGroups, int CompleteGroups,
    int UpdatedGroups, long ObservedReadMessages, long ObservedArchivedMessages, string? Failure = null)
{
    public string Schema => "arior-memory-initialization/v1";
    public string Provider => "codex-cli";
    public string Model => "gpt-6-astra";
    public string ReasoningEffort => "xhigh";
    public string Operation { get; init; } = "initialize";
    public int TargetGroups { get; init; }
    public int FinishedTargetGroups { get; init; }
    public int FailedTargetGroups { get; init; }
}

internal sealed class MemoryInitializationReceipt
{
    private const string DataDirectory = FixedRuntimeLayout.ProductionRoot + @"\Data";
    private const string StateDirectory = DataDirectory + @"\State";
    internal const string FilePath = StateDirectory + @"\memory-initialization-status.json";
    private readonly Lock _sync = new();
    private DateTimeOffset _lastObserved;
    private bool _terminal;

    internal static byte[] Serialize(MemoryInitializationReceiptState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.LaunchId == Guid.Empty || state.ProcessId < 1 || state.RequestedAtUtc == default ||
            state.ObservedAtUtc < state.RequestedAtUtc ||
            state.Phase is not ("waiting_for_startup" or "ready" or "reading" or "attempt_finished" or "cancelled" or "failed") ||
            state.VisibleGroups < 0 || state.BackgroundGroups < 0 || state.BackgroundGroups > state.VisibleGroups ||
            state.CompleteGroups < 0 || state.CompleteGroups > state.BackgroundGroups ||
            state.UpdatedGroups < 0 || state.UpdatedGroups > state.BackgroundGroups ||
            state.ObservedReadMessages < 0 || state.ObservedArchivedMessages < state.ObservedReadMessages ||
            state.Operation is not ("initialize" or "retry_failed_recent_week") || state.TargetGroups < 0 ||
            state.FinishedTargetGroups < 0 || state.FinishedTargetGroups > state.TargetGroups ||
            state.FailedTargetGroups < 0 || state.FailedTargetGroups > state.VisibleGroups ||
            state.Failure is not (null or "cancelled" or "startup_unavailable" or "no_visible_groups" or "initialization_failed"))
            throw new InvalidDataException("Invalid memory initialization receipt.");
        return JsonSerializer.SerializeToUtf8Bytes(state);
    }

    internal void TryWrite(MemoryInitializationReceiptState state)
    {
        lock (_sync)
        {
            string? pending = null;
            try
            {
                var bytes = Serialize(state);
                if (_terminal || state.ObservedAtUtc < _lastObserved) return;
                // Recorded only after the file is written: a failed write of the final state must not lock the receipt
                // at its last non-final phase.
                var terminal = state.Phase is "attempt_finished" or "cancelled" or "failed";
                CheckDirectory();
                var exists = CheckFile(FilePath);
                pending = Path.Combine(StateDirectory, ".memory-initialization-" + Guid.NewGuid().ToString("N") + ".tmp");
                using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    stream.Write(bytes);
                    stream.Flush(flushToDisk: true);
                }
                CheckDirectory();
                if (!CheckFile(pending)) return;
                if (exists)
                {
                    if (!CheckFile(FilePath)) return;
                    File.Replace(pending, FilePath, destinationBackupFileName: null);
                }
                else File.Move(pending, FilePath);
                pending = null;
                _lastObserved = state.ObservedAtUtc;
                _terminal = terminal;
                CheckFile(FilePath);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            { /* Optional metadata must never stop or alter the memory operation. */ }
            finally
            {
                if (pending is not null)
                {
                    try { CheckDirectory(); if (CheckFile(pending)) File.Delete(pending); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { }
                }
            }
        }
    }

    private static void CheckDirectory()
    {
        const FileAttributes mask = FileAttributes.Directory | FileAttributes.ReparsePoint;
        if ((File.GetAttributes(FixedRuntimeLayout.ProductionRoot) & mask) != FileAttributes.Directory ||
            !WindowsAcl.Inspect(FixedRuntimeLayout.ProductionRoot).IsAcceptable ||
            (File.GetAttributes(DataDirectory) & mask) != FileAttributes.Directory ||
            !WindowsAcl.InspectManagedChild(DataDirectory).IsAcceptable ||
            (File.GetAttributes(StateDirectory) & mask) != FileAttributes.Directory ||
            !WindowsAcl.InspectManagedChild(StateDirectory).IsAcceptable)
            throw new InvalidDataException("Memory receipt directory is unavailable.");
    }

    private static bool CheckFile(string path)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 ||
            !WindowsAcl.InspectManagedChild(path).IsAcceptable)
            throw new InvalidDataException("Memory receipt path is unavailable.");
        return true;
    }
}
