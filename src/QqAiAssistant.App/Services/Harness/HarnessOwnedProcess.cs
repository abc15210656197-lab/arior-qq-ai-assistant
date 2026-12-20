using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace QqAiAssistant.App.Services.Harness;

/// <summary>An unnamed, non-inheritable job owns only the process created with its atomic job-list attribute.</summary>
internal sealed class HarnessOwnedProcess : IDisposable
{
    private readonly SafeFileHandle _job;
    internal Process Process { get; }
    internal StreamWriter StandardInput { get; }
    internal StreamReader StandardOutput { get; }
    internal StreamReader StandardError { get; }

    private HarnessOwnedProcess(SafeFileHandle job, Process process, SafeFileHandle input, SafeFileHandle output, SafeFileHandle error)
    {
        _job = job; Process = process;
        StandardInput = new(new FileStream(input, FileAccess.Write), new UTF8Encoding(false));
        StandardOutput = new(new FileStream(output, FileAccess.Read), new UTF8Encoding(false, true));
        StandardError = new(new FileStream(error, FileAccess.Read), new UTF8Encoding(false, false));
    }

    internal static HarnessOwnedProcess Start(ProcessStartInfo info)
    {
        var job = Native.CreateJobObject(IntPtr.Zero, null);
        SafeFileHandle? inputRead = null, inputWrite = null, outputRead = null, outputWrite = null, errorRead = null, errorWrite = null;
        IntPtr attributes = IntPtr.Zero, handles = IntPtr.Zero, jobs = IntPtr.Zero, environment = IntPtr.Zero;
        var environmentBytes = 0;
        var attributesInitialized = false;
        var created = new Native.ProcessInformation();
        Process? retained = null;
        try
        {
            if (job.IsInvalid) throw new Win32Exception();
            var limits = new Native.ExtendedLimits();
            limits.Basic.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            if (!Native.SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<Native.ExtendedLimits>())) throw new Win32Exception();
            var security = new Native.SecurityAttributes { Length = Marshal.SizeOf<Native.SecurityAttributes>(), InheritHandle = 1 };
            if (!Native.CreatePipe(out inputRead, out inputWrite, ref security, 0) ||
                !Native.CreatePipe(out outputRead, out outputWrite, ref security, 0) ||
                !Native.CreatePipe(out errorRead, out errorWrite, ref security, 0)) throw new Win32Exception();
            foreach (var parent in new[] { inputWrite, outputRead, errorRead })
                if (!Native.SetHandleInformation(parent, 1, 0)) throw new Win32Exception();
            nuint size = 0;
            _ = Native.InitializeProcThreadAttributeList(IntPtr.Zero, 2, 0, ref size);
            attributes = Marshal.AllocHGlobal(checked((int)size));
            if (!Native.InitializeProcThreadAttributeList(attributes, 2, 0, ref size)) throw new Win32Exception();
            attributesInitialized = true;
            handles = Marshal.AllocHGlobal(3 * IntPtr.Size);
            Marshal.WriteIntPtr(handles, 0, inputRead.DangerousGetHandle());
            Marshal.WriteIntPtr(handles, IntPtr.Size, outputWrite.DangerousGetHandle());
            Marshal.WriteIntPtr(handles, 2 * IntPtr.Size, errorWrite.DangerousGetHandle());
            jobs = Marshal.AllocHGlobal(IntPtr.Size); Marshal.WriteIntPtr(jobs, job.DangerousGetHandle());
            if (!Native.UpdateProcThreadAttribute(attributes, 0, (nuint)0x20002, handles, (nuint)(3 * IntPtr.Size), IntPtr.Zero, IntPtr.Zero) ||
                !Native.UpdateProcThreadAttribute(attributes, 0, (nuint)0x2000d, jobs, (nuint)IntPtr.Size, IntPtr.Zero, IntPtr.Zero)) throw new Win32Exception();
            var startup = new Native.StartupInfoEx
            {
                Startup = new Native.StartupInfo { Size = Marshal.SizeOf<Native.StartupInfoEx>(), Flags = 0x100,
                    StandardInput = inputRead.DangerousGetHandle(), StandardOutput = outputWrite.DangerousGetHandle(), StandardError = errorWrite.DangerousGetHandle() },
                Attributes = attributes
            };
            var block = string.Join('\0', info.Environment.OrderBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase)
                .Select(entry => entry.Key + "=" + entry.Value)) + "\0\0";
            environment = Marshal.StringToHGlobalUni(block);
            environmentBytes = checked((block.Length + 1) * sizeof(char));
            // This private engine intentionally has no command-line arguments.
            if (!Native.CreateProcess(info.FileName, new StringBuilder("\"" + info.FileName + "\""), IntPtr.Zero, IntPtr.Zero,
                true, 0x80000 | 0x08000000 | 0x400, environment, info.WorkingDirectory, ref startup, out created)) throw new Win32Exception();
            retained = Process.GetProcessById((int)created.ProcessId); _ = retained.Handle;
            var owned = new HarnessOwnedProcess(job, retained, inputWrite, outputRead, errorRead);
            inputWrite = outputRead = errorRead = null; retained = null;
            return owned;
        }
        catch
        {
            job.Dispose(); retained?.Dispose();
            inputWrite?.Dispose(); outputRead?.Dispose(); errorRead?.Dispose();
            throw;
        }
        finally
        {
            inputRead?.Dispose(); outputWrite?.Dispose(); errorWrite?.Dispose();
            if (created.Process != IntPtr.Zero) Native.CloseHandle(created.Process);
            if (created.Thread != IntPtr.Zero) Native.CloseHandle(created.Thread);
            if (attributes != IntPtr.Zero) { if (attributesInitialized) Native.DeleteProcThreadAttributeList(attributes); Marshal.FreeHGlobal(attributes); }
            if (handles != IntPtr.Zero) Marshal.FreeHGlobal(handles);
            if (jobs != IntPtr.Zero) Marshal.FreeHGlobal(jobs);
            if (environment != IntPtr.Zero)
            {
                if (environmentBytes > 0) Marshal.Copy(new byte[environmentBytes], 0, environment, environmentBytes);
                Marshal.FreeHGlobal(environment);
            }
        }
    }

    internal void Stop() => _job.Dispose();
    public void Dispose()
    {
        Stop(); StandardInput.Dispose(); StandardOutput.Dispose(); StandardError.Dispose(); Process.Dispose();
    }

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)] internal struct SecurityAttributes { internal int Length; internal IntPtr Descriptor; internal int InheritHandle; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] internal struct StartupInfo
        {
            internal int Size; internal string? Reserved, Desktop, Title;
            internal uint X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
            internal short ShowWindow, Reserved2Size; internal IntPtr Reserved2, StandardInput, StandardOutput, StandardError;
        }
        [StructLayout(LayoutKind.Sequential)] internal struct StartupInfoEx { internal StartupInfo Startup; internal IntPtr Attributes; }
        [StructLayout(LayoutKind.Sequential)] internal struct ProcessInformation { internal IntPtr Process, Thread; internal uint ProcessId, ThreadId; }
        [StructLayout(LayoutKind.Sequential)] internal struct BasicLimits
        {
            internal long PerProcessUserTimeLimit, PerJobUserTimeLimit; internal uint LimitFlags;
            internal UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize; internal uint ActiveProcessLimit;
            internal UIntPtr Affinity; internal uint PriorityClass, SchedulingClass;
        }
        [StructLayout(LayoutKind.Sequential)] internal struct IoCounters { internal ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes; }
        [StructLayout(LayoutKind.Sequential)] internal struct ExtendedLimits
        {
            internal BasicLimits Basic; internal IoCounters Io;
            internal UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] internal static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref ExtendedLimits value, uint length);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, ref SecurityAttributes security, uint size);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool SetHandleInformation(SafeFileHandle handle, uint mask, uint flags);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, uint flags, ref nuint size);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, nuint attribute, IntPtr value, nuint size, IntPtr previous, IntPtr returned);
        [DllImport("kernel32.dll")] internal static extern void DeleteProcThreadAttributeList(IntPtr list);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool CreateProcess(string application, StringBuilder command, IntPtr processAttributes, IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags, IntPtr environment, string directory, ref StartupInfoEx startup, out ProcessInformation process);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool CloseHandle(IntPtr handle);
    }
}
