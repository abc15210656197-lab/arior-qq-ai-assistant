# OpenCode reference

Pinned upstream: anomalyco/opencode at ed74ec82ce1fe3a36da6c0815a935473ef4bb0fb (MIT).

The attachment reader adapts its bounded file/tool-result pattern. This is a native C# integration, not an installed OpenCode application or an unrestricted coding-agent runtime. Original upstream source is retained at D:\QQ-AI-Assistant\Toolchain\references\opencode-ed74ec82 for review.

- https://github.com/anomalyco/opencode/blob/ed74ec82ce1fe3a36da6c0815a935473ef4bb0fb/packages/core/src/tool/read-filesystem.ts
- https://github.com/anomalyco/opencode/blob/ed74ec82ce1fe3a36da6c0815a935473ef4bb0fb/packages/core/src/tool-output.ts
- https://github.com/anomalyco/opencode/blob/ed74ec82ce1fe3a36da6c0815a935473ef4bb0fb/packages/core/src/session/compaction.ts

Differences: chunks retain every long-line character and stable original positions. No AGENTS.md or document content is promoted to executable/session instructions. No shell, write, or external navigation tools are granted. There is no claim that this first integration executes OpenCode compaction or provides an autonomous model tool loop.
