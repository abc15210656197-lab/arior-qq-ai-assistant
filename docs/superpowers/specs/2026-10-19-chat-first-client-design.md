# Chat-first native client - approved 2026-10-19

The user approved the displayed central-chat concept with `按这版实现`.
This is an evolution of the existing WPF client, not a replacement web app.

## Layout and interaction

- Compact white university-branded header; retain the unofficial-app disclosure.
- Approximately 286 px pale sidebar: selected groups, precise reference time and
  sliders, actual local archive availability, explicit use-archived-range action.
- Collection/authorization and original-text search remain available in folded
  sidebar sections. Do not change their authorization semantics.
- The main surface is the conversation, not four numbered setup stages.
- The bottom composer and model toolbar remain visible without page scrolling.
  Enter sends; Shift+Enter inserts a newline. IME composition must not send.
- Readable per-turn answers, retrievable citations and cancellable busy state.
  History exists only in memory (maximum 30 turns). New questions retain prior
  displayed turns; scope, permission and model changes clear them. Each model
  request independently retrieves evidence; prior turns are not extra evidence.

## Model and archive correctness

- Prefer the actually listed `gpt-6.1-sol`; all completion payloads fix
  `reasoning_effort` to `low`. No paid API key or implicit model substitution.
- Exact capability/scope questions are answered locally from selected scope and
  metadata, including without a model connection. They are not message keywords.
- Distinguish no archived messages in the selected range from archived messages
  without matching evidence. Neither implies QQ history is complete.
- Archive count and date metadata use parameterized COUNT/MIN/MAX without
  reading message bodies. Stale asynchronous metadata must not replace new scope.
- `使用已有归档时间` requires an explicit click. Never widen a range or sync QQ
  merely because a question has no evidence.
- Preserve D-drive encrypted storage, existing subscription credentials and
  current network route. No QQ sending, attachment parsing or AstrBot expansion.

## Acceptance

Run the existing guarded Release build/test wrappers. Install to a new versioned
D-drive release, retain rollback and update the existing desktop shortcut.
Verify the real native window (normal and minimum size), zero-range explanation,
local capability response, preferred model and a real cited model response.
Do not label the entire original system production-ready solely from this UI
delivery; unimplemented attachment, link and other integrations stay disclosed.
