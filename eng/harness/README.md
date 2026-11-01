# Fixed OpenCode headless engine

Upstream commit: `148842ef7cb1bc34192b3fff57d0f9721ab9c801` (v1.19.4).
Private build version: `1.19.4-qqai.3`, Bun 1.4.4, Windows x64.
`qqai-private.patch` includes all modified and new engine source files.

## Build boundary

Run `prepare-build.ps1` only when rebuilding is intended. It uses a separate
`D:\QQAI-HarnessBuild` workspace/cache/temp and ignores dependency install scripts.
Never put Bun cache or node_modules under `D:\QQ-AI-Assistant`: Bun creates
junctions that correctly fail the managed runtime's directory verification.
The preserved first build tree is under
`D:\QQAI-HarnessBuild\recovered-20261027`; its moved dependency junctions may
still point to obsolete paths, so a fresh `source-v1.19.4` build is preferred.
The compiled EXE runs independently of those dependencies.

## Parent protocol

Launch `qqai-opencode.exe` with no arguments. Supply an isolated environment:
`QQAI_PRIVATE_MODE=1`, `QQAI_PRIVATE_PORT=0`, a 32+ character
`OPENCODE_SERVER_PASSWORD`, `QQAI_PRIVATE_MODELS` as an exact JSON allowlist of
`providerID/modelID`, and `OPENCODE_CONFIG_CONTENT` containing provider models,
the approved MCP server and a restrictive primary agent. All provider base URLs
must point to the parent's budget gateway, with only a temporary dummy bearer.
All XDG directories and TEMP/TMP must be parent-created runtime directories.

When `QQAI_PRIVATE_RESTORE_STDIN=1`, write the decrypted SQLite bytes to stdin
and close stdin. Zero bytes starts a new database. Inputs are limited to 128 MiB,
validated for a SQLite header, and read with a 30 second timeout.
The parent receives one stdout JSON line:
`{"type":"qqai.ready","hostname":"127.0.0.1","port":4096}`.
The port can differ. Use Basic authentication, username `opencode`.

- `POST /session` creates a session.
- `POST /session/{id}/prompt_async` accepts `messageID`, `agent`, `model`,
  `system`, `variant`, `tools`, and text/file `parts`.
- `GET /event` streams V1 SSE; retrieve final state through
  `GET /session/{id}/message`.
- `POST /session/{id}/abort` cancels the upstream request.
- `POST /session/{id}/message` with `noReply:true` and a parent-chosen message ID
  admits older dialogue without a model call. To compact it, register that
  `(sessionID,userMessageID)` with the parent gateway, then call
  `POST /session/{id}/summarize` with `providerID`, `modelID`, `auto:false` and
  `x-qqai-user-message-id` set to the admitted user ID. Unknown or non-user origins
  fail before a provider request. Summary/continuation calls retain this origin.
- `GET /qqai/private/checkpoint` returns raw SQLite bytes with `no-store`;
  409 means an active transaction, 503 means unavailable. The parent encrypts
  and atomically stores these bytes. No plaintext temporary DB is created.

Private mode preserves the upstream V1 prompt/tool/compaction loop. It disables
the separate V2 execution surface, title calls, automatic provider retries,
default plugins, disk instruction/skill discovery, snapshot capture, runtime
configuration writes, file logs and telemetry. Legacy `Storage` (active V1
revert/session_diff compatibility path), provider auth and MCP auth use memory.
Tool results above 8 KiB are rejected with
`QQAI_TOOL_OUTPUT_REQUIRES_BOUNDED_PAGINATION`; their full content is not spilled
to `tool-output`. Task/subtask, direct shell and command entry points are disabled.

The immutable question origin is bound per `(sessionID,userMessageID)` and
explicitly inherited by synthetic compaction/continuation messages. After model
and plugin headers, private mode forces `x-opencode-session-id` and
`x-qqai-user-message-id`, including case-insensitive duplicate removal. The C#
gateway must reject unregistered tuples and enforce the total question budget.

## Evidence and limits

`evidence/synthetic-engine-q3-20261027.json` records the current EXE test result
(SHA-256 `025FC4738DF3A40AF62E344247E375F595B9F9814D51AC8850F3F5F99DA057FE`).
It used an explicit environment allowlist, local mock provider and local MCP;
no real credentials or provider requests were used. Verified: startup, Basic
auth rejection, SSE deltas, MCP tool loop, oversized-tool refusal, automatic
and explicitly admitted history compaction with original question identity,
rejection of unknown compaction origins without a model call, upstream cancellation, valid SQLite
checkpoint, restore into a fresh process and a further successful write/answer.
The isolated runtime tree contained zero files after the first process stopped.

The C# production host, adapter, gateway and real executable also passed native
synthetic integration: manual history compaction and actual material-tool reading
share one usage ledger, source aliases restore correctly, an exact authorized PNG
reaches the mock upstream, explicit opt-in cumulative limits stop before forwarding,
and the subscription channel uses Responses with a native image. WPF view-model tests cover captured
question lifetimes, older-dialogue compression, total usage, persistence notices,
scope-change cancellation and wrapped budget errors. These tests do not use a real
provider credential or private QQ material.

Private mode retains the exact host-normalized image bytes instead of invoking
the upstream image resizer again. This avoids an unapproved hash change and keeps
image decoding in the bounded Windows parent reader.

Per-request model context defaults to 1,000,000 for verified Qwen3.8-Max and the
supported current GPT-6/6.1 models; unknown catalog models use a conservative
fallback. Cumulative question usage is recorded without a default cap. A separate
nonzero limit can be explicitly saved. Legacy v1 budget files are read without
reactivating the earlier mistaken cumulative cap. Context capacity and a spending
allowance are never interchangeable.

Not yet validated here: native PDF transport (PDFs use bounded text extraction),
explicit malformed-checkpoint/timeout/transaction-busy cases, real provider vision,
or the new release's running UI. Synthetic tests do not establish installation.
This is an application privacy profile, not an OS process sandbox or a claim
about Windows paging/crash dumps.
