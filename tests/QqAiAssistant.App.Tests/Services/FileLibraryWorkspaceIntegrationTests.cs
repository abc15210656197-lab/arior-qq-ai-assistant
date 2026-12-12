using System.Diagnostics;
using System.IO.Compression;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Writer;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>Real parser, SQLCipher and DPAPI/AES files; every file belongs to a new synthetic test root.</summary>
public sealed partial class FileLibraryWorkspaceIntegrationTests
{
    private const string Text = "SYNTHETIC_FILE_LIBRARY_ONLY_6e6caa\n中文资料😀";
    internal const string TinyPng = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII=";

    [Fact]
    public async Task RevokingTheScopeDuringLegacyQqAttachmentReparseLeavesTheCacheEmpty()
    {
        var parser = new FixedParser(new("txt", [new(1, "第1段", Text)], []));
        using var fixture = new Fixture(parser);
        var (sourceId, generation) = CreateScopedQqFile(fixture);
        using var bytes = new MemoryStream(Encoding.UTF8.GetBytes(Text));
        var info = await fixture.Workspace.ImportQqSnapshotAsync(bytes, "说明.txt", sourceId, generation, default, 0);
        var original = fixture.Archive.ReadLibraryAsset("10001", info.Id)!.BlobId!;
        var cache = fixture.Workspace.TryReadCompleteQqTextCache(sourceId, 0, info.DisplayName, original, generation, default)
            ?? throw new InvalidOperationException("Expected a complete parsed cache.");
        Assert.Equal(info, cache.Info);
        Assert.Null(fixture.Workspace.TryReadCompleteQqTextCache(sourceId, 1, info.DisplayName, original, generation, default));
        Assert.Null(fixture.Workspace.TryReadCompleteQqTextCache(sourceId, 0, info.DisplayName, new string('0', 64), generation, default));
        await fixture.Library.ClearParsedCacheAsync(info.Id);
        Assert.Equal(Text, Assert.Single(cache.Units).Text);
        Assert.Null(fixture.Workspace.TryReadCompleteQqTextCache(sourceId, 0, info.DisplayName, original, generation, default));
        Assert.Null(fixture.Archive.ReadRetainedQqAttachment("10001", sourceId, 0));
        parser.OnParse = () => fixture.Scopes.Revoke();

        await Assert.ThrowsAsync<NoActiveScopeException>(() =>
            fixture.Workspace.TryReadPreparedQqAsync(sourceId, 0, generation, default));
        Assert.Equal(0, fixture.Archive.ReadLibraryAsset("10001", info.Id)!.ParsedUnits);
        Assert.Throws<NoActiveScopeException>(() => fixture.Workspace.TryReadCompleteQqTextCache(sourceId, 0,
            info.DisplayName, original, generation, default));
    }

    [Fact]
    public async Task CorruptSecondCachedUnitLeavesTheWholeOriginalAvailableToFullRead()
    {
        using var fixture = new Fixture();
        var (sourceId, generation) = CreateScopedQqFile(fixture);
        var input = Encoding.UTF8.GetBytes(Text);
        using var bytes = new MemoryStream(input);
        var info = await fixture.Workspace.ImportQqSnapshotAsync(bytes, "说明.txt", sourceId, generation, default, 0);
        var original = fixture.Archive.ReadLibraryAsset("10001", info.Id)!.BlobId!;
        await fixture.Library.ClearParsedCacheAsync(info.Id);
        var first = new AttachmentTextUnit(1, "synthetic cache only", "WRONG");
        fixture.Archive.SaveAttachment("10001", info.Id, sourceId, JsonSerializer.Serialize(info with { UnitCount = 2 }),
            [new(1, JsonSerializer.Serialize(first), 0, first.Text.Length),
             new(2, "{", first.Text.Length, Text.Length - first.Text.Length)]);

        Assert.Equal(first, fixture.Workspace.ReadUnit(info.Id, 1));
        Assert.ThrowsAny<JsonException>(() => fixture.Workspace.ReadUnit(info.Id, 2));
        Assert.Null(fixture.Workspace.TryReadCompleteQqTextCache(sourceId, 0, info.DisplayName, original, generation, default));

        using var raw = fixture.Originals.OpenOriginal(original, default);
        var item = new HarnessFileMaterialDescriptor(info.Id, sourceId, info.DisplayName, "synthetic QQ file",
            DateTimeOffset.UtcNow, 0);
        using var lease = await FullReadPlainTextFile.OpenAsync(raw, item, _ => fixture.Scopes.GetActive(generation), default);
        var result = await lease.ReadAsync(1, 0, HarnessFileMaterialSource.MaximumPageBytes, default);
        Assert.Equal(Text, result.Text);
        Assert.Null(result.NextOffset);
        Assert.Null(result.NextUnitNumber);
    }

    private static (string SourceId, Guid Generation) CreateScopedQqFile(Fixture fixture, string name = "说明.txt")
    {
        var now = DateTimeOffset.UtcNow;
        var group = new ConversationRef("10001", ConversationKind.Group, "20001");
        var source = MessageIdentity.CreateStableNative(group.ScopeKey, "37");
        var file = new CanonicalMessage(source, group.ScopeKey, "合成群", "sender", "合成成员", now, now, now,
            [new(0, MessageElementKind.File, $"[文件 {name}]")], group);
        var observation = new MessageObservation("obs-file", source.MessageId, MessageSourceType.NapCatRealtime, "batch", "37",
            new string('a', 64), "synthetic/v1", "synthetic/1",
            new(now.ToString("O"), SourceTimestampKind.Iso8601, SourceTimeZoneStatus.ExplicitOffset,
                originalUtcOffsetMinutes: 0, fractionalSecondDigits: 7), [], now);
        fixture.Archive.Ingest([new SourceMessageEnvelope(file, observation)]);
        var proposal = fixture.Scopes.Propose(new QueryScope([group.ScopeKey], now, now.AddMinutes(1)));
        var active = fixture.Scopes.Apply(proposal, fixture.Scopes.Confirm(proposal));
        return (source.MessageId, active.Generation);
    }

    [Theory]
    [InlineData("equal-length-corruption")]
    [InlineData("truncated")]
    [InlineData("wrong-content-valid-ciphertext")]
    public async Task AlreadyRetainedQqOriginalMustAuthenticateBeforeReuseAndCanBeRepaired(string damage)
    {
        using var fixture = new Fixture();
        var (sourceId, generation) = CreateScopedQqFile(fixture);
        var scope = fixture.Scopes.GetActive(generation).Scope;
        var item = Assert.Single(fixture.Archive.ReadDueQqAttachmentDownloads("10001", DateTimeOffset.UtcNow, 1));
        var content = RandomNumberGenerator.GetBytes(70001);
        using var original = new MemoryStream(content);
        var id = await fixture.Workspace.RetainQqOriginalAsync(original, "合成文件.txt", item, VerifySource, default);
        var blobId = fixture.Archive.ReadLibraryAsset("10001", id)!.BlobId!;
        var path = Path.Combine(fixture.Runtime.Layout.Attachments, "Originals", blobId + ".qenc");
        Assert.Equal((id, blobId, true), await Inspect());

        if (damage == "wrong-content-valid-ciphertext")
        {
            var wrong = content.ToArray();
            wrong[^1] ^= 1;
            await fixture.Originals.WriteAsync(blobId, wrong, replace: true);
        }
        else
        {
            using var encrypted = File.Open(path, FileMode.Open, FileAccess.ReadWrite);
            if (damage == "truncated") encrypted.SetLength(encrypted.Length - 1);
            else
            {
                encrypted.Seek(-1, SeekOrigin.End);
                var last = encrypted.ReadByte();
                encrypted.Seek(-1, SeekOrigin.End);
                encrypted.WriteByte((byte)(last ^ 1));
            }
        }
        Assert.Equal((id, blobId, false), await Inspect());

        using var downloadedAgain = new MemoryStream(content);
        var repaired = await fixture.Workspace.RetainQqOriginalAsync(downloadedAgain, "新文件名.txt", item, VerifySource, default, (id, blobId));
        Assert.Equal(id, repaired);
        Assert.Equal((id, blobId, true), await Inspect());
        Assert.Equal(content, await fixture.Originals.ReadAsync(blobId));

        Task<(string AssetId, string BlobId, bool IsIntact)?> Inspect() =>
            fixture.Workspace.InspectRetainedQqOriginalAsync(scope, sourceId, item.Position, VerifySource, default);
        void VerifySource() => _ = fixture.Scopes.GetActive(generation);
    }

    [Fact]
    public async Task PreparedVisualCacheRebindsExactBytesWithoutSharingEarlierSourceOrPage()
    {
        using var fixture = new Fixture();
        var key = new FullReadPreparedVisualCache.Key("10001", new string('a', 64), PdfPage: 3);
        var bytes = Convert.FromBase64String(TinyPng);
        var id = new string('b', 64);
        using var image = new HarnessImageAsset(id, "attachment_" + id + "_1", "image/png", bytes, 32768, "synthetic")
        { PixelWidth = 1, PixelHeight = 1, QqSource = new("group", "Group", "source-before") };
        var reboundId = new string('c', 64);
        var cache = fixture.CreateVisualCache();
        await using (cache)
        {
            await cache.TryRememberAsync(key, image, default);
            using var hit = await cache.TryReadAsync(key, default, reboundId);
            Assert.NotNull(hit);
            Assert.Equal(bytes, hit.EncodedBytes.ToArray());
            Assert.Equal(image.Sha256, hit.Sha256);
            Assert.Equal(reboundId, hit.Id);
            Assert.Equal((1, 1), (hit.PixelWidth, hit.PixelHeight));
            Assert.Equal(image.InputTokenUpperBound, hit.InputTokenUpperBound);
            Assert.Null(hit.QqSource);
            Assert.Null(hit.VerifySource);
            Assert.Null(await cache.TryReadAsync(key with { PdfPage = 4 }, default));
            Assert.Null(await cache.TryReadAsync(key with { Account = "20001" }, default));
            Assert.Null(await cache.TryReadAsync(key with { OriginalFingerprint = new string('d', 64) }, default));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                cache.TryReadAsync(key, new CancellationToken(canceled: true)).AsTask());
            Assert.Single(Directory.EnumerateFiles(fixture.Runtime.Temp, "*.media"));
        }
        Assert.Empty(Directory.EnumerateFiles(fixture.Runtime.Temp, "*.media"));
    }

    [Fact]
    public async Task PreparedVisualCacheLeavesNoScratchFileWhenOnlyTheDiskReserveRemains()
    {
        using var fixture = new Fixture();
        var reserve = ProtectedArtifactStore.StartupReserveBytes + ProtectedArtifactStore.WorkingReserveBytes;
        await using var cache = fixture.CreateVisualCache(reserve);
        var key = new FullReadPreparedVisualCache.Key("10001", new string('a', 64));
        var id = new string('b', 64);
        var bytes = Convert.FromBase64String(TinyPng);
        using var image = new HarnessImageAsset(id, "attachment_" + id + "_1", "image/png", bytes, 32768);

        await cache.TryRememberAsync(key, image, default);

        Assert.Null(await cache.TryReadAsync(key, default));
        Assert.Empty(Directory.EnumerateFiles(fixture.Runtime.Temp, "*.media"));
        Assert.Equal(bytes, image.EncodedBytes.ToArray());
    }

    [Fact]
    public async Task SelectedPdfUsesCurrentOriginalAndAcceptsAnOlderTextManifest()
    {
        using var fixture = new Fixture(new FixedParser(new("pdf", [], [], HasUnreadVisuals: true)));
        await using var cache = fixture.CreateVisualCache();
        var info = await fixture.Workspace.ImportLocalAsync(fixture.Input("本机附件.pdf", CreateSelectedPdf()));
        Assert.Equal(1, info.UnitCount);
        var captured = info with { Notice = "之前的解析状态" };
        using var lease = await fixture.Library.OpenSelectedPdfVisualAsync(fixture.Workspace, captured, cache, () => { }, default);
        Assert.Equal(2, lease.PdfPageCount);
        using var page = await lease.ReadPageImageAsync(2, default);
        Assert.Equal(AttachmentPdfPageReader.ImageId(info.Id, 2), page.Id);
        Assert.Equal("attachment_" + page.Id + "_1", page.SourceEvidenceId);
        Assert.Contains("2 / 2", page.Notice);
        using var repeated = await lease.ReadPageImageAsync(2, default);
        Assert.Equal(page.Sha256, repeated.Sha256);
        Assert.Single(Directory.EnumerateFiles(fixture.Runtime.Temp, "*.media"));
        var released = await fixture.Library.OpenSelectedPdfVisualAsync(fixture.Workspace, info, cache, () => { }, default);
        released.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => released.ReadPageImageAsync(2, default));
        var replacement = new string('d', 64);
        fixture.Archive.SaveLibraryAsset("10001", info.Id, replacement, 1, JsonSerializer.Serialize(info));
        var changed = await Assert.ThrowsAsync<AttachmentReadException>(() => lease.ReadPageImageAsync(2, default));
        Assert.Equal("source_changed", changed.Code);
        Assert.NotNull(page.VerifySource);
        Assert.Equal("source_changed", Assert.Throws<AttachmentReadException>(() => page.VerifySource!(default)).Code);
    }

    [Fact]
    public async Task CachedSelectedQqPdfPageStillRequiresItsScopeOrFileLibrarySelection()
    {
        using var fixture = new Fixture(new FixedParser(new("pdf", [], [], HasUnreadVisuals: true)));
        await using var cache = fixture.CreateVisualCache();
        const string fileName = "合成附件.pdf";
        var (sourceId, generation) = CreateScopedQqFile(fixture, fileName);
        using var original = new MemoryStream(CreateSelectedPdf());
        var info = await fixture.Workspace.ImportQqSnapshotAsync(original, fileName, sourceId, generation, default, 0);
        using var lease = await fixture.Library.OpenSelectedPdfVisualAsync(fixture.Workspace, info, cache, () => { }, default);
        using var page = await lease.ReadPageImageAsync(1, default);

        fixture.Scopes.Revoke();
        var denied = await Assert.ThrowsAsync<AttachmentReadException>(() => lease.ReadPageImageAsync(1, default));
        Assert.Equal("scope_required", denied.Code);
        fixture.Workspace.GrantLibrarySelection(info.Id);
        using var selected = await fixture.Library.OpenSelectedPdfVisualAsync(fixture.Workspace, info, cache, () => { }, default);
        using var repeated = await selected.ReadPageImageAsync(1, default);
        Assert.Equal(page.Sha256, repeated.Sha256);
        fixture.Workspace.RevokeLibrarySelection(info.Id);
        Assert.Equal("scope_required", Assert.Throws<AttachmentReadException>(() => repeated.VerifySource!(default)).Code);
    }

    private static byte[] CreateSelectedPdf()
    {
        var document = new PdfDocumentBuilder();
        document.AddPage(PageSize.A4);
        document.AddPage(PageSize.A5);
        return document.Build();
    }

    [Fact]
    public async Task OptionalSnapshotHashIncludesEveryEncryptedChunkInOrder()
    {
        using var fixture = new Fixture();
        var bytes = Enumerable.Range(0, 80_035).Select(value => (byte)(value % 251)).ToArray();
        using var input = new MemoryStream(bytes, writable: false);
        using var hashed = await fixture.Originals.SnapshotAsync(input, default, computeContentHash: true);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)), ProtectedArtifactStore.GetSnapshotContentHash(hashed));
        Assert.Equal(0L, hashed.Position);
        Assert.Equal(bytes.Length, hashed.Length);
        input.Position = 0;
        using var ordinary = await fixture.Originals.SnapshotAsync(input);
        Assert.Null(ProtectedArtifactStore.GetSnapshotContentHash(ordinary));
    }

    [Fact]
    public async Task SelectedOriginalSurvivesParsingCitationAndModelFramingWithoutSendingLocalReferences()
    {
        using var fixture = new Fixture(new LocalAttachmentParser(new NoTextOcr()));
        var info = await fixture.Workspace.ImportLocalAsync(fixture.Input("课程资料.txt", Text));
        var evidence = fixture.Workspace.ReadEvidence([info.Id]);
        var first = evidence[0];
        Assert.Equal(new AiLocalAttachmentSource(info.Id, info.DisplayName, false), first.LocalAttachment);
        var presentation = AnswerPresentationBuilder.Build("文件内容 [message_id:" + first.MessageId + "]", evidence);
        var resource = Assert.Single(Assert.Single(presentation.Sections).Resources);
        Assert.Equal(info.Id, resource.Attachment!.DocumentId);
        Assert.Equal(info.DisplayName, resource.Attachment.Title);
        Assert.Null(resource.Url);
        Assert.Contains(info.DisplayName, Assert.Single(presentation.Citations).Label, StringComparison.Ordinal);
        Assert.DoesNotContain("北京时间", Assert.Single(presentation.Citations).Label, StringComparison.Ordinal);

        var request = new AiRequest("synthetic-model", "总结", evidence);
        var wire = LocalAiRequestSizer.BuildUserContent(request);
        var withoutLocalReferences = request with { Evidence = evidence.Select(value => value with { LocalAttachment = null }).ToArray() };
        Assert.Equal(LocalAiRequestSizer.BuildUserContent(withoutLocalReferences), wire);
        Assert.DoesNotContain("localAttachment", wire, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpeningAnEncryptedOriginalReusesOnlyUnchangedCopiesWithTheOriginalName()
    {
        using var fixture = new Fixture(new LocalAttachmentParser(new NoTextOcr()));
        const string name = "课程讲义（修订版）.pdf";
        var builder = new PdfDocumentBuilder();
        builder.AddPage(PageSize.A4);
        var bytes = builder.Build();
        var info = await fixture.Workspace.ImportLocalAsync(fixture.Input(name, bytes));
        var first = await fixture.Library.MaterializeForOpeningAsync(info.Id);
        Assert.Equal(name, Path.GetFileName(first));
        Assert.StartsWith(Path.Combine(fixture.Runtime.Root, "Temp", "OpenedAttachments") + Path.DirectorySeparatorChar,
            first, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(bytes, File.ReadAllBytes(first));
        Assert.Equal(first, await fixture.Library.MaterializeForOpeningAsync(info.Id));

        // An editor may save over the opened copy while leaving its original unchanged.
        var edited = bytes.ToArray();
        edited[0] ^= 1;
        File.WriteAllBytes(first, edited);
        var restored = await fixture.Library.MaterializeForOpeningAsync(info.Id);
        Assert.NotEqual(first, restored);
        Assert.Equal(name, Path.GetFileName(restored));
        Assert.Equal(edited, File.ReadAllBytes(first));
        Assert.Equal(bytes, File.ReadAllBytes(restored));
        Assert.Equal(restored, await fixture.Library.MaterializeForOpeningAsync(info.Id));
        await Assert.ThrowsAsync<AttachmentReadException>(() => fixture.Library.MaterializeForOpeningAsync(new string('0', info.Id.Length)));
    }

    [Fact]
    public async Task InvalidatedAttachmentScopeBeforePublishLeavesNoReadableCopy()
    {
        using var fixture = new Fixture();
        using var original = new MemoryStream([1, 2, 3, 4]);
        var store = new OpenedAttachmentStore(fixture.Runtime);
        var openedRoot = Path.Combine(fixture.Runtime.Root, "Temp", "OpenedAttachments");
        var scopes = new ActiveQueryScopeManager();
        var start = DateTimeOffset.UtcNow;
        var proposal = scopes.Propose(new QueryScope(["synthetic-group"], start, start.AddMinutes(1)));
        var active = scopes.Apply(proposal, scopes.Confirm(proposal));

        await Assert.ThrowsAsync<NoActiveScopeException>(() => store.MaterializeAsync("synthetic-attachment", "讲义.pdf",
            original, () =>
            {
                if (Directory.Exists(openedRoot) && Directory.EnumerateFiles(openedRoot, "*.pending", SearchOption.AllDirectories).Any())
                    scopes.Revoke();
                scopes.GetActive(active.Generation);
            }, default));

        Assert.Empty(Directory.EnumerateFiles(openedRoot, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task AcademicOriginalImageUsesDefaultViewerWithAnUnmodifiedManagedCopy()
    {
        using var fixture = new Fixture();
        var bytes = Convert.FromBase64String(TinyPng);
        using var original = new MemoryStream(bytes, writable: false);
        var starts = new List<ProcessStartInfo>();
        var opener = new AcademicOriginalImage(new OpenedAttachmentStore(fixture.Runtime), starts.Add);

        await opener.OpenAsync("synthetic-image-3", original, () => { }, default);

        var start = Assert.Single(starts);
        Assert.True(start.UseShellExecute);
        Assert.Equal("open", start.Verb);
        Assert.Empty(start.Arguments);
        Assert.StartsWith(Path.Combine(fixture.Runtime.Temp, "OpenedAttachments") + Path.DirectorySeparatorChar,
            start.FileName, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(".png", Path.GetExtension(start.FileName));
        Assert.Equal(bytes, File.ReadAllBytes(start.FileName));
    }

    [Fact]
    public async Task AcademicOriginalImageRejectsNonImageBytesAndRechecksAuthorizationBeforeOpening()
    {
        using var fixture = new Fixture();
        var starts = new List<ProcessStartInfo>();
        var opener = new AcademicOriginalImage(new OpenedAttachmentStore(fixture.Runtime), starts.Add);
        var openedRoot = Path.Combine(fixture.Runtime.Temp, "OpenedAttachments");
        using var fakeImage = new MemoryStream("<html>图片不可用</html>"u8.ToArray());

        await Assert.ThrowsAnyAsync<Exception>(() => opener.OpenAsync("synthetic-not-an-image", fakeImage, () => { }, default));
        Assert.False(Directory.Exists(openedRoot));

        using var original = new MemoryStream(Convert.FromBase64String(TinyPng), writable: false);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => opener.OpenAsync("synthetic-image-3", original, () =>
        {
            if (Directory.Exists(openedRoot) && Directory.EnumerateFiles(openedRoot, "*.png", SearchOption.AllDirectories).Any())
                throw new UnauthorizedAccessException();
        }, default));
        Assert.Empty(starts);
    }

    [Fact]
    public async Task AScannedPdfWithoutOcrTextRetainsItsEncryptedOriginalAndOnlyAnUnreadVisualStatus()
    {
        using var fixture = new Fixture(new LocalAttachmentParser(new NoTextOcr()));
        var builder = new PdfDocumentBuilder(); builder.AddPage(PageSize.A4);
        var original = builder.Build();
        var source = fixture.Input("synthetic-scan.pdf", original);
        var info = await fixture.Workspace.ImportLocalAsync(source);
        Assert.True(info.IsStatusOnly && info.HasUnreadVisuals);
        Assert.Equal(0, info.TextCharacters);
        Assert.Equal(1, info.UnitCount);
        Assert.Contains("视觉内容待读取", info.Notice, StringComparison.Ordinal);
        var status = fixture.Workspace.ReadUnit(info.Id, 1);
        Assert.True(status.IsStatusOnly && status.HasUnreadVisuals);
        Assert.False(status.IsOcr);
        Assert.Empty(status.Text);
        var evidence = Assert.Single(fixture.Workspace.ReadEvidence([info.Id]));
        Assert.Contains("不是文件原文", evidence.Text, StringComparison.Ordinal);
        Assert.Contains("尚待读取", evidence.Text, StringComparison.Ordinal);
        var item = Assert.Single((await fixture.Library.ReadSnapshotAsync()).Files);
        Assert.True(item.HasOriginal && item.HasUnreadVisuals);
        Assert.False(item.HasParsedText);
        Assert.True(item.OriginalBytes > 0 && item.ParsedTextBytes > 0);
        var retained = new byte[original.Length];
        using (var retainedStream = fixture.Library.OpenOriginal(info.Id, default))
            await retainedStream.ReadExactlyAsync(retained);
        try { Assert.Equal(original, retained); }
        finally { CryptographicOperations.ZeroMemory(retained); }
        Assert.Equal(original, File.ReadAllBytes(source));
        fixture.CloseArchive();
        Assert.DoesNotContain("视觉内容状态", Encoding.UTF8.GetString(File.ReadAllBytes(fixture.Database)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("pdf")]
    [InlineData("docx")]
    [InlineData("pptx")]
    [InlineData("xlsx")]
    public async Task OnlySuccessfulVisualDocumentParsesMayCreateAnEmptyStatusUnit(string format)
    {
        using var fixture = new Fixture(new FixedParser(new(format,
            [new(1, "Synthetic visual location", string.Empty, HasUnreadVisuals: true)], [], HasUnreadVisuals: true)));
        var info = await fixture.Workspace.ImportLocalAsync(fixture.Input("synthetic." + format, "synthetic fixture"));
        Assert.True(info.IsStatusOnly);
        Assert.Empty(fixture.Workspace.ReadUnit(info.Id, 1).Text);
        Assert.True(Assert.Single((await fixture.Library.ReadSnapshotAsync()).Files).HasOriginal);
    }

    [Theory]
    [InlineData("txt", true, true)]
    [InlineData("pdf", false, true)]
    [InlineData("pdf", true, false)]
    public async Task AnEmptyParseWithoutTheExactVisualDocumentEvidenceIsNotSaved(string format, bool overallVisuals, bool unitVisuals)
    {
        using var fixture = new Fixture(new FixedParser(new(format,
            [new(1, "Synthetic location", string.Empty, HasUnreadVisuals: unitVisuals)], [], HasUnreadVisuals: overallVisuals)));
        var error = await Assert.ThrowsAsync<AttachmentReadException>(() => fixture.Workspace.ImportLocalAsync(
            fixture.Input("synthetic." + format, "synthetic fixture")));
        Assert.Equal("no_text", error.Code);
        Assert.Empty((await fixture.Library.ReadSnapshotAsync()).Files);
        Assert.Equal(0, fixture.Originals.TotalStoredBytes());
    }

    [Fact]
    public async Task AVisualOnlyOfficePackageWithoutTextRowsCanRetainItsExplicitStatus()
    {
        // Some successfully parsed Office packages contain only drawing relationships,
        // so the parser reports visuals without producing any paragraph/cell unit.
        using var fixture = new Fixture(new FixedParser(new("xlsx", [], ["Unreviewed drawing relationship"], HasUnreadVisuals: true)));
        var info = await fixture.Workspace.ImportLocalAsync(fixture.Input("synthetic-drawing.xlsx", "synthetic fixture"));
        Assert.True(info.IsStatusOnly && info.HasUnreadVisuals);
        Assert.Equal(0, info.TextCharacters);
        Assert.Empty(fixture.Workspace.ReadUnit(info.Id, 1).Text);
        Assert.True(Assert.Single((await fixture.Library.ReadSnapshotAsync()).Files).HasOriginal);
    }

    [Theory]
    [InlineData("broken.pdf", "attachment_invalid_format")]
    [InlineData("unsupported.bin", "attachment_unsupported")]
    public async Task AFailedOrUnknownParseStillDoesNotBecomeARetainedVisualDocument(string name, string code)
    {
        using var fixture = new Fixture(new LocalAttachmentParser(new NoTextOcr()));
        var source = fixture.Input(name, "synthetic invalid format");
        var error = await Assert.ThrowsAsync<AttachmentReadException>(() => fixture.Workspace.ImportLocalAsync(source));
        Assert.Equal(code, error.Code);
        Assert.Empty((await fixture.Library.ReadSnapshotAsync()).Files);
        Assert.Equal(0, fixture.Originals.TotalStoredBytes());
        Assert.Equal("synthetic invalid format", File.ReadAllText(source));
    }

    [Fact]
    public async Task ClearReparseAndDeletePreserveTheUserSourceAndReportLogicalVersusPhysicalSpace()
    {
        using var fixture = new Fixture();
        var source = fixture.Input("synthetic.txt", Text);
        var info = await fixture.Workspace.ImportLocalAsync(source);
        var before = await fixture.Library.ReadSnapshotAsync();
        Assert.True(Assert.Single(before.Files).HasOriginal);
        Assert.True(before.OriginalFileBytes > 0);
        Assert.True(before.ParsedTextBytes > 0);
        Assert.Equal(Text, Assert.Single(fixture.Workspace.ReadEvidence([info.Id])).Text);
        var result = await fixture.Library.ClearParsedCacheAsync(info.Id);
        Assert.True(result.ReusableDatabaseBytes > 0);
        var cleared = await fixture.Library.ReadSnapshotAsync();
        Assert.False(Assert.Single(cleared.Files).HasParsedText);
        Assert.Equal(before.OriginalFileBytes, cleared.OriginalFileBytes);
        var restored = await fixture.Library.PrepareForQuestionAsync(info.Id);
        Assert.Equal(info.Id, restored.Id);
        Assert.Equal(Text, Assert.Single(fixture.Workspace.ReadEvidence([info.Id])).Text);
        var deleted = await fixture.Library.DeleteManagedCopyAsync(info.Id);
        Assert.True(deleted.RemovedFileBytes > 0);
        Assert.Empty((await fixture.Library.ReadSnapshotAsync()).Files);
        Assert.Equal(Text, File.ReadAllText(source));
        Assert.Equal(0, fixture.Originals.TotalStoredBytes());
        fixture.CloseArchive();
        Assert.DoesNotContain("SYNTHETIC_FILE_LIBRARY_ONLY", Encoding.UTF8.GetString(File.ReadAllBytes(fixture.Database)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task HistoricalAttachmentCitationCanOpenItsExactOriginalAfterParsedCacheIsCleared()
    {
        using var fixture = new Fixture();
        var info = await fixture.Workspace.ImportLocalAsync(fixture.Input("历史引用.txt", Text));
        var evidence = Assert.Single(fixture.Workspace.ReadEvidence([info.Id]));
        var reference = new PresentationAttachment(evidence.MessageId, null, info.DisplayName, false) { DocumentId = info.Id };
        var now = DateTimeOffset.UtcNow;
        var proposed = fixture.Scopes.Propose(new QueryScope(["synthetic-group"], now, now.AddMinutes(1)));
        var active = fixture.Scopes.Apply(proposed, fixture.Scopes.Confirm(proposed));

        await fixture.Library.ClearParsedCacheAsync(info.Id);

        Assert.Throws<AttachmentReadException>(() => fixture.Workspace.RequireInfo(info.Id));
        var originalInfo = fixture.Workspace.RequireOriginalInfo(info.Id, active.Generation);
        Assert.True(LiveDesktopSession.MatchesPreparedAnswerAttachment(originalInfo, reference));
        Assert.False(LiveDesktopSession.MatchesPreparedAnswerAttachment(originalInfo, reference with { Title = "别的文件.txt" }));
        Assert.False(LiveDesktopSession.MatchesPreparedAnswerAttachment(originalInfo, reference with { MessageId = $"attachment_{info.Id}_2" }));
        Assert.False(LiveDesktopSession.MatchesPreparedAnswerAttachment(originalInfo, reference with { DocumentId = new string('1', 64) }));
        using (var original = fixture.Library.OpenOriginal(info.Id, default))
        using (var reader = new StreamReader(original))
            Assert.Equal(Text, await reader.ReadToEndAsync());
        Assert.False(Assert.Single((await fixture.Library.ReadSnapshotAsync()).Files).HasParsedText);

        fixture.Scopes.Revoke();
        Assert.Throws<NoActiveScopeException>(() => fixture.Workspace.RequireOriginalInfo(info.Id, active.Generation));
    }

    [Fact]
    public async Task SharedEncryptedOriginalSurvivesUntilItsLastManagedReferenceIsRemoved()
    {
        using var fixture = new Fixture();
        var first = await fixture.Workspace.ImportLocalAsync(fixture.Input("one.txt", Text));
        var second = await fixture.Workspace.ImportLocalAsync(fixture.Input("two.txt", Text));
        Assert.NotEqual(first.Id, second.Id);
        var snapshot = await fixture.Library.ReadSnapshotAsync();
        Assert.Equal(2, snapshot.Files.Count);
        Assert.Equal(snapshot.Files[0].OriginalBytes, snapshot.OriginalFileBytes);
        Assert.Equal(0, (await fixture.Library.DeleteManagedCopyAsync(first.Id)).RemovedFileBytes);
        Assert.True(fixture.Originals.TotalStoredBytes() > 0);
        Assert.Equal(Text, Assert.Single(fixture.Workspace.ReadEvidence([second.Id])).Text);
        Assert.True((await fixture.Library.DeleteManagedCopyAsync(second.Id)).RemovedFileBytes > 0);
        Assert.Equal(0, fixture.Originals.TotalStoredBytes());
    }

    [Fact]
    public async Task RollingLimitPreservesAQqOriginalAlsoUsedByALocalFile()
    {
        using var fixture = new Fixture();
        var (sourceId, generation) = CreateScopedQqFile(fixture);
        using var bytes = new MemoryStream(Encoding.UTF8.GetBytes(Text));
        var qq = await fixture.Workspace.ImportQqSnapshotAsync(bytes, "说明.txt", sourceId, generation, default, 0);
        var local = await fixture.Workspace.ImportLocalAsync(fixture.Input("local.txt", Text));
        var original = fixture.Archive.ReadLibraryAsset("10001", qq.Id)!.BlobId!;
        Assert.Equal(original, fixture.Archive.ReadLibraryAsset("10001", local.Id)!.BlobId);
        Assert.Equal(2, fixture.Archive.ReadLibraryBlobReferenceCounts("10001")[original]);

        await fixture.Library.SetOtherMediaRollingBytesAsync(0);
        var protectedScopes = new HashSet<string>(StringComparer.Ordinal);
        Assert.Equal(0, (await fixture.Library.EnforceOtherMediaRollingLimitAsync(protectedScopes, default)).Removed);
        Assert.True(fixture.Originals.Contains(original));
        Assert.Equal(2, (await fixture.Library.ReadSnapshotAsync()).Files.Count);

        await fixture.Library.DeleteManagedCopyAsync(local.Id);
        Assert.Equal(1, (await fixture.Library.EnforceOtherMediaRollingLimitAsync(protectedScopes, default)).Removed);
        Assert.False(fixture.Originals.Contains(original));
        Assert.Empty((await fixture.Library.ReadSnapshotAsync()).Files);
    }

    [Fact]
    public async Task ThumbnailCanReadWhileTheLibraryMutationGateIsHeld()
    {
        using var fixture = new Fixture(new FixedParser(new("png", [new(1, "合成图片", Text)], [])));
        var source = fixture.Input("thumbnail.png", AttachmentImageReaderTests.CreateDetailedPng());
        var info = await fixture.Workspace.ImportLocalAsync(source);
        using var maintenance = fixture.Library.AcquireStorageMaintenance();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var thumbnail = await fixture.Library.ReadThumbnailAsync(info.Id, timeout.Token);
        Assert.NotNull(thumbnail);
        Assert.True(thumbnail.IsFrozen);
    }

    [Fact]
    public async Task SelectedImagesAboveFormerRequestByteLimitsArePreparedWithTheirEvidenceIds()
    {
        using var fixture = new Fixture(new LocalAttachmentParser(new NoTextOcr()));
        var image = AttachmentImageReaderTests.CreateDetailedPng();
        Assert.True(image.Length > 5 * 1024 * 1024);
        var first = await fixture.Workspace.ImportLocalAsync(fixture.Input("first.png", image));
        var second = await fixture.Workspace.ImportLocalAsync(fixture.Input("second.png", image));
        var third = await fixture.Workspace.ImportLocalAsync(fixture.Input("third.png", image));
        string[] ids = [first.Id, second.Id, third.Id];

        var prepared = await fixture.Library.PrepareImageAssetsAsync(ids);
        try
        {
            Assert.Equal(ids, prepared.Select(asset => asset.Id));
            Assert.Equal(fixture.Workspace.ReadEvidence(ids).Select(evidence => evidence.MessageId),
                prepared.Select(asset => asset.SourceEvidenceId));
            Assert.Contains(prepared, asset => asset.EncodedBytes.Length > 2 * 1024 * 1024);
            Assert.True(prepared.Sum(asset => (long)asset.EncodedBytes.Length) > 5 * 1024 * 1024);
        }
        finally
        {
            foreach (var asset in prepared) asset.Dispose();
        }
    }

    [Fact]
    public async Task LargeSelectedPlainTextKeepsAnOriginalAndReadsEveryByteThroughTheFullReadLease()
    {
        using var fixture = new Fixture(new LocalAttachmentParser(new NoTextOcr()));
        var text = new byte[32 * 1024 * 1024 + 17];
        Array.Fill(text, (byte)'x');
        "start"u8.CopyTo(text);
        "end"u8.CopyTo(text.AsSpan(text.Length - 3));
        var info = await fixture.Workspace.ImportLocalAsync(fixture.Input("large.txt", text));
        Assert.True(info.IsStreamingText);
        Assert.True(info.IsStatusOnly);
        Assert.False(info.HasUnreadVisuals);
        var marker = Assert.Single(fixture.Workspace.ReadEvidence([info.Id]));
        Assert.Contains("逐段读取", marker.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("start", marker.Text, StringComparison.Ordinal);

        var file = new HarnessFileMaterialDescriptor(LiveDesktopSession.SelectedFullReadFileId(info), marker.MessageId,
            info.DisplayName, marker.SourceLabel!, DateTimeOffset.UtcNow, 0)
        { IsStreamingText = true, IsExplicitAttachment = true };
        using var original = fixture.Library.OpenOriginal(info.Id, default);
        using var lease = await FullReadPlainTextFile.OpenAsync(original, file, _ => { }, default);
        using var actual = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var processed = 0L;
        for (var unit = 1; unit <= lease.UnitCount; unit++)
        {
            var page = await lease.ReadAsync(unit, 0, 7000, default);
            while (true)
            {
                var bytes = Encoding.UTF8.GetBytes(page.Text);
                actual.AppendData(bytes);
                processed += bytes.Length;
                if (page.NextOffset is not { } offset) break;
                page = await lease.ReadAsync(unit, offset, 7000, default);
            }
        }
        Assert.Equal(text.LongLength, processed);
        Assert.Equal(SHA256.HashData(text), actual.GetHashAndReset());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SelectedWordDocumentBeyondTheLegacyCacheLimitRetainsItsOriginalForFullRead(bool fromQq)
    {
        const string word = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        const string body = "<w:p><w:r><w:t>第一段</w:t></w:r></w:p><w:p><w:r><w:t>末尾</w:t></w:r></w:p>";
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var document = new StreamWriter(zip.CreateEntry("word/document.xml").Open(), new UTF8Encoding(false));
            document.Write($"<w:document xmlns:w='{word}'><w:body>{body}</w:body></w:document>");
        }
        using var fixture = new Fixture(new LocalAttachmentParser(maximumTextBytes: 1000, maximumUnits: 1));
        AttachmentDocumentInfo info;
        if (fromQq)
        {
            var now = DateTimeOffset.UtcNow;
            var group = new ConversationRef("10001", ConversationKind.Group, "20001");
            var source = MessageIdentity.CreateStableNative(group.ScopeKey, "37");
            var message = new CanonicalMessage(source, group.ScopeKey, "合成群", "sender", "合成成员", now, now, now,
                [new(0, MessageElementKind.File, "[文件 无关.docx]"), new(1, MessageElementKind.File, "[文件 large.docx]")], group);
            var observation = new MessageObservation("obs-word", source.MessageId, MessageSourceType.NapCatRealtime, "batch", "37",
                new string('a', 64), "synthetic/v1", "synthetic/1",
                new(now.ToString("O"), SourceTimestampKind.Iso8601, SourceTimeZoneStatus.ExplicitOffset,
                    originalUtcOffsetMinutes: 0, fractionalSecondDigits: 7), [], now);
            fixture.Archive.Ingest([new SourceMessageEnvelope(message, observation)]);
            var proposal = fixture.Scopes.Propose(new QueryScope([group.ScopeKey], now, now.AddMinutes(1)));
            var active = fixture.Scopes.Apply(proposal, fixture.Scopes.Confirm(proposal));
            var bounded = await Assert.ThrowsAsync<AttachmentReadException>(() => fixture.Workspace.ImportQqSnapshotAsync(
                bytes, "large.docx", source.MessageId, active.Generation, default, 1));
            Assert.Equal("attachment_resource_limit", bounded.Code);
            info = await fixture.Workspace.ImportQqSnapshotAsync(bytes, "large.docx", source.MessageId, active.Generation,
                default, 1, allowDeferredDocument: true);
        }
        else
        {
            info = await fixture.Workspace.ImportLocalAsync(fixture.Input("large.docx", bytes.ToArray()));
        }
        Assert.True(info.IsStreamingText);
        Assert.True(info.IsStatusOnly);
        Assert.Equal(0, info.TextCharacters);
        var marker = Assert.Single(fixture.Workspace.ReadEvidence([info.Id]));
        Assert.DoesNotContain("第一段", marker.Text, StringComparison.Ordinal);
        if (fromQq)
        {
            Assert.Equal(info.SourceMessageId, marker.FullReadAnchorMessageId);
            Assert.Equal(1, Assert.Single(marker.Metadata!.Resources).ElementPosition);
        }

        var file = new HarnessFileMaterialDescriptor(LiveDesktopSession.SelectedFullReadFileId(info), marker.MessageId,
            info.DisplayName, marker.SourceLabel!, DateTimeOffset.UtcNow, 0)
        { IsStreamingText = true, IsExplicitAttachment = true };
        using var original = fixture.Library.OpenOriginal(info.Id, default);
        using var lease = LocalAttachmentParser.OpenFullReadDocument(original, file, _ => { },
            (_, _, _) => throw new InvalidOperationException("Word has no native PDF pages."), default);
        var first = await lease.ReadAsync(1, 0, 7000, default);
        Assert.Equal("第一段", first.Text);
        Assert.Equal(2, first.NextUnitNumber);
        var last = await lease.ReadAsync(2, 0, 7000, default);
        Assert.Equal("末尾", last.Text);
        Assert.Null(last.NextUnitNumber);
    }

    [Fact]
    public async Task ExplicitZeroCacheQuotaStopsAnImportWithoutDeletingOrPartiallySavingTheSource()
    {
        using var fixture = new Fixture();
        await fixture.Library.SetCacheQuotaAsync(0);
        var source = fixture.Input("quota.txt", Text);
        var error = await Assert.ThrowsAsync<AttachmentReadException>(() => fixture.Workspace.ImportLocalAsync(source));
        Assert.Equal("storage_quota", error.Code);
        Assert.Empty((await fixture.Library.ReadSnapshotAsync()).Files);
        Assert.Equal(0, fixture.Originals.TotalStoredBytes());
        Assert.Equal(Text, File.ReadAllText(source));
    }

    internal sealed class Fixture : IDisposable
    {
        private const string Parent = @"D:\QQ-AI-Assistant\Temp\file-library-workspace-tests";
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private readonly string _root = Path.Combine(Parent, Guid.NewGuid().ToString("N"));
        private readonly EncryptedMessageArchive _archive;
        internal EncryptedMessageArchive Archive => _archive;
        internal string Database => Path.Combine(_root, "synthetic.db");
        internal VerifiedRuntimeLayout Runtime { get; }
        internal ProtectedArtifactStore Originals { get; }
        internal ActiveQueryScopeManager Scopes { get; } = new();
        internal AttachmentWorkspace Workspace { get; }
        internal FileLibraryService Library { get; }
        internal Fixture(ILocalAttachmentParser? parser = null, BackgroundAttachmentOcr? backgroundOcr = null)
        {
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), _root);
            Directory.CreateDirectory(_root);
            using var identity = WindowsIdentity.GetCurrent();
            var owner = identity.User ?? throw new InvalidOperationException();
            var acl = new DirectorySecurity();
            acl.SetOwner(owner); acl.SetAccessRuleProtection(true, false);
            foreach (var principal in new[] { owner, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) })
                acl.AddAccessRule(new FileSystemAccessRule(principal, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(_root).SetAccessControl(acl);
            Runtime = new VerifiedRuntimeLayout(FixedRuntimeLayout.CreateForTests(_root), new Capacity(),
                "synthetic-file-library-volume", DateTimeOffset.UtcNow, 32L << 30);
            _archive = EncryptedMessageArchive.OpenForTests(Database, _key);
            _archive.BindAccount("10001");
            Originals = new(Runtime, ProtectedArtifactArea.OriginalAttachments, () => 32L << 30);
            Workspace = new(_archive, Scopes, parser ?? new LocalAttachmentParser(), Originals, new(1, 1), backgroundOcr ?? new());
            Library = new(_archive, Workspace, Originals,
                new ProtectedArtifactStore(Runtime, ProtectedArtifactArea.HarnessCheckpoints, () => 32L << 30),
                new OpenedAttachmentStore(Runtime));
        }
        internal FullReadPreparedVisualCache CreateVisualCache(long? availableBytes = null)
        {
            ManagedPathGuard.CreateDirectory(Runtime.Layout, Runtime.Temp);
            // Check spool growth against the same synthetic volume as the fixture's encrypted originals.
            return new(() => new ProtectedReadMediaSpool(Runtime, () => availableBytes ?? Originals.AvailableBytes));
        }
        internal string Input(string name, string text)
        {
            var path = Path.Combine(_root, name); File.WriteAllText(path, text, new UTF8Encoding(false)); return path;
        }
        internal string Input(string name, byte[] bytes)
        {
            var path = Path.Combine(_root, name); File.WriteAllBytes(path, bytes); return path;
        }
        internal void CloseArchive() => _archive.Dispose();
        public void Dispose()
        {
            _archive.Dispose(); CryptographicOperations.ZeroMemory(_key);
            var resolved = Path.GetFullPath(_root);
            if (!string.Equals(Path.GetDirectoryName(resolved), Parent, StringComparison.OrdinalIgnoreCase) ||
                !Guid.TryParseExact(Path.GetFileName(resolved), "N", out _)) throw new InvalidOperationException("Invalid synthetic cleanup path.");
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), resolved);
            foreach (var path in Directory.EnumerateFileSystemEntries(resolved, "*", SearchOption.AllDirectories))
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Synthetic cleanup refuses links.");
            Directory.Delete(resolved, true);
        }
    }
    private sealed class Capacity : IStorageCapacityProbe
    { public StorageCapacitySnapshot Capture() => new(true, 32L << 30, DateTimeOffset.UtcNow); }
    private sealed class NoTextOcr : IAttachmentOcr
    {
        public Task<string?> ReadImageTextAsync(byte[] image, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<AttachmentOcrPage>> ReadPdfTextAsync(byte[] pdf, IReadOnlyList<int> pages,
            CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<AttachmentOcrPage>>([]);
    }
    private sealed class FixedParser(AttachmentParseResult result) : ILocalAttachmentParser
    {
        internal Action? OnParse { get; set; }
        public Task<AttachmentParseResult> ParseAsync(Stream content, string displayName, CancellationToken cancellationToken = default)
        {
            OnParse?.Invoke();
            return Task.FromResult(result);
        }
    }
}
