# Complete harness integration, file library and composer arrangement

User requests: automatic context compression; QQ file/image reading; a local file manager to control space; transplant as much of the complete harness as possible for a Codex-like experience; rearrange only the input area using the supplied Codex reference. Explicit constraint: both time sliders must remain unchanged. The earlier small native-reader-only approach is superseded for execution architecture; its encrypted archive/parsers/coverage guards remain useful adapters.

## Engine

Pin a complete OpenCode engine and its matching source/API, initially official v1.19.4. Run a private loopback sidecar behind the WPF interface. Preserve native agent loop, streaming, sessions, compaction and abort. Do not reimplement these as scattered UI simulations. Keep OpenCode's terminal UI separate; our existing university/QQ interface is the client.

Only C# holds real provider credentials, question-budget leases, source authorizations and immutable citation/coverage registries. Every model call, including tools, compaction and title generation, passes through the same local budget gateway. The OpenCode process gets temporary local credentials. Original selected QQ message and attachment text remains fully readable; agent-selected subsets cannot be labelled complete reading.

Use new isolated engine sessions on scope/provider/model/asset changes so older data is not carried into a narrower authorization. Cancellation must abort the engine run and seal in-flight budget state. Do not confuse stopping display with cancelling work. One million tokens remains the default cumulative question limit, including compaction and intermediate calls; unknown usage stops further calls.

## Persistence and disk

Do not feed real user data to the unmodified engine until its persistence is verified. OpenCode's default SQLite, logging and oversized-tool output writes differ from the application's encrypted-storage contract. Prototype with synthetic data, then use an in-memory DB and a minimal source patch for in-memory restore/export and encrypted parent-managed checkpoints. Disable plaintext source/tool-output spooling; QQ/library tools return bounded content with continuation. Disable project/global instruction discovery in the isolated profile, unrelated writing/shell tools, sharing and automatic updates.

All runtime, source, cache, temp and data artifacts are on the managed D drive. Read actual bytes: current free space is only about one GiB beyond the 15-GiB startup reserve, so quotas must reserve startup and temporary-work space. Do not delete older backups or user files automatically to make room.

The file library manages assistant-owned encrypted original copies, parsed text and previews. Display original/preview physical file sizes, parsed logical bytes, database/WAL physical bytes and engine state separately. Clearing SQL rows creates reusable database pages; it does not claim immediate disk shrinkage. No automatic VACUUM. User originals outside the managed library are never removed. Cache clearing and permanent removal are distinct user actions, blocked during active use and confirmed for original-copy removal. Default quota is conservative and can be changed; falling below a quota pauses imports instead of deleting originals.

QQ images need refreshed source locations when expired, bounded download, actual image input where supported, and an explicit OCR-only/visual-unread state when not. File/image originals are retained encrypted for later viewing and reparse. File-library selection is explicit asset authorization, distinct from arbitrary access to QQ or the filesystem.

## Composer

Keep both sliders, their coordinate mapping, timeline host, help layer and outer height exactly as they are. Reorder only the editor: left plus menu for attachments/library/pre-send synchronization; right combined provider/model/effort selector; one circular purple send/stop slot with white icon. Preserve drafts, attachment preview/removal, real commands and accessibility names. No inactive voice button and no false full-access label.

## Acceptance

First prove the pinned engine starts with isolated D paths and a working version-matched OpenAPI. Then synthetic tests for tools, stream, compaction, abort, checkpoint restart, no private marker in plaintext files, complete budget attribution and scope isolation. Test encrypted original retention, library quotas and truthful logical/physical storage accounting. Regression-test both slider instances/geometry, composer widths, drafts and stop/send behavior. Live private attachments are only used after these guards pass; do not mark a prototype or one successful build as complete integration.
