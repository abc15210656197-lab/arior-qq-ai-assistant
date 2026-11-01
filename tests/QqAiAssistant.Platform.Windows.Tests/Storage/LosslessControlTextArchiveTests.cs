using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.Platform.Windows.Tests.Storage;

/// <summary>Only synthesized content; encrypted databases live in isolated, guarded D-drive test directories.</summary>
public sealed class LosslessControlTextArchiveTests
{
    private const string Group = "synthetic-control-group";
    private static readonly DateTimeOffset Sent = new(2026, 10, 24, 0, 0, 0, TimeSpan.Zero);
    private const string Attribute = "synthetic-original-attribute";

    [Fact]
    public void StoredCodecRoundTripRetainsEveryEncodedPartAndOriginalAttribute()
    {
        var raw = "开始\\u0001⟦U+0001⟧\\" + new string('\u0001', 12000) + "🌸结束\r\n\t";
        var message = Message("codec", raw);
        Assert.True(message.Elements.Count > 1);

        var decoded = StoredMessageCodec.Decode(StoredMessageCodec.Encode(message));

        AssertOriginalEquals(message, decoded);
        Assert.Equal(raw, string.Concat(decoded.Elements.Select(SourceTextEncoding.GetOriginalText)));
        Assert.Equal(Readable(raw), decoded.VisibleText);
        Assert.All(decoded.Elements, part => Assert.Equal(Attribute, part.Attributes["synthetic_attr"]));
        Assert.DoesNotContain(decoded.VisibleText, c => char.IsControl(c) && c is not '\r' and not '\n' and not '\t');
    }

    [Fact]
    public void RepeatedEncodedObservationsDeduplicateAndPersistAcrossEncryptedReopen()
    {
        using var directory = new SyntheticDirectory();
        var raw = "头\\u0001" + new string('\u0001', 12000) + "末尾课程安排🌸";
        var first = Envelope(Message("dedup", raw), "dedup-first");
        var later = Envelope(Message("dedup", raw, observed: Sent.AddHours(2)), "dedup-later");
        using (var archive = directory.Open())
        {
            Assert.Equal(1, archive.Ingest([first]).NewMessages);
            var merged = archive.IngestHistory([later]);
            Assert.Equal(0, merged.NewMessages);
            Assert.Equal(1, merged.ExistingMessages);
            Assert.Equal(1, merged.NewObservations);
            var replay = archive.IngestHistory([later]);
            Assert.Equal(0, replay.NewObservations);
            Assert.Equal(1, replay.ExistingObservations);
            Assert.Equal(new ArchiveCounts(1, 2), archive.Count());
        }
        using var reopened = directory.Open();
        var stored = Assert.Single(reopened.SnapshotMessages());
        AssertOriginalEquals(first.Message, stored);
        Assert.Equal(raw, string.Concat(stored.Elements.Select(SourceTextEncoding.GetOriginalText)));
        Assert.Equal(Sent.AddHours(1), stored.FirstObservedAtUtc);
        Assert.Equal(Sent.AddHours(2), stored.LastObservedAtUtc);
        var hits = new LocalMessageQueryService(reopened).Search(new QueryScope([Group], Sent, Sent.AddDays(1)), "末尾课程安排");
        Assert.Equal(stored.MessageId, Assert.Single(hits).MessageId);
        Assert.Equal(Readable(raw), hits[0].OriginalText);
    }

    [Fact]
    public void EncodedIncomingConflictNeverReplacesAnExistingOrdinaryOriginalOrPartiallyCommitsBatch()
    {
        using var directory = new SyntheticDirectory();
        using var archive = directory.Open();
        var original = Message("retained", "已有普通原文\\u0001");
        archive.Ingest([Envelope(original, "old-original")]);
        var conflicting = Message("retained", "后来的正文\u0001");

        Assert.Throws<MessageIdentityConflictException>(() => archive.IngestHistory([
            Envelope(Message("must-rollback", "不可部分提交\u0002"), "new-preceding"),
            Envelope(conflicting, "changed-original")]));

        Assert.Equal(new ArchiveCounts(1, 1), archive.Count());
        AssertOriginalEquals(original, Assert.Single(archive.SnapshotMessages()));
    }

    [Fact]
    public void AChangedOriginalControlCharacterStillConflictsWithAnEncodedArchivedOriginal()
    {
        using var directory = new SyntheticDirectory();
        using var archive = directory.Open();
        var original = Message("control-difference", "课程前\u0001课程后");
        archive.Ingest([Envelope(original, "control-first")]);

        Assert.Throws<MessageIdentityConflictException>(() => archive.IngestHistory([
            Envelope(Message("control-difference", "课程前\u0002课程后"), "control-next")]));

        AssertOriginalEquals(original, Assert.Single(archive.SnapshotMessages()));
        Assert.Equal(new ArchiveCounts(1, 1), archive.Count());
    }

    [Fact]
    public void RotatedFileUrlRetainsOriginalEncodedTitleAndEveryOriginalAttribute()
    {
        using var directory = new SyntheticDirectory();
        using var archive = directory.Open();
        var raw = "[文件 说明" + new string('\u0001', 12000) + "🌸.pdf]";
        const string originalUrl = "https://synthetic.invalid/resource?first=1";
        var original = Message("file-url", raw, MessageElementKind.File, originalUrl);
        var later = Message("file-url", raw, MessageElementKind.File,
            "https://synthetic.invalid/resource?second=1", Sent.AddHours(2));
        Assert.True(original.Elements.Count > 1);
        archive.Ingest([Envelope(original, "file-first")]);

        var report = archive.IngestHistory([Envelope(later, "file-later")]);

        Assert.Equal(0, report.NewMessages);
        Assert.Equal(1, report.ExistingMessages);
        AssertOriginalEquals(original, Assert.Single(archive.SnapshotMessages()));
        Assert.Equal(new ArchiveCounts(1, 2), archive.Count());
    }

    private static CanonicalMessage Message(string native, string raw, MessageElementKind kind = MessageElementKind.Text,
        string? url = null, DateTimeOffset? observed = null)
    {
        var attributes = new Dictionary<string, string> { ["synthetic_attr"] = Attribute };
        if (kind == MessageElementKind.File) attributes["file_id"] = "synthetic-file";
        if (url is not null) attributes["url"] = url;
        var observation = observed ?? Sent.AddHours(1);
        return new CanonicalMessage(MessageIdentity.CreateStableNative(Group, native), Group,
            "完全合成的课程群", "synthetic-sender", "合成发送人", Sent, observation, observation,
            SourceTextEncoding.CreateElements(0, kind, raw, attributes));
    }

    private static SourceMessageEnvelope Envelope(CanonicalMessage message, string observationId) => new(message,
        new MessageObservation("synthetic-" + observationId, message.MessageId, MessageSourceType.NapCatBackfill,
            "synthetic-batch-" + observationId, "synthetic-native",
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("synthetic:" + observationId))).ToLowerInvariant(),
            "synthetic/v1", "synthetic/v1",
            new SourceTimestampMetadata(Sent.ToString("O", CultureInfo.InvariantCulture), SourceTimestampKind.Iso8601,
                SourceTimeZoneStatus.ExplicitOffset, 0, 7), [], message.LastObservedAtUtc));

    private static string Readable(string value) => value.Replace("\u0001", "⟦U+0001⟧", StringComparison.Ordinal);

    private static void AssertOriginalEquals(CanonicalMessage expected, CanonicalMessage actual)
    {
        Assert.Equal(expected.Identity, actual.Identity);
        Assert.Equal(expected.GroupId, actual.GroupId);
        Assert.Equal(expected.SenderId, actual.SenderId);
        Assert.Equal(expected.ServerTimestampUtc, actual.ServerTimestampUtc);
        Assert.Equal(expected.VisibleText, actual.VisibleText);
        Assert.Equal(expected.Elements.Count, actual.Elements.Count);
        for (var index = 0; index < expected.Elements.Count; index++)
        {
            Assert.Equal(expected.Elements[index].Position, actual.Elements[index].Position);
            Assert.Equal(expected.Elements[index].Kind, actual.Elements[index].Kind);
            Assert.Equal(expected.Elements[index].Text, actual.Elements[index].Text);
            Assert.Equal(expected.Elements[index].Attributes.OrderBy(pair => pair.Key, StringComparer.Ordinal),
                actual.Elements[index].Attributes.OrderBy(pair => pair.Key, StringComparer.Ordinal));
        }
    }

    private sealed class SyntheticDirectory : IDisposable
    {
        private const string Parent = @"D:\QQ-AI-Assistant\Temp\lossless-control-archive-tests";
        private readonly string _directory = Path.Combine(Parent, Guid.NewGuid().ToString("N"));
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        internal SyntheticDirectory()
        {
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), _directory);
            Directory.CreateDirectory(_directory);
        }
        internal EncryptedMessageArchive Open() => EncryptedMessageArchive.OpenForTests(Path.Combine(_directory, "messages.db"), _key);
        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(_key);
            var resolved = Path.GetFullPath(_directory);
            if (!string.Equals(Path.GetDirectoryName(resolved), Parent, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The disposable synthetic path escaped its exact D-drive parent.");
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), resolved);
            if (Directory.Exists(resolved)) Directory.Delete(resolved, recursive: true);
        }
    }
}
