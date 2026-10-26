# Local attachment reading and bounded AI evidence

User approval: the preceding proposal was accepted with “开始吧” on 2026-10-26. Implement local parsing, bounded reading, exact source locations and the existing cumulative question budget. Preserve complete-reading semantics; no keyword sampling is introduced into the existing chat workflow.

## Approach

Use the existing WPF application, encrypted D-drive archive and full-read planner. Adapt the bounded-read and external-original pattern from OpenCode (MIT), with a pinned source reference and license notice. Running an entire coding agent would add unrelated executable tools and a second provider/session system. A native bounded attachment reader integrates directly with existing account, scope, history and budget controls.

## First usable delivery

- Local file picker in the composer; per-message QQ attachment actions in the inbox. Downloading and parsing are explicit user actions, never automatic download of every received file.
- Text/Markdown/CSV/JSON, PDF text pages, DOCX paragraphs/tables, PPTX slides and XLSX cells; images and scanned PDF pages use local Windows OCR where available. Report non-text/unsupported content and extraction limitations; OCR is not a claim to visual understanding.
- A local encrypted page/chunk repository, independent of the original message text. Identity includes account, source message (when present), element position, content hash and parser version. Never put whole parsed files in an MCP metadata snapshot.
- Bounded paginated text read/search with stable next offsets and exact page/slide/cell locators. Preserve long lines across chunks instead of silently cutting them off.
- Selected parsed units enter full-read evidence and provider-specific packing/1000000-token question budgeting. A cancelled/failed/incomplete extraction is visibly incomplete and must not be presented as complete attachment review.
- Read state and attachment source anchors remain distinct from QQ history synchronization colors. Selecting local files means including those files in the question; QQ scope authorization is checked separately for QQ-origin files.
- Old conversation turns contain only bounded cited extracts and source locators, not a second copy of every full document. Original parsed chunks remain local and encrypted.

## Boundaries

Maximum source size 100 MiB, bounded XML/archive expansion, per-page chunks at most 8000 characters, maximum parsed text 32 MiB per document, at most 16 selected documents per question. Limits fail clearly and preserve no false complete status. Parsing/downloading is cancellable and runs off the UI thread. Download redirects are disabled; only recognized QQ public download hosts are accepted, and no remote URL or filesystem path is model-controlled.

The initial transport remains text evidence. Direct image interpretation requires an explicitly vision-capable route and will not be inferred from a model name or replaced silently by OCR. The UI labels local OCR as text recognition and reports visual content as unreviewed.

## Validation

Synthetic PDF/Office/text/image fixtures; exact page/paragraph/cell locators; long-line and multibyte boundaries; malicious ZIP/XML bounds and external relationship exclusion; encrypted cache readback/account isolation; scope revocation; full-read source/citation/budget checks; no-text and partial OCR behavior; cancelled imports; real UI attachment selection with a synthetic file. No private attachment or model completion is needed for regression tests.

## Review

No new shell execution tools, no background upload, no changes to QQ sending or login. Existing unrelated dirty work stays untouched. Do not restart the user's running assistant until replacement files are ready and current work is safe to close.
