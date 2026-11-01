# Complete read-only harness release checkpoint

The user clarified that one million tokens means model context capacity, not a cumulative question allowance. This clarification overrides the previous budget interpretation.

## Result

- Installed next-launch release: `D:/QQ-AI-Assistant/App/release-20261027-103125-f2224a8d68cd4d07bc7766555034f221`.
- 54 files, 197,436,315 bytes; manifest SHA-256 `FC883889F23C511E75F9E3E9F28EE01D93E7095D3B770D2EE86201CA0CAB6B70`.
- Independent post-install readback checked every payload file, engine hash, desktop target/arguments/working directory and preserved shortcut backup. Receipt: `D:/QQ-AI-Assistant/Temp/verify-complete-harness-next-launch-20261027.json`.
- No assistant or QQ process was started, stopped or restarted. No archive was opened by installation. Initial process inventory was empty; do not describe the receipt as proof that a running reception session continued.
- Desktop entry points to the new version for the next normal launch. The new release's live QQ/AI UI has not been started or verified in this turn.

## Changes

- `Services/Harness/`: fixed upstream OpenCode v1.19.4 with parent-owned process/job, streamed session execution, immutable question identity, bounded material MCP tools, automatic/manual compaction, provider gateway and encrypted checkpoints/memory.
- `HarnessModelContextPolicy`, `HarnessRuntimeHost`, `HarnessProviderRequestPolicy`: verified Qwen3.8-Max and listed current GPT-6/6.1 models use a one-million-token context; unknown catalog entries retain a conservative fallback. Context protection counts input, output and reasoning reserve separately from cumulative usage.
- `AiQuestionBudget*`, `MainWindowViewModel.AiBudget`, model settings: optional cumulative cap defaults to zero (disabled). Old v1 cap preferences are read without reactivating the mistaken cap; the old file is preserved. An explicitly saved nonzero v2 setting remains available. Usage reporting and uncertain-call handling remain active.
- App composition and `MainWindowViewModel.Harness/LocalAi`: catalog facade starts a distinct scope-bound question client; complete reading, older-history compression and merging share its accounting. Wrapped errors retain root usage. Optional checkpoint/cache failures preserve a valid answer and in-memory derived history, with a saved notice.
- `AttachmentImageReader`, file library/workspace and live QQ attachment reader: encrypted original retention, logical/physical space accounting, cache clear/reparse/delete, exact source-position cache reuse, read-only native QQ image URL refresh, bounded in-memory native image preparation.
- Private engine q3 skips its own image resizer because the Windows parent already normalized and authorized exact image bytes. Engine SHA-256: `025FC4738DF3A40AF62E344247E375F595B9F9814D51AC8850F3F5F99DA057FE`, 160,555,520 bytes. Complete patch exported and reverse-check verified.
- `Install-VersionedLive.ps1 -NextLaunch` creates an independent version and commits only the future desktop target; prior payloads and the archive remain untouched. Normal installation still requires stopped clients.
- The two time sliders and the composer’s existing outer geometry were preserved.

## Verification

- Current native EXE: 13 mock-provider calls, SSE, material MCP, oversized-tool refusal, compaction origin enforcement, abort, SQLite in-memory checkpoint/restore and zero plaintext runtime files: `eng/harness/evidence/synthetic-engine-q3-20261027.json`.
- Real C# host + real native EXE + real gateway/MCP, using synthetic provider responses: Qwen native PNG exact hash, compaction/tool-loop shared usage and citation restore, explicit opt-in limit refusal before forwarding, subscription Responses transport. WPF view-model scope/cancel/history/accounting tests passed. Native tests were explicitly enabled, not counted from skips.
- Final changed adapter/native/file tests: 21/21 passed, including native image through subscription Responses and actual local text-file import → encrypted original → cache clear → reparse → deletion while preserving source.
- Full App regression: 1,350 passed; one new test tried reading its synthetic database before closing SQLCipher. The fixture was corrected and passed in the final 21-test run. Five opt-in native tests were skipped by the default full run; four current native cases passed separately. The older legacy native fixture was not rerun.
- OneBot: 217/217 passed. Installer: 52 pure scenarios, 132 assertions passed. Source path policy passed.
- No actual provider credential, real QQ message body or external model request was used by these tests. Real QQ attachment retrieval and the installed release's live provider/UI behavior still need confirmation on its next normal launch.

## Capacity evidence

- [Qwen3.8-Max official model limits](https://help.aliyun.com/zh/model-studio/qwen3-8-max): one-million context; thinking/input/output limits documented separately.
- [GPT-6.1 Sol official model limits](https://developers.openai.com/api/docs/models/gpt-6.1-sol): 1.05-million context, configured here to the requested one-million default.

The configuration and local/mock tests do not claim an actual million-token provider request was billed or successfully executed.
