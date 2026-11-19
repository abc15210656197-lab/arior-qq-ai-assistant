# Local read-only MCP host

## Separate Arior control host

Run `QqAiAssistant.Mcp.exe --arior-control` (or `--stdio --arior-control`)
to expose only `arior_status`, `arior_list_group_memories`,
`arior_get_group_memory`, `arior_retry_failed_recent_week`,
`arior_pause_memory`, `arior_reset_review_rule_learning`, `arior_retry_group_backfill`, and `arior_list_backfill_issues`. This mode does not expose the eight archive tools,
read an archive itself, launch the desktop app, or operate windows or input devices.
Retry and pause return the accepted job state promptly; query status to observe
completion. A timeout can occur after acceptance, so check status before retrying.
The review-rule reset clears only the current account's learned review rules and
learning records, after the application has safely stopped rule learning. It leaves
group backgrounds and user additions intact and reports verification counts.
The tool takes no account, group, filesystem, or reset-scope argument.

`arior_retry_group_backfill` requires the group ID and exact UTC bounds of an existing failed or paused request for a visible group in the current account. `arior_list_backfill_issues` lists those requests (visible groups, last 14 days, at most 100): group ID, exact bounds, state and reason code only. It uses the saved checkpoint when available. `arior_status` reports the terminal receipt and archived message count without returning message content.

The already-running app owns a CurrentUserOnly named pipe named
`arior-control-v1-` plus the lowercase SHA-256 of the current Windows user's SID
encoded as UTF-8. One connection carries one newline-delimited JSON request
`{"tool":"arior_status","arguments":{}}` and a complete MCP `CallToolResult`.
Requests are limited to 16 KiB and responses to 2 MiB. Connection and request
timeouts default to two and ten seconds. The local client never accepts a remote
server address; unavailable service errors contain no paths or exception details.
All groups and mutations are validated by the live app before returning results.

## Authorized archive read host

The executable accepts `--stdio` and emits only newline-delimited JSON-RPC on
stdout. This standalone composition deliberately has an empty archive and no
authorized scope. Production uses `--stdio --pipe qq_ai_archive_v1`: only the
eight bounded tool reads are forwarded to the already running GUI. Opening the
proxy does not open an archive, authorize a scope, or launch QQ/NapCat.

The GUI constructs `McpNamedPipeServer(McpNamedPipeOptions.DefaultPipeName,
scopedMcpToolService)` and owns the cancellation token passed to `RunAsync`.
Cancel and await that task before disposing the archive. Alternatively the server
accepts `Func<string, JsonElement, CancellationToken, ValueTask<JsonObject>>`.
The GUI remains the only owner of the live scope and archive; the MCP process
never receives a OneBot token, encryption key, unrestricted database or writer.

The client uses `PipeOptions.CurrentUserOnly` and fixes its server to local `.`.
On Windows the server's small native factory applies an explicit user-only,
protected DACL, denies Network logon, disables handle inheritance, and sets
`PIPE_REJECT_REMOTE_CLIENTS` before exposing the handle. It preserves the owner
identity required by the CurrentUserOnly client, without granting an elevated
owner group's members access. The portable server fallback uses
`PipeOptions.CurrentUserOnly`. Names must begin `qq_ai_`, contain only ASCII letters, digits, `_` or
`-`, and fit 100 characters. One connection carries one length-prefixed UTF-8
JSON request: at most 64 KiB request, 512 KiB response, four clients by default,
two seconds to connect and 15 seconds per request. Custom limits cannot exceed
30 seconds or 16 clients. Tool results still obey the smaller 128 Ki-character
service limit. Duplicate JSON properties, extra envelope fields, unknown tools,
oversized frames and malformed responses fail closed. Error text uses a fixed
safe vocabulary and never includes exception messages, paths, tokens or source
text. Cancellation suppresses a late result; idle or disconnected clients close
without logging their frames. The server delegate must obey cancellation and
the scope service rechecks the current generation after preparing each result.

Current-user-only IPC protects against other Windows users, not a malicious
process already running as the same user. No HTTP or TCP listener is introduced.
Windows remote-client flag reference: [CreateNamedPipe](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-createnamedpipew).

`ScopedMcpToolService` accepts the existing `ActiveQueryScopeManager`,
`IMessageQueryStore`, and optional `IMcpArchiveMetadataStore`. It does not accept
an account token, database key, unrestricted network client, or writer. Metadata
records are filtered by their authorized group/time or by their source message.
Unparsed attachment text is never downloaded or parsed as a side effect.

Coverage records may include `RequestedStartUtc`/`RequestedEndUtc`. These are
filtered by half-open overlap with the authorized query and returned clipped to
that query; a later backfill observation timestamp does not hide a historical
request. The response labels such a window `requested_not_verified_coverage`
and keeps completeness `not_asserted`. An unknown observation timestamp is
returned as null, never fabricated from the request end or the current time.
Existing four-argument records remain point observations filtered by query time.
Sync status, in contrast, returns only the latest diagnostic for each authorized
group even for a historical query, explicitly labeled as current diagnostics,
not evidence of historical connectivity or message completeness. Neither read
loads chat content, and both recheck the active generation before returning.

The eight tool names and strict input schemas are defined by `McpToolCatalog`.
The historical `qq_list_scope_groups` name is retained for compatibility; its
`conversations` field includes typed group/private scope keys, while `groups`
contains only group chats. List results support `offset` and `maximum_results`
with `next_offset` so large directories are not silently cut to three items.
Search accepts `conversation_ids` for both kinds or the legacy group-only
`group_ids`, never both. The active scope exposes `conversation_ids`; private
peers are never represented as a raw group QQ number. Directory visibility does
not grant an AI scope or upload new chats. The GUI continues to own and revoke
each selected conversation/time scope, up to the explicit local resource limit.
Only `qq_get_active_scope` accepts no arguments. Every other tool requires the
current random generation; narrowing, object ownership, context permission,
output size and post-read generation checks are enforced server-side. Attachment
metadata and text results include source citations, without local file paths or
download URLs.

Protocol references checked on 2026-10-12:

- [Modern versioning](https://modelcontextprotocol.io/specification/2026-07-28/basic/versioning):
  per-request protocol version and capabilities; unsupported version error `-32022`.
- [Discovery](https://modelcontextprotocol.io/specification/2026-07-28/server/discover):
  `server/discover`, supported versions, capabilities and server metadata.
- [Modern STDIO](https://modelcontextprotocol.io/specification/2026-07-28/basic/transports/stdio):
  UTF-8 newline framing, protocol-only stdout, cancellation and EOF shutdown.
- [Tools](https://modelcontextprotocol.io/specification/2026-07-28/server/tools):
  complete results, schemas, structured content, protocol/tool error separation.
- [Legacy lifecycle](https://modelcontextprotocol.io/specification/2025-11-25/basic/lifecycle):
  `initialize` / `notifications/initialized`, supported-version fallback.

The implementation supports modern `2026-07-28` requests plus legacy
`2025-11-25` and `2025-06-18` handshakes. It advertises only tools. It offers no
sampling, elicitation, task, network, resource, configuration, or mutation method.
The host creates no Codex configuration and authorizes no scope by itself.
