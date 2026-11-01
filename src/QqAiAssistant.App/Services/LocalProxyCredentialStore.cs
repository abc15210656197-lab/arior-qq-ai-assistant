using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace QqAiAssistant.App.Services;

/// <summary>Reads only the protected local loopback client key; never OAuth files or API-provider keys.</summary>
public static class LocalProxyCredentialStore
{
    private const string KeyPath = CliProxyRuntimePolicy.Root + @"\Data\State\cliproxy-client-key.dpapi";

    public static string? ReadClientKey()
    {
        byte[]? encrypted = null;
        byte[]? plaintext = null;
        try
        {
            CliProxyRuntimePolicy.AssertManagedPath(KeyPath);
            using var input = new FileStream(KeyPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length is < 32 or > 4096) throw new InvalidDataException();
            encrypted = new byte[checked((int)input.Length)];
            input.ReadExactly(encrypted);
            plaintext = Unprotect(encrypted);
            if (!IsValidDecodedKey(plaintext)) throw new CryptographicException();
            return Encoding.UTF8.GetString(plaintext);
        }
        catch (Exception)
        {
            // No paths, native error text, encrypted bytes or key fragments are propagated.
            throw new CliProxyRuntimeException("本机AI连接密钥无法解锁；请检查同一Windows用户及代理配置。没有读取其他凭据。");
        }
        finally
        {
            if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext);
            if (encrypted is not null) CryptographicOperations.ZeroMemory(encrypted);
        }
    }

    public static bool IsValidDecodedKey(ReadOnlySpan<byte> value)
    {
        if (value.Length != 64) return false;
        foreach (var item in value)
            if (item is not (>= (byte)'0' and <= (byte)'9' or >= (byte)'A' and <= (byte)'F')) return false;
        return true;
    }

    private static byte[] Unprotect(byte[] encrypted)
    {
        var input = new DataBlob { Length = encrypted.Length, Data = Marshal.AllocHGlobal(encrypted.Length) };
        var output = default(DataBlob);
        Marshal.Copy(encrypted, 0, input.Data, encrypted.Length);
        try
        {
            // CRYPTPROTECT_UI_FORBIDDEN; default current-user protection, never machine-wide.
            if (!CryptUnprotectData(ref input, 0, 0, 0, 0, 1, out output) || output.Length is < 1 or > 4096)
                throw new CryptographicException();
            var bytes = new byte[output.Length];
            Marshal.Copy(output.Data, bytes, 0, bytes.Length);
            return bytes;
        }
        finally
        {
            for (var index = 0; index < input.Length; index++) Marshal.WriteByte(input.Data, index, 0);
            Marshal.FreeHGlobal(input.Data);
            if (output.Data != 0)
            {
                for (var index = 0; index < output.Length; index++) Marshal.WriteByte(output.Data, index, 0);
                _ = LocalFree(output.Data);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct DataBlob { internal int Length; internal nint Data; }
    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob input, nint description, nint entropy,
        nint reserved, nint prompt, int flags, out DataBlob output);
    [DllImport("kernel32.dll")] private static extern nint LocalFree(nint memory);
}
