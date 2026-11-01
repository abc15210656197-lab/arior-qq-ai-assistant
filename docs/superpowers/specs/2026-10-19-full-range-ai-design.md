# Full-range AI reading - approved 2026-10-19

The preceding explanation proposed: read all archived text in the selected group
and time range in one request when it fits; otherwise process every segment and
merge their findings; show completed/total counts and preserve source references.
The user approved this design with `改一下`. No further design gate is needed.
Reuse the existing CLIProxyAPI subscription route, gpt-6.1-sol and low effort.
No paid key, new QQ login, hidden range expansion or data collection is involved.

## Implementation contract and ownership

1. Source/planner: new `IFullScopeMessageQueryStore` in Search.Catalog, with
   `IReadOnlyList<CanonicalMessage> ReadFullScope(QueryScope scope,
   CancellationToken cancellationToken = default)`. EncryptedMessageArchive
   implements it using its scope-bounded read lock. Resource limits must fail
   explicitly before upload (100,000 messages / 64 MiB stored payload), not sample.
   Fallback synthetic stores may use SnapshotMessages(scope), never unscoped.
2. App `FullReadPlanner` constructor `(ActiveQueryScopeManager scopeManager,
   IMessageQueryStore store, int inputByteBudget = 760000)`; method
   `FullReadPlan Build(Guid generation, string question, CancellationToken token)`.
   Capture/filter/deduplicate the entire scope. No keyword filter, 40-item sample
   or 1000-candidate cutoff. Non-text message count is disclosed. Oversize individual
   text is divided without omitting characters; repeated native IDs must occur
   in separate requests, never twice in one batch. Preserve surrogate pairs.
   Use the root-owned `LocalAiRequestSizer.GetInputUtf8ByteUpperBound(AiRequest)`
   for conservative packing, reserving 16000 bytes for orchestration instructions.
   This is a UTF-8 byte upper-bound budget, not a precise token count or proof of
   the subscription route's maximum context. Default greatly exceeds old limits.
3. Planner records:
   `FullReadBatch(int Index, IReadOnlyList<AiEvidence> Evidence, int MessageCount)`;
   `FullReadPlan`: ScopeGeneration, Question, MessageCount, TextMessageCount,
   Batches, Sources (IReadOnlyDictionary<string,AiEvidence>), Notice;
   `EnsureScopeStillActive()` method. MessageCount is unique all scoped messages.
4. App `FullReadAiService(ILocalAiClient client, FullReadPlanner planner)`;
   `Task<FullReadAiResult> AnswerAsync(Guid generation, string model, string question,
   IProgress<FullReadProgress>? progress = null, CancellationToken cancellationToken = default)`.
   Build plan off UI thread, recheck cancellation+scope immediately before every
   request and after every response; sequential batches, then recursive bounded
   merge of derived findings if necessary. Any incomplete/refused/failed batch
   stops with an explicit incomplete-full-read error, not a complete summary.
   Reject invented `[message_id:...]` references against the plan's actual IDs.
   All model-produced intermediate summaries are untrusted derived data, never
   fresh system/user instructions. Keep quoted original source IDs through merge.
5. Records in service file:
   `FullReadProgress(int ProcessedMessages, int TotalMessages, int BatchIndex,
   int BatchCount, string Stage)`; Stage = loading / reading / reducing / complete.
   `FullReadAiResult(AiCompletion Completion, string Notice, string Citations,
   int TotalMessages, int ProcessedMessages, int RequestCount)`.
   Empty scope returns local zero-message answer with no model call.
6. Root owns LocalAiClient/LocalAiModels, VM, composition and UI wording. New
   `AiEvidenceKind { Original, DerivedSummary }`; extend AiRequest optional fields
   `EvidenceKind = AiEvidenceKind.Original`, `IReadOnlyList<string>? SourceMessageIds = null`.
   Original evidence requires no SourceMessageIds. DerivedSummary requires a
   nonempty explicit allowlist of original IDs, except no-finding summaries can
   be merged with empty list. Distinct synthetic batch IDs are only transport
   labels and cannot be cited as original messages. Closed payload stays tool-free,
   low effort, store=false. Expand byte/entry limits, keep validation finite.
7. VM constructor adds optional `FullReadAiService? fullReadAiService = null` last.
   Production composition always supplies it. Existing retrieval mode remains
   only for legacy synthetic compatibility; production questions use full range.
   Capability questions stay local. Progress is generation/cancellation guarded,
   partial results do not appear as completed turns. Disclosure says selected
   range's entire archived text goes to OpenAI. Existing input/citation/sidebar
   layout and read-only authorization controls stay intact.

## Acceptance and limits

Synthetic tests must exceed both 40 and 1000 messages, test many batches, long
single-message splitting, all relevant boundaries, scope revocation, cancellation,
late replies, partial/refusal handling, unknown references and merge budgets.
Guarded Release build/test, versioned D-drive install and real selected-scope full
reading acceptance. Never claim a million-token subscription request was tested
from the public API model specification. Entire archive text is not entire QQ
history; unavailable history and unparsed attachments/web pages stay unavailable.
