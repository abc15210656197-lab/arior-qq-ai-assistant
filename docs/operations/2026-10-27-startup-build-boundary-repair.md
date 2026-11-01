# Startup priority repair

The user reported that QQ Connect only repeated a floating error and no QR window appeared, then that startup still failed after freeing about 30 GB. They explicitly changed the minimum free-space requirement to 5 GiB and prioritized startup recovery over further harness integration.

## Confirmed cause and recovery

- At the first check D: had 15,912,017,920 bytes, below the previous 15-GiB gate.
- After the user's cleanup D: had 30,118,965,248 bytes, so insufficient space no longer explained the failure.
- A complete managed-tree preflight identified the actual remaining violation: Bun's build cache junction at `Toolchain/harness-build-cache/bun/@actions/core/1.11.1@@@1`. This dependency layout was introduced by the new engine build. It does not belong inside the managed production tree, which deliberately disallows directory redirection.
- Preserved and moved the build cache and patched source, without traversing/deleting their link targets, to `D:/QQAI-HarnessBuild/recovered-20261027/`. Receipt: `D:/QQ-AI-Assistant/Temp/harness-build-relocation-20261027.json`.
- The full production preflight then passed: fixed healthy NTFS data volume, restricted ACL, no reparse points, write-through and atomic move, 30,126,305,280 bytes available, minimum 5,368,709,120 bytes.
- Future harness builds use the separate D: build workspace; compiled executables and verified manifests may be installed under the managed runtime. The path/ACL policy has not been weakened.

## Changes

- One common 5-GiB installation/startup threshold in `StoragePressurePolicy`, reused by QQ login and protected artifact storage.
- Runtime preflight, QQ login, active installer and preparation scripts updated to the same threshold. Existing 2-GiB database emergency protection remains separate.
- Startup and login error presentation now distinguishes capacity, access permissions, disallowed linked directories, missing files and failed local-file validation instead of combining them all into one generic space warning.
- Existing source, message archive and user files are preserved. Both time sliders remain unchanged.

## Backup and verification

- Exclusive, WAL-drained encrypted archive copy: `D:/QQ-AI-Assistant/Backups/Managed/before-startup-5gib-20261027-372548dad4e64f7badd4944ce2eb8125/messages.db`.
- Size 665,272,320 bytes; SHA-256 `03C358E046B783728999B0ADBA1FF4B22667A74674BD9897455C0838C5A721F4`; readback verified.
- Core 32, Windows platform 332, OneBot 211, MCP 69, Search 16, Import 15 and SourceProbe 76 passed. App regression: 1,279 passed and three existing UI structure expectations were updated for the file-library/composer layout; all three reran successfully.
- Versioned installer pure tests: 42 cases, 78 assertions passed.
- Installed the priority repair as `D:/QQ-AI-Assistant/App/release-20261027-042931-4c0ccbd6819b4821819fba9e5d27a97f`: 52 files, 36,728,650 bytes; manifest SHA-256 `CEEB9B1600EB7D9D36084E3C5B9D607CFBD35E76243EA5DE44927E2D586C9509`. Desktop shortcut readback verified. Receipt: `D:/QQ-AI-Assistant/Temp/install-startup-fivegib-20261027.log`.
- Launched this installed executable. The user then confirmed successful QQ login and directed background work to continue. This running session must not be closed or restarted for further integration work.
- The priority release includes the file-library/composer interface and startup fix. Subsequent complete OpenCode-to-WPF wiring is a separate, not-yet-installed change at this checkpoint; synthetic engine evidence is recorded in `eng/harness/evidence`.
