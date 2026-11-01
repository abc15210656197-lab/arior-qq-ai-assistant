using System.IO;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.Tests.Services;

public sealed class LocalProxyRuntimePolicyTests
{
    private const string FakeHash = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string ArchiveHash = "6A1E04025710F01C528B88C4AE26EA1A332AABC27C7387AE3527107B9096F8A5";

    [Fact]
    public void EmptyAuthenticationDirectoryIsOnlyValidBeforeLogin()
    {
        Assert.True(CliProxyRuntimePolicy.ValidateAuthenticationFiles([], requireExactlyOne: false));
        Assert.False(CliProxyRuntimePolicy.ValidateAuthenticationFiles([], requireExactlyOne: true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OneCredentialAllowsOnlyItsOptionalEmptyWindowsLock(bool withLock)
    {
        var entries = new List<CliProxyAuthenticationFile> { new("codex-synthetic.json", 3898) };
        if (withLock) entries.Add(new("codex-synthetic.json.lock", 0));
        Assert.True(CliProxyRuntimePolicy.ValidateAuthenticationFiles(entries, requireExactlyOne: true));
    }

    [Theory]
    [InlineData("codex-other.json.lock", 0)]
    [InlineData("codex-synthetic.lock", 0)]
    [InlineData("codex-synthetic.json.lock", 1)]
    [InlineData("codex-other.json", 3898)]
    [InlineData("unexpected.txt", 0)]
    [InlineData("../codex-synthetic.json.lock", 0)]
    public void ExtraOrUnpairedFilesAreNotSilentlyIgnored(string extraName, long extraBytes)
    {
        Assert.Throws<InvalidDataException>(() => CliProxyRuntimePolicy.ValidateAuthenticationFiles(
            [new("codex-synthetic.json", 3898), new(extraName, extraBytes)], requireExactlyOne: true));
    }

    [Theory]
    [InlineData("codex-synthetic.json.lock", 0)]
    [InlineData("other-provider.json", 3898)]
    [InlineData("codex-.json", 3898)]
    [InlineData("codex-synthetic.json", 0)]
    [InlineData("codex-synthetic.json", 1048577)]
    public void InvalidOrMissingCredentialStillFailsClosed(string name, long bytes)
    {
        Assert.Throws<InvalidDataException>(() => CliProxyRuntimePolicy.ValidateAuthenticationFiles(
            [new(name, bytes)], requireExactlyOne: true));
    }

    [Fact]
    public void MoreThanOneLockIsRejected()
    {
        Assert.Throws<InvalidDataException>(() => CliProxyRuntimePolicy.ValidateAuthenticationFiles(
            [new("codex-synthetic.json", 3898), new("codex-synthetic.json.lock", 0), new("other.lock", 0)],
            requireExactlyOne: true));
    }

    [Fact]
    public void ExactRuntimeMetadataReturnsOnlyTheConfigurationFingerprint()
    {
        using var metadata = Metadata();
        Assert.Equal(FakeHash, CliProxyRuntimePolicy.ValidateMetadata(metadata.RootElement));
    }

    [Theory]
    [InlineData("schema", "unknown")]
    [InlineData("version", "8.0.34")]
    [InlineData("binaryPath", "C:\\other.exe")]
    [InlineData("configPath", "D:\\other.yaml")]
    [InlineData("authDirectory", "C:\\existing-codex-auth")]
    [InlineData("localApiUrl", "http://0.0.0.0:8317/v1")]
    [InlineData("localApiUrl", "https://remote.invalid/v1")]
    [InlineData("configSha256", "not-a-fingerprint")]
    public void MetadataCannotSelectAnotherBinaryConfigAuthenticationDirectoryOrEndpoint(string field, string value)
    {
        using var metadata = Metadata(field, value);
        Assert.Throws<InvalidDataException>(() => CliProxyRuntimePolicy.ValidateMetadata(metadata.RootElement));
    }

    [Fact]
    public void DuplicateMetadataFieldsAreRejected()
    {
        using var metadata = Metadata();
        var json = metadata.RootElement.GetRawText().TrimEnd('}') + ",\"version\":\"8.0.33\"}";
        using var duplicate = JsonDocument.Parse(json);
        Assert.Throws<InvalidDataException>(() => CliProxyRuntimePolicy.ValidateMetadata(duplicate.RootElement));
    }

    [Fact]
    public void PinnedArtifactHasABoundedRelativeBinaryManifest()
    {
        using var artifact = Artifact();
        var file = Assert.Single(CliProxyRuntimePolicy.ValidateArtifact(artifact.RootElement));
        Assert.Equal("cli-proxy-api.exe", file.RelativePath);
        Assert.Equal(1234, file.Bytes);
        Assert.Equal(FakeHash, file.Sha256);
    }

    [Theory]
    [InlineData("..\\cli-proxy-api.exe")]
    [InlineData("folder/../cli-proxy-api.exe")]
    [InlineData("D:\\cli-proxy-api.exe")]
    [InlineData("cli-proxy-api.exe:alternate")]
    [InlineData("folder//cli-proxy-api.exe")]
    [InlineData("other.exe")]
    public void ArtifactPathsCannotEscapeOrReplaceTheExpectedBinary(string path)
    {
        using var artifact = Artifact(path);
        Assert.Throws<InvalidDataException>(() => CliProxyRuntimePolicy.ValidateArtifact(artifact.RootElement));
    }

    [Fact]
    public void ArtifactVersionHashDuplicatesAndExpansionLimitsFailClosed()
    {
        var invalid = new[]
        {
            new { Schema = "qq-ai-cliproxy-artifact/v1", Version = "8.0.34", ArchiveSha256 = ArchiveHash,
                Files = new[] { FileEntry() } },
            new { Schema = "qq-ai-cliproxy-artifact/v1", Version = "8.0.33", ArchiveSha256 = FakeHash,
                Files = new[] { FileEntry() } },
            new { Schema = "qq-ai-cliproxy-artifact/v1", Version = "8.0.33", ArchiveSha256 = ArchiveHash,
                Files = new[] { FileEntry(), FileEntry("CLI-PROXY-API.EXE") } },
            new { Schema = "qq-ai-cliproxy-artifact/v1", Version = "8.0.33", ArchiveSha256 = ArchiveHash,
                Files = new[] { FileEntry(bytes: 151L * 1024 * 1024) } }
        };
        foreach (var entry in invalid)
        {
            using var artifact = JsonDocument.Parse(JsonSerializer.Serialize(entry));
            Assert.Throws<InvalidDataException>(() => CliProxyRuntimePolicy.ValidateArtifact(artifact.RootElement));
        }
    }

    [Fact]
    public void ChildEnvironmentRemovesProviderAndStorageInjectionButKeepsTheCurrentProxyAndIdentity()
    {
        var inherited = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["HTTP_PROXY"] = "http://127.0.0.1:fixture-port",
            ["HTTPS_PROXY"] = "http://127.0.0.1:fixture-port",
            ["ALL_PROXY"] = "socks5://127.0.0.1:fixture-port",
            ["NO_PROXY"] = "localhost",
            ["USERPROFILE"] = @"C:\Users\fictional-user",
            ["PATH"] = "fictional-path",
            ["TEMP"] = @"C:\Temp",
            ["TMP"] = @"C:\Temp",
            ["WRITABLE_PATH"] = @"C:\elsewhere"
        };
        var removed = new[]
        {
            "MANAGEMENT_PASSWORD", "GITHUB_TOKEN", "OPENAI_API_KEY", "ANTHROPIC_API_KEY", "GEMINI_API_KEY",
            "PGSTORE_DSN", "GITSTORE_GIT_URL", "OBJECTSTORE_ENDPOINT", "S3_BUCKET", "CLI_PROXY_CONFIG",
            "CLIPROXY_AUTH", "AWS_SECRET_ACCESS_KEY", "CODEX_HOME", "GOOGLE_API_KEY", "DEEPSEEK_API_KEY"
        };
        foreach (var name in removed) inherited[name] = "fictional-value-never-a-real-credential";

        var child = CliProxyRuntimePolicy.BuildChildEnvironment(inherited);

        Assert.All(removed, name => Assert.False(child.ContainsKey(name)));
        Assert.Equal(inherited["HTTP_PROXY"], child["HTTP_PROXY"]);
        Assert.Equal(inherited["HTTPS_PROXY"], child["HTTPS_PROXY"]);
        Assert.Equal(inherited["ALL_PROXY"], child["ALL_PROXY"]);
        Assert.Equal(inherited["NO_PROXY"], child["NO_PROXY"]);
        Assert.Equal(inherited["USERPROFILE"], child["USERPROFILE"]);
        Assert.Equal(CliProxyRuntimePolicy.Runtime, child["WRITABLE_PATH"]);
        Assert.Equal(CliProxyRuntimePolicy.TemporaryDirectory, child["TEMP"]);
        Assert.Equal(CliProxyRuntimePolicy.TemporaryDirectory, child["TMP"]);
        Assert.Equal(@"C:\Temp", inherited["TEMP"]);
    }

    [Theory]
    [InlineData("Enter the code: ABCD-EFGH", "设备代码：ABCD-EFGH")]
    [InlineData("\u001b[32mABCD-EFGH\u001b[0m", "设备代码：ABCD-EFGH")]
    [InlineData("Codex device authentication successful!", "设备授权已由OpenAI确认，正在核对本机授权文件。")]
    [InlineData("Open https://auth.openai.com/codex/device", "请打开官方设备授权页：https://auth.openai.com/codex/device")]
    public void OnlySafeDeviceCodeOrFixedStatusIsReported(string output, string expected)
    {
        Assert.Equal(expected, CliProxyRuntimePolicy.ParseLoginLine(output));
    }

    [Theory]
    [InlineData("access_token=not-a-real-token")]
    [InlineData("refresh_token=not-a-real-token")]
    [InlineData("email=fictional@example.invalid")]
    [InlineData("saved token C:\\Users\\fictional-user\\auth.json")]
    [InlineData("failed request with private text")]
    [InlineData("key: ABCD-EFGH")]
    public void OtherCliOutputIsNeverForwardedToTheWindow(string output)
    {
        Assert.Null(CliProxyRuntimePolicy.ParseLoginLine(output));
    }

    [Fact]
    public void RedirectLikeDeviceOutputCannotChooseAUrl()
    {
        const string output = "Open https://auth.openai.com/codex/device.evil.invalid/secret";
        var safe = CliProxyRuntimePolicy.ParseLoginLine(output);
        Assert.NotNull(safe);
        Assert.EndsWith(CliProxyRuntimePolicy.DeviceAuthorizationUrl, safe, StringComparison.Ordinal);
        Assert.DoesNotContain("evil", safe, StringComparison.Ordinal);
        Assert.Null(CliProxyRuntimePolicy.ParseLoginLine(new string('x', 4097)));
    }

    [Fact]
    public void DecodedLocalClientKeyMustBeExactlyUppercaseHex64()
    {
        Assert.True(LocalProxyCredentialStore.IsValidDecodedKey(Encoding.UTF8.GetBytes(FakeHash)));
        Assert.False(LocalProxyCredentialStore.IsValidDecodedKey(Encoding.UTF8.GetBytes(new string('a', 64))));
        Assert.False(LocalProxyCredentialStore.IsValidDecodedKey(Encoding.UTF8.GetBytes(new string('A', 63))));
        Assert.False(LocalProxyCredentialStore.IsValidDecodedKey(Encoding.UTF8.GetBytes(new string('A', 65))));
        Assert.False(LocalProxyCredentialStore.IsValidDecodedKey(Encoding.UTF8.GetBytes(new string('G', 64))));
        Assert.False(LocalProxyCredentialStore.IsValidDecodedKey(Encoding.UTF8.GetBytes(new string('A', 63) + "\n")));
    }

    private static JsonDocument Metadata(string? field = null, string? value = null)
    {
        var values = new Dictionary<string, string>
        {
            ["schema"] = "qq-ai-cliproxy-runtime/v1", ["version"] = "8.0.33",
            ["binaryPath"] = CliProxyRuntimePolicy.BinaryPath, ["configPath"] = CliProxyRuntimePolicy.ConfigPath,
            ["authDirectory"] = CliProxyRuntimePolicy.AuthenticationDirectory,
            ["localApiUrl"] = "http://127.0.0.1:8317/v1", ["configSha256"] = FakeHash
        };
        if (field is not null) values[field] = value!;
        return JsonDocument.Parse(JsonSerializer.Serialize(values));
    }

    private static object FileEntry(string path = "cli-proxy-api.exe", long bytes = 1234) =>
        new { Path = path, Bytes = bytes, Sha256 = FakeHash };
    private static JsonDocument Artifact(string path = "cli-proxy-api.exe") => JsonDocument.Parse(JsonSerializer.Serialize(
        new { Schema = "qq-ai-cliproxy-artifact/v1", Version = "8.0.33", ArchiveSha256 = ArchiveHash, Files = new[] { FileEntry(path) } }));
}
