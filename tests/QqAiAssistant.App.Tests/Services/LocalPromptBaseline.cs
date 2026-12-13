using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;

namespace QqAiAssistant.App.Tests.Services;

// This adapter has no provider, HTTP client, live settings or archive handle.
// An interrupted request records no candidate cards, no negative verdict and no score.
internal static class LocalPromptBaseline
{
    internal sealed record Settings(int Quiet, int Settle, int MaxAge, int Community, string Model, string Effort);
    internal sealed record Profile(string College, string Gender);
    internal sealed record Message(string Id, string Lane, string Topic, string Group, string Channel, DateTimeOffset At,
        string GroupName, string Sender, string SenderId, string Text, string[] Pictures, string? Document, string[] ElementKinds);
    internal sealed record Input(int Schema, Settings Settings, Profile Profile, Message[] Messages, Dictionary<string, string> Material);
    internal sealed record Packet(DateTimeOffset At, string Channel, Message[] Anchors, string[] Transcript);
    internal sealed record Stamp(string Fingerprint, string Rules, int Evidence, int Pictures, int Bytes);
    internal sealed record Attempt(DateTimeOffset At, string Channel, string[] Receipts, int Context, int Documents, Stamp Request);
    internal sealed record Probe(string Through, Attempt[] Requests);
    internal sealed record Run(int Round, string Fingerprint, Attempt[] Packets, Probe[] Prefixes);
    internal sealed record Report(string Mode, string Input, string Software, int ModelCalls, int Scored, Run[] Runs);

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    internal static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static string Hash(string text) => Digest(Encoding.UTF8.GetBytes(text));

    private sealed class RequestReady : Exception;

    private sealed class StopBeforeInference : ILocalAiClient
    {
        internal Stamp? Capture { get; private set; }

        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("No model catalogue in offline mode.");

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            if (Capture is not null || !request.IsAcademicExtraction || request.Evidence.Count == 0)
                throw new InvalidDataException("Expected one nonempty extraction request.");
            var instructions = AcademicExtractionWire.InstructionsFor(request);
            var user = AcademicExtractionWire.BuildUserContent(request, Json);
            if (string.IsNullOrWhiteSpace(instructions) || string.IsNullOrWhiteSpace(user))
                throw new InvalidDataException("Empty prompt.");
            var rules = Hash(instructions + "\n" + request.Question + "\n" + request.AcademicBatchExtraRules);
            var photos = request.AcademicImages.Select(i => i.Sha256).ToArray();
            var fingerprint = Hash(JsonSerializer.Serialize(new { request.ModelId, request.ReasoningEffort,
                request.MaximumOutputTokens, rules, user, photos }, Json));
            Capture = new(fingerprint, rules, request.Evidence.Count, photos.Length,
                Encoding.UTF8.GetByteCount(instructions) + Encoding.UTF8.GetByteCount(user));
            throw new RequestReady();
        }
    }

    private static AcademicSource Source(Message m) => new(m.Id, m.Group, m.GroupName, m.At.ToUniversalTime(),
        PublisherKey: Hash(m.SenderId), IsCommunity: m.Channel == "community");

    private static AcademicNotice Plain(Message m) => new(Source(m), m.Text, m.Sender) { ReadsWebLinks = false };

    internal static Packet[] Plan(Input input)
    {
        var items = input.Messages;
        if (input.Schema != 1 || input.Settings is not { Quiet: 10, Settle: 60, MaxAge: 20, Community: > 0 and <= 10080 } ||
            items.Length == 0 || items.Any(m => m.Channel is not ("official" or "community") ||
                string.IsNullOrWhiteSpace(m.Group) || string.IsNullOrWhiteSpace(m.Id) || string.IsNullOrWhiteSpace(m.Lane)) ||
            items.DistinctBy(x => x.Id).Count() != items.Length)
            throw new InvalidDataException("Unknown message identity, channel or queue settings.");
        var packets = new List<Packet>();
        foreach (var lane in items.GroupBy(m => m.Lane))
        {
            var official = lane.Where(m => m.Channel == "official").OrderBy(m => m.At).ThenBy(m => m.Id, StringComparer.Ordinal).ToArray();
            var receipts = official.Select((m,i) => new LocalPromptReplayClock.Arrival(m.Id, i+1, m.Group, m.Channel, m.At)).ToArray();
            var links = receipts.ToDictionary(r => r.Key, r => official[r.Number-1]);
            foreach (var packet in LocalPromptReplayClock.Schedule(receipts))
                packets.Add(new(packet.At, "official", packet.Steps.Select(k => links[k]).ToArray(), []));

            var community = lane.Where(m => m.Channel == "community").OrderBy(m => m.At).ToArray();
            if (community.Length == 0) continue;
            // No historical polling cursor is invented. A reproducible clock starts at
            // the preceding local midnight. Advance only through already delivered rows.
            var first = community[0].At.ToOffset(TimeSpan.FromHours(8));
            var cursor = new DateTimeOffset(first.Date, first.Offset).ToUniversalTime();
            var processed = new HashSet<string>(StringComparer.Ordinal);
            var map = community.ToDictionary(m => m.Id);
            var iteration = 0;
            while (processed.Count < community.Length)
            {
                if (++iteration > 10000) throw new InvalidDataException("Unbounded community clock.");
                var now = cursor.AddMinutes(input.Settings.Community);
                var start = AcademicWorkflowController.CommunityReadStart(cursor, now, input.Settings.Community)
                    ?? throw new InvalidDataException("Community window not due.");
                var arrived = community.Where(m => m.At <= now).Select(Plain).ToArray();
                foreach (var batch in AcademicCommunityReadBatch.Plan(arrived, start, processed,
                             _ => AcademicReadingOptions.DefaultCommunityOverlapMessages))
                {
                    var selected = batch.Anchors.Select(n => map[n.Source.MessageId]).ToArray();
                    packets.Add(new(now, "community", selected, batch.Transcript.Select(n => n.Source.MessageId).ToArray()));
                    foreach (var anchor in selected)
                        if (!processed.Add(anchor.Id)) throw new InvalidDataException("Duplicate community receipt.");
                }
                if (community.Any(m => m.At <= now && !processed.Contains(m.Id)))
                    throw new InvalidDataException("Missing community receipt.");
                cursor = now;
            }
        }
        var actual = packets.SelectMany(p => p.Anchors).Select(m => m.Id).Order(StringComparer.Ordinal);
        if (!actual.SequenceEqual(items.Select(m => m.Id).Order(StringComparer.Ordinal)))
            throw new InvalidDataException("Incomplete replay.");
        return packets.OrderBy(p => p.At).ThenBy(p => p.Anchors[0].Id, StringComparer.Ordinal).ToArray();
    }

    private static CanonicalMessage Canonical(Message m)
    {
        var conversation = new ConversationRef("20269999", ConversationKind.Group, m.Group);
        var at = m.At.ToUniversalTime();
        return new(MessageIdentity.CreateStableNative(conversation.ScopeKey, "replay:" + m.Id),
            conversation.ScopeKey, m.GroupName, m.SenderId, m.Sender, at, at, at,
            [new MessageElement(0, MessageElementKind.Text, m.Text)], conversation);
    }

    private static AcademicNotice Notice(Message m, Packet packet, Input input, List<HarnessImageAsset> photos)
    {
        var images = new List<HarnessImageAsset>();
        foreach (var sha in m.Pictures)
        {
            var data = Convert.FromBase64String(input.Material[sha]);
            if (Digest(data) != sha) throw new InvalidDataException("Corrupt image.");
            var mime = data[0] == 137 ? "image/png" : data[0] == 255 ? "image/jpeg" :
                throw new InvalidDataException("Unsupported picture.");
            var asset = new HarnessImageAsset(sha, "attachment_" + sha + "_1", mime, data, 65536);
            images.Add(asset);
            photos.Add(asset);
        }

        var text = m.Text;
        if (m.Document is { Length: > 0 } document)
            text += "\n[随消息所附文档正文]\n" + document;
        IReadOnlyList<AcademicNotice> context = [];
        if (packet.Channel == "official")
        {
            var neighbors = input.Messages.Where(x => x.Lane == m.Lane && x.Topic == m.Topic &&
                    x.Group == m.Group && x.At <= packet.At && x.Id != m.Id &&
                    !packet.Anchors.Any(a => a.Id == x.Id))
                .OrderBy(x => x.At).Select(Canonical).ToArray();
            if (neighbors.Length != 0)
                context = AcademicNoticeContextSelector.Select(Canonical(m), m.GroupName, neighbors,
                    AcademicCommunityReadBatch.MaximumCombinedCharacters);
        }
        return Plain(m) with
        {
            Text = text, Context = context.Count == 0 ? null : context, VisualImages = images,
            IsMaterialOnlyMessage = images.Count > 0 && m.ElementKinds.All(kind => kind == "image")
        };
    }

    internal static async Task<Attempt> CaptureAsync(Input input, Packet packet)
    {
        if (packet.Anchors.Any(m => m.At > packet.At || m.Channel != packet.Channel))
            throw new InvalidDataException("Future or mixed-channel receipt.");
        var assets = new List<HarnessImageAsset>();
        try
        {
            var anchors = packet.Anchors.Select(m => Notice(m, packet, input, assets)).ToArray();
            var transcript = packet.Transcript.Select(id => input.Messages.Single(m => m.Id == id)).ToArray();
            if (transcript.Any(m => m.At > packet.At || m.Group != packet.Anchors[0].Group || m.Lane != packet.Anchors[0].Lane))
                throw new InvalidDataException("Unbound transcript.");
            var client = new StopBeforeInference();
            var extractor = new AcademicNoticeExtractor(client, materials: null, reviewSchedules: true);
            var memory = $"# 个人背景\n- {input.Profile.College}，{input.Profile.Gender}。\n";
            var cfg = input.Settings;
            try
            {
                if (packet.Channel == "community")
                    await extractor.ExtractCommunityChronologicalAsync(anchors, transcript.Select(Plain).ToArray(),
                        default, memory, null, cfg.Model, cfg.Effort, verifyWithProgram: true, verifyWithAi: true);
                else
                    await extractor.ExtractAsync(anchors, workspaceMemory: memory, modelId: cfg.Model,
                        reasoningEffort: cfg.Effort, acceptPartialResults: true, verifyWithProgram: true,
                        verifyWithAi: true, useQueueForRepair: true, allowMultipleOfficialGroups: true);
                throw new InvalidDataException("Extractor skipped the request.");
            }
            catch (RequestReady)
            {
                var stamp = client.Capture ?? throw new InvalidDataException("No request captured.");
                if (stamp.Pictures < assets.Count) throw new InvalidDataException("Dropped image.");
                return new(packet.At, packet.Channel, packet.Anchors.Select(m => m.Id).ToArray(),
                    anchors.Sum(n => n.Context?.Count ?? 0) + transcript.Length, packet.Anchors.Count(m => m.Document is not null), stamp);
            }
        }
        finally
        {
            foreach (var asset in assets) asset.Dispose();
        }
    }

    // Some arrivals are only observed together. For diagnosis, stop the input stream
    // at each such receipt and flush normally. The production packet is kept intact.
    // This is driven by timestamps and opaque source relationships, never the rubric.
    internal static async Task<Probe[]> PrefixesAsync(Input input, IReadOnlyList<Packet> plan)
    {
        var when = plan.SelectMany(p => p.Anchors.Select(m => (m.Id, p.At))).ToDictionary(pair => pair.Id, pair => pair.At);
        var probes = new List<Probe>();
        foreach (var family in input.Messages.GroupBy(m => (m.Lane, m.Topic)))
        {
            var ordered = family.OrderBy(m => m.At).ToArray();
            for (int n = 1; n < ordered.Length; n++)
            {
                var prefix = ordered[..n];
                var arrived = prefix.Max(m => when[m.Id]);
                if (ordered.Skip(n).All(m => when[m.Id] > arrived)) continue;
                var pics = prefix.SelectMany(m => m.Pictures).ToHashSet(StringComparer.Ordinal);
                var only = input with
                {
                    Messages = prefix,
                    Material = input.Material.Where(x => pics.Contains(x.Key)).ToDictionary()
                };
                var packets = new List<Attempt>();
                foreach (var packet in Plan(only)) packets.Add(await CaptureAsync(only, packet));
                probes.Add(new(prefix[^1].Id, packets.ToArray()));
            }
        }
        return probes.ToArray();
    }

    internal static async Task<Report> ExecuteAsync(byte[] bytes)
    {
        var runs = new List<Run>();
        for (var round = 1; round <= 3; round++)
        {
            var input = JsonSerializer.Deserialize<Input>(bytes, Json) ?? throw new InvalidDataException("No input.");
            var packets = Plan(input);
            var records = new List<Attempt>();
            foreach (var packet in packets)
            {
                try { records.Add(await CaptureAsync(input, packet)); }
                catch (Exception ex)
                {
                    // Avoid emitting private payloads in console or test result failures.
                    throw new InvalidDataException($"Packet {records.Count + 1} stopped at {ex.TargetSite?.DeclaringType?.Name} ({ex.GetType().Name}).");
                }
            }
            var prefixes = await PrefixesAsync(input, packets);
            var print = Hash(JsonSerializer.Serialize(new { records, prefixes }, Json));
            if (runs.Any(r => r.Fingerprint != print)) throw new InvalidDataException("Three offline runs diverged.");
            runs.Add(new(round, print, records.ToArray(), prefixes));
        }
        return new("offline-only", Digest(bytes), typeof(AcademicNoticeExtractor).Module.ModuleVersionId.ToString("D"), 0, 0, runs.ToArray());
    }
}
