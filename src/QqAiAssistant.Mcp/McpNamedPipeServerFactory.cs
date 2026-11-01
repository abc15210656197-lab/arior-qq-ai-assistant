using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace QqAiAssistant.Mcp;

internal static class McpNamedPipeServerFactory
{
    // CurrentUserOnly's managed Windows constructor applies an owner DACL but
    // does not set PIPE_REJECT_REMOTE_CLIENTS. Set that flag at creation, not
    // after a remote client has already obtained a handle.
    private const uint PipeRejectRemoteClients = 0x00000008;
    private const uint PipeAccessDuplex = 0x00000003;
    private const uint FileFlagOverlapped = 0x40000000;

    internal static NamedPipeServerStream Create(string pipeName, int maximumInstances)
    {
        if (OperatingSystem.IsWindows()) return CreateWindows(pipeName, maximumInstances);
        return new NamedPipeServerStream(pipeName, PipeDirection.InOut, maximumInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 4096, 4096);
    }

    [SupportedOSPlatform("windows")]
    private static NamedPipeServerStream CreateWindows(string pipeName, int maximumInstances)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User?.Value ?? throw new UnauthorizedAccessException("The local user identity is unavailable.");
        var owner = identity.Owner?.Value ?? throw new UnauthorizedAccessException("The local owner identity is unavailable.");
        // Match the owner checked by the CurrentUserOnly client, but grant access
        // only to the actual user SID, not an elevated token's owner group.
        var descriptorText = $"O:{owner}D:P(D;;GA;;;NU)(A;;GA;;;{user})";
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(descriptorText, 1, out var descriptor, out _))
            throw new IOException("The protected local pipe descriptor could not be created.");
        try
        {
            var attributes = new SecurityAttributes
            {
                Length = Marshal.SizeOf<SecurityAttributes>(),
                SecurityDescriptor = descriptor,
                InheritHandle = false
            };
            var handle = CreateNamedPipeW(@"\\.\pipe\" + pipeName, PipeAccessDuplex | FileFlagOverlapped,
                PipeRejectRemoteClients, checked((uint)maximumInstances), 4096, 4096, 0, ref attributes);
            if (handle.IsInvalid)
            {
                handle.Dispose();
                throw new IOException("The protected local read pipe could not be opened.");
            }
            try
            {
                return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, handle);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }
        finally
        {
            _ = LocalFree(descriptor);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public nint SecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)] public bool InheritHandle;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string descriptor, uint revision, out nint securityDescriptor, out uint descriptorSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafePipeHandle CreateNamedPipeW(string name, uint openMode, uint pipeMode,
        uint maximumInstances, uint outputBufferBytes, uint inputBufferBytes, uint defaultTimeout,
        ref SecurityAttributes securityAttributes);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint LocalFree(nint memory);
}
