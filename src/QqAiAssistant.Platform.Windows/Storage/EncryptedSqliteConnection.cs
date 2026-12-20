using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace QqAiAssistant.Platform.Windows.Storage;

/// <summary>SQLCipher v4 compatible full-page encryption using the pinned SQLite3MC build.</summary>
internal sealed class EncryptedSqliteConnection : IDisposable
{
    internal const string NativePath = @"D:\QQ-AI-Assistant\ThirdParty\SQLite3MC\2.6.1\native\dll\sqlite3mc_x64.dll";
    private const string NativeSha256 = "683927DB7E16CCA301C5F2A236830DE28C26B47F01D948F6ABF2F0D60776CE4D";
    private static readonly Lazy<SqliteApi> SharedApi = new(() => new SqliteApi());
    private readonly SqliteApi _api;
    private nint _database;

    internal EncryptedSqliteConnection(string path, ReadOnlySpan<byte> key, bool readOnly = false)
    {
        if (key.Length != 32) throw new ArgumentException("An archive key must be 256 bits.", nameof(key));
        _api = SharedApi.Value;
        var openResult = _api.Open(Utf8(path), out _database, readOnly ? 1 | 0x10000 : 2 | 4 | 0x10000, 0);
        if (openResult != 0) { Dispose(); Check(openResult); }
        try
        {
            var cipher = _api.CipherIndex(Utf8("sqlcipher"));
            if (cipher <= 0 || _api.Config(_database, Utf8("cipher"), cipher) != cipher)
                throw new CryptographicException("SQLCipher-compatible encryption is not available.");
            if (_api.ConfigCipher(_database, Utf8("sqlcipher"), Utf8("legacy"), 4) != 4)
                throw new CryptographicException("SQLCipher v4 compatibility could not be enabled.");
            if (_api.ConfigCipher(_database, Utf8("sqlcipher"), Utf8("hmac_use"), 1) != 1 ||
                _api.ConfigCipher(_database, Utf8("sqlcipher"), Utf8("plaintext_header_size"), 0) != 0 ||
                _api.Config(_database, Utf8("hmac_check"), 1) != 1)
                throw new CryptographicException("Authenticated archive encryption could not be enabled.");
            // A printable random passphrase avoids the native API's raw-key format ambiguity.
            // Encode into clearable buffers: an intermediate Base64 string could never be zeroed.
            var chars = new char[(key.Length + 2) / 3 * 4];
            var passphrase = new byte[chars.Length];
            try
            {
                if (!Convert.TryToBase64Chars(key, chars, out var written) || written != chars.Length)
                    throw new CryptographicException("Archive key encoding failed.");
                Encoding.ASCII.GetBytes(chars, passphrase);
                Check(_api.Key(_database, passphrase, passphrase.Length));
            }
            finally
            {
                Array.Clear(chars);
                CryptographicOperations.ZeroMemory(passphrase);
            }
            Execute("PRAGMA temp_store=MEMORY");
            Execute("PRAGMA trusted_schema=OFF");
            Execute("PRAGMA foreign_keys=ON");
            try
            {
                _ = Query("SELECT count(*) FROM sqlite_master"); // Force an authenticated key check.
            }
            catch (IOException ex) when (ex.Data["SqliteCode"] is int code && code is SqliteNotADb or SqliteAuth)
            {
                throw new CryptographicException("Encrypted archive key verification failed.", ex);
            }
            // 64 MiB decrypted page cache (lazily allocated) prevents SQLCipher full-page re-decryption thrashing on large archives.
            Execute("PRAGMA cache_size=-65536");
            if (!readOnly)
            {
                Execute("PRAGMA journal_mode=WAL");
                Execute("PRAGMA synchronous=FULL");
            }
        }
        catch { Dispose(); throw; }
    }

    internal void Execute(string sql, params object?[] parameters)
    {
        using var statement = Prepare(sql, parameters);
        var result = _api.Step(statement.Handle);
        if (result is not 100 and not 101) Check(result);
    }

    internal IReadOnlyList<string?[]> Query(string sql, params object?[] parameters) =>
        ReadRows(sql, parameters).ToList();

    // Enumerate within the caller's connection lock so early exit disposes the active statement.
    internal IEnumerable<string?[]> ReadRows(string sql, params object?[] parameters)
    {
        using var statement = Prepare(sql, parameters);
        int status;
        while ((status = _api.Step(statement.Handle)) == 100)
        {
            var row = new string?[_api.ColumnCount(statement.Handle)];
            for (var index = 0; index < row.Length; index++)
            {
                var pointer = _api.ColumnText(statement.Handle, index);
                row[index] = pointer == 0 ? null : Marshal.PtrToStringUTF8(pointer);
            }
            yield return row;
        }
        if (status != 101) Check(status);
    }

    internal long Changes => _api.Changes(_database);

    private Statement Prepare(string sql, object?[] parameters)
    {
        ObjectDisposedException.ThrowIf(_database == 0, this);
        var bytes = Utf8(sql);
        Check(_api.Prepare(_database, bytes, bytes.Length, out var pointer, 0));
        var statement = new Statement(_api, pointer);
        try
        {
            for (var index = 0; index < parameters.Length; index++)
            {
                var status = parameters[index] switch
                {
                    null => _api.BindNull(pointer, index + 1),
                    long value => _api.BindInt64(pointer, index + 1, value),
                    int value => _api.BindInt64(pointer, index + 1, value),
                    string value => _api.BindText(pointer, index + 1, Utf8(value), -1, -1),
                    _ => throw new ArgumentException("Unsupported database parameter.", nameof(parameters))
                };
                Check(status);
            }
            return statement;
        }
        catch { statement.Dispose(); throw; }
    }

    private const int SqliteAuth = 23;
    private const int SqliteNotADb = 26;

    private static byte[] Utf8(string value) => Encoding.UTF8.GetBytes(value + '\0');
    private static void Check(int result)
    {
        if (result == 0) return;
        var error = new IOException($"Encrypted archive operation failed (SQLite code {result}).");
        error.Data["SqliteCode"] = result;
        throw error;
    }

    public void Dispose()
    {
        if (_database != 0) { _api.Close(_database); _database = 0; }
    }

    private sealed class Statement(SqliteApi api, nint handle) : IDisposable
    {
        internal nint Handle { get; } = handle;
        public void Dispose() => api.Finalize(Handle);
    }

    private sealed class SqliteApi
    {
        private readonly nint _library;
        internal SqliteApi()
        {
            ManagedPathGuard.ValidateExistingPathChain(QqAiAssistant.Core.Storage.FixedRuntimeLayout.CreateProduction(), NativePath);
            using var nativeFile = File.OpenRead(NativePath);
            if (!Convert.ToHexString(SHA256.HashData(nativeFile)).Equals(NativeSha256, StringComparison.Ordinal))
                throw new CryptographicException("The pinned encrypted SQLite library failed verification.");
            _library = NativeLibrary.Load(NativePath);
            Open = Export<OpenDelegate>("sqlite3_open_v2");
            Close = Export<CloseDelegate>("sqlite3_close_v2");
            Prepare = Export<PrepareDelegate>("sqlite3_prepare_v2");
            Step = Export<StatementDelegate>("sqlite3_step");
            Finalize = Export<StatementDelegate>("sqlite3_finalize");
            BindText = Export<BindTextDelegate>("sqlite3_bind_text");
            BindInt64 = Export<BindInt64Delegate>("sqlite3_bind_int64");
            BindNull = Export<BindNullDelegate>("sqlite3_bind_null");
            ColumnText = Export<ColumnTextDelegate>("sqlite3_column_text");
            ColumnCount = Export<StatementDelegate>("sqlite3_column_count");
            Changes = Export<ChangesDelegate>("sqlite3_changes64");
            Key = Export<KeyDelegate>("sqlite3_key");
            CipherIndex = Export<CipherIndexDelegate>("sqlite3mc_cipher_index");
            Config = Export<ConfigDelegate>("sqlite3mc_config");
            ConfigCipher = Export<ConfigCipherDelegate>("sqlite3mc_config_cipher");
        }
        private T Export<T>(string name) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(_library, name));
        internal readonly OpenDelegate Open;
        internal readonly CloseDelegate Close;
        internal readonly PrepareDelegate Prepare;
        internal readonly StatementDelegate Step, Finalize, ColumnCount;
        internal readonly BindTextDelegate BindText;
        internal readonly BindInt64Delegate BindInt64;
        internal readonly BindNullDelegate BindNull;
        internal readonly ColumnTextDelegate ColumnText;
        internal readonly ChangesDelegate Changes;
        internal readonly KeyDelegate Key;
        internal readonly CipherIndexDelegate CipherIndex;
        internal readonly ConfigDelegate Config;
        internal readonly ConfigCipherDelegate ConfigCipher;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int OpenDelegate(byte[] path, out nint database, int flags, nint vfs);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int CloseDelegate(nint database);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int PrepareDelegate(nint database, byte[] sql, int length, out nint statement, nint tail);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int StatementDelegate(nint statement);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int BindTextDelegate(nint statement, int index, byte[] text, int length, nint destructor);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int BindInt64Delegate(nint statement, int index, long value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int BindNullDelegate(nint statement, int index);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint ColumnTextDelegate(nint statement, int index);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate long ChangesDelegate(nint database);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int KeyDelegate(nint database, byte[] key, int length);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int CipherIndexDelegate(byte[] name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ConfigDelegate(nint database, byte[] name, int value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ConfigCipherDelegate(nint database, byte[] cipher, byte[] name, int value);
}
