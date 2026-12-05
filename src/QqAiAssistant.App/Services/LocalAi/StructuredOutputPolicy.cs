using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace QqAiAssistant.App.Services.LocalAi;

/// <summary>
/// Three-tier structured output constraint policy:
/// 1. Strict <c>json_schema</c> (grammar-constrained JSON matching exact contract)
/// 2. Relaxed <c>json_object</c> (valid JSON object enforcement)
/// 3. <c>PromptOnly</c> (no <c>response_format</c>; relies on prompt template + local strict parser)
/// </summary>
internal enum StructuredOutputTier
{
    JsonSchema = 0,
    JsonObject = 1,
    PromptOnly = 2
}

internal sealed record StructuredOutputSpec(string Name, string SchemaJson, bool JsonObjectOnly = false)
{
    internal JsonElement ParseSchemaElement()
    {
        using var doc = JsonDocument.Parse(SchemaJson);
        return doc.RootElement.Clone();
    }
}

internal static class StructuredOutputPolicy
{
    internal static readonly StructuredOutputSpec FullReadFindingsSpec = new(
        "full_read_findings",
        """
        {
          "type": "object",
          "properties": {
            "findings": {
              "type": "array",
              "items": {
                "type": "object",
                "properties": {
                  "text": { "type": "string" },
                  "sources": {
                    "type": "array",
                    "items": {
                      "type": "object",
                      "properties": {
                        "message_id": { "type": "string" },
                        "quote": { "type": ["string", "null"] }
                      },
                      "required": ["message_id", "quote"],
                      "additionalProperties": false
                    }
                  }
                },
                "required": ["text", "sources"],
                "additionalProperties": false
              }
            },
            "sections": {
              "type": "array",
              "items": {
                "type": "object",
                "properties": {
                  "title": { "type": "string" },
                  "finding_ids": { "type": "array", "items": { "type": "string" } }
                },
                "required": ["title", "finding_ids"],
                "additionalProperties": false
              }
            }
          },
          "required": ["findings", "sections"],
          "additionalProperties": false
        }
        """);

    internal static readonly StructuredOutputSpec FullReadArrangementSpec = new(
        "full_read_arrangement",
        """
        {
          "type": "object",
          "properties": {
            "sections": {
              "type": "array",
              "items": {
                "type": "object",
                "properties": {
                  "title": { "type": "string" },
                  "finding_ids": { "type": "array", "items": { "type": "string" } }
                },
                "required": ["title", "finding_ids"],
                "additionalProperties": false
              }
            }
          },
          "required": ["sections"],
          "additionalProperties": false
        }
        """);

    internal static readonly StructuredOutputSpec FullReadArrangementOverviewSpec = new(
        "full_read_arrangement_overview",
        """
        {
          "type": "object",
          "properties": {
            "sections": {
              "type": "array",
              "items": {
                "type": "object",
                "properties": {
                  "title": { "type": "string" },
                  "finding_ids": { "type": "array", "items": { "type": "string" } }
                },
                "required": ["title", "finding_ids"],
                "additionalProperties": false
              }
            },
            "overview": {
              "type": "array",
              "items": {
                "type": "object",
                "properties": {
                  "text": { "type": "string" },
                  "finding_ids": { "type": "array", "items": { "type": "string" } }
                },
                "required": ["text", "finding_ids"],
                "additionalProperties": false
              }
            },
            "duplicate_groups": {
              "type": "array",
              "items": {
                "type": "object",
                "properties": {
                  "primary_id": { "type": "string" },
                  "duplicate_ids": { "type": "array", "items": { "type": "string" } }
                },
                "required": ["primary_id", "duplicate_ids"],
                "additionalProperties": false
              }
            }
          },
          "required": ["sections", "overview", "duplicate_groups"],
          "additionalProperties": false
        }
        """);

    internal static readonly StructuredOutputSpec FullReadEvidenceReviewSpec = new(
        "full_read_evidence_review",
        """
        {
          "type": "object",
          "properties": {
            "findings": {
              "type": "array",
              "items": {
                "type": "object",
                "properties": {
                  "key": { "type": "string" },
                  "text": { "type": "string" },
                  "sources": {
                    "type": "array",
                    "items": {
                      "type": "object",
                      "properties": {
                        "message_id": { "type": "string" },
                        "quote": { "type": "string" }
                      },
                      "required": ["message_id", "quote"],
                      "additionalProperties": false
                    }
                  }
                },
                "required": ["key", "text", "sources"],
                "additionalProperties": false
              }
            },
            "exclude": {
              "type": "array",
              "items": {
                "type": "object",
                "properties": {
                  "key": { "type": "string" },
                  "reason": { "type": "string", "enum": ["unsupported", "outside_question"] }
                },
                "required": ["key", "reason"],
                "additionalProperties": false
              }
            },
            "placements": {
              "type": "array",
              "items": {
                "type": "object",
                "properties": {
                  "key": { "type": "string" },
                  "topic": { "type": "string" }
                },
                "required": ["key", "topic"],
                "additionalProperties": false
              }
            }
          },
          "required": ["findings", "exclude", "placements"],
          "additionalProperties": false
        }
        """);

    internal static readonly StructuredOutputSpec ChatRoutingSpec = new(
        "chat_routing",
        """
        {
          "type": "object",
          "properties": {
            "route": { "type": "string", "enum": ["direct", "full", "academic_import", "archive_academic_import", "remember"] },
            "answer": { "type": ["string", "null"] },
            "memory_fact": { "type": ["string", "null"] },
            "memory_kind": { "type": ["string", "null"] },
            "memory_key": { "type": ["string", "null"] },
            "memory_scope": { "type": ["string", "null"] }
          },
          "required": ["route", "answer", "memory_fact", "memory_kind", "memory_key", "memory_scope"],
          "additionalProperties": false
        }
        """);

    internal static readonly StructuredOutputSpec ChatRoutingWithWebSpec = new(
        "chat_routing_web",
        """
        {
          "type": "object",
          "properties": {
            "route": { "type": "string", "enum": ["direct", "full", "web", "academic_import", "archive_academic_import", "remember"] },
            "answer": { "type": ["string", "null"] },
            "memory_fact": { "type": ["string", "null"] },
            "memory_kind": { "type": ["string", "null"] },
            "memory_key": { "type": ["string", "null"] },
            "memory_scope": { "type": ["string", "null"] }
          },
          "required": ["route", "answer", "memory_fact", "memory_kind", "memory_key", "memory_scope"],
          "additionalProperties": false
        }
        """);

    internal static readonly StructuredOutputSpec GenericJsonObjectSpec = new(
        "json_object_reply",
        """{"type":"object"}""",
        JsonObjectOnly: true);

    internal static readonly StructuredOutputSpec ProbeSpec = new(
        "capability_probe",
        """{"type":"object","properties":{"ok":{"type":"boolean"}},"required":["ok"],"additionalProperties":false}""");

    internal static readonly StructuredOutputSpec FullReadNoFindingsAnswerSpec = new(
        "full_read_no_findings_answer",
        """{"type":"object","properties":{"answer":{"type":"string"}},"required":["answer"],"additionalProperties":false}""");

    internal static StructuredOutputSpec? SpecFor(AiRequest request)
    {
        if (request.EnablePublicWeb) return null;
        if (request.IsChatRouting) return request.AllowPublicWebRoute ? ChatRoutingWithWebSpec : ChatRoutingSpec;
        if (request.FullReadResponse == FullReadResponseKind.Findings) return FullReadFindingsSpec;
        if (request.FullReadResponse == FullReadResponseKind.Arrangement)
            return request.IncludeFullReadOverview ? FullReadArrangementOverviewSpec : FullReadArrangementSpec;
        if (request.FullReadResponse == FullReadResponseKind.EvidenceReview) return FullReadEvidenceReviewSpec;
        if (request.IsNoFindingsAnswer) return FullReadNoFindingsAnswerSpec;
        if (request.IsAcademicExtraction || request.IsAcademicMemoryLearning ||
            request.IsMemoryEditing || request.IsKnowledgeReading)
            return GenericJsonObjectSpec;
        return null;
    }

    internal static StructuredOutputTier EffectiveTier(StructuredOutputSpec spec, StructuredOutputTier capabilityTier) =>
        spec.JsonObjectOnly && capabilityTier == StructuredOutputTier.JsonSchema
            ? StructuredOutputTier.JsonObject
            : capabilityTier;

    internal static object? BuildOpenAiResponseFormat(StructuredOutputSpec spec, StructuredOutputTier tier) =>
        EffectiveTier(spec, tier) switch
        {
            StructuredOutputTier.JsonSchema => new
            {
                type = "json_schema",
                json_schema = new
                {
                    name = spec.Name,
                    strict = true,
                    schema = spec.ParseSchemaElement()
                }
            },
            StructuredOutputTier.JsonObject => new { type = "json_object" },
            _ => null
        };

    internal static StructuredOutputTier? Downgrade(StructuredOutputTier current) => current switch
    {
        StructuredOutputTier.JsonSchema => StructuredOutputTier.JsonObject,
        StructuredOutputTier.JsonObject => StructuredOutputTier.PromptOnly,
        _ => null
    };

    /// <summary>
    /// Known verified official endpoint defaults. Returns null for custom/unknown third-party gateways
    /// so they can be micro-probed and cached per (endpoint, model).
    /// </summary>
    internal static StructuredOutputTier? OfficialDefaultTier(Uri endpointBaseUri, string modelId)
    {
        var host = endpointBaseUri.Host;
        if (host.Equals("api.openai.com", StringComparison.OrdinalIgnoreCase))
            return StructuredOutputTier.JsonSchema;
        if (host.Equals("api.deepseek.com", StringComparison.OrdinalIgnoreCase))
            return StructuredOutputTier.JsonObject;
        if (host.Equals("aliyuncs.com", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".aliyuncs.com", StringComparison.OrdinalIgnoreCase))
            return QwenAiDefaults.IsApprovedModel(modelId)
                ? StructuredOutputTier.JsonSchema
                : StructuredOutputTier.JsonObject;
        return null;
    }
}

/// <summary>
/// Persists discovered Structured Output tiers per (endpoint, model) on D drive so custom/unknown
/// OpenAI-compatible services do not repeatedly pay probe or 400 downgrade round-trips.
/// </summary>
internal sealed class StructuredOutputCapabilityCache
{
    private const string DefaultPath = @"D:\QQ-AI-Assistant\Data\State\structured-output-capabilities.json";
    internal static readonly StructuredOutputCapabilityCache Shared = new(DefaultPath);

    private readonly string? _filePath;
    private readonly Lock _fileGate = new();
    private readonly ConcurrentDictionary<string, StructuredOutputTier> _entries = new(StringComparer.Ordinal);
    private bool _loaded;

    internal StructuredOutputCapabilityCache(string? filePath = null)
    {
        _filePath = filePath;
    }

    internal static string CacheKey(Uri endpointBaseUri, string modelId) =>
        endpointBaseUri.GetLeftPart(UriPartial.Path).TrimEnd('/').ToLowerInvariant() + "|" + modelId;

    internal bool HasCachedEntry(Uri endpointBaseUri, string modelId)
    {
        EnsureLoaded();
        return _entries.ContainsKey(CacheKey(endpointBaseUri, modelId));
    }

    internal bool NeedsProbe(Uri endpointBaseUri, string modelId) =>
        StructuredOutputPolicy.OfficialDefaultTier(endpointBaseUri, modelId) is null &&
        !HasCachedEntry(endpointBaseUri, modelId);

    internal StructuredOutputTier ResolveTier(Uri endpointBaseUri, string modelId)
    {
        EnsureLoaded();
        if (_entries.TryGetValue(CacheKey(endpointBaseUri, modelId), out var cached))
            return cached;
        return StructuredOutputPolicy.OfficialDefaultTier(endpointBaseUri, modelId) ?? StructuredOutputTier.JsonSchema;
    }

    internal void Set(Uri endpointBaseUri, string modelId, StructuredOutputTier tier)
    {
        EnsureLoaded();
        var key = CacheKey(endpointBaseUri, modelId);
        if (_entries.TryGetValue(key, out var existing) && existing == tier) return;
        _entries[key] = tier;
        SaveBestEffort();
    }

    internal StructuredOutputTier? RecordFailureAndDowngrade(Uri endpointBaseUri, string modelId, StructuredOutputTier failedTier)
    {
        var next = StructuredOutputPolicy.Downgrade(failedTier);
        if (next is { } downgraded)
            Set(endpointBaseUri, modelId, downgraded);
        return next;
    }

    internal void ClearInMemory()
    {
        _entries.Clear();
        lock (_fileGate) _loaded = _filePath is null;
    }

    private void EnsureLoaded()
    {
        if (_filePath is null) return;
        lock (_fileGate)
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                if (!File.Exists(_filePath)) return;
                var json = File.ReadAllText(_filePath);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String &&
                        Enum.TryParse<StructuredOutputTier>(prop.Value.GetString(), ignoreCase: true, out var tier))
                        _entries[prop.Name] = tier;
                }
            }
            catch { }
        }
    }

    private void SaveBestEffort()
    {
        if (_filePath is null) return;
        lock (_fileGate)
        {
            try
            {
                var dir = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var obj = new JsonObject();
                foreach (var pair in _entries.OrderBy(p => p.Key, StringComparer.Ordinal))
                    obj[pair.Key] = pair.Value.ToString();
                var pending = _filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(pending, obj.ToJsonString());
                File.Move(pending, _filePath, overwrite: true);
            }
            catch { }
        }
    }
}
