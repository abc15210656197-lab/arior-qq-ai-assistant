# 2026-10-19 central-chat client acceptance

The user approved the visual concept and requested gpt-6.1-sol with low effort.
The approved reference is retained at
`D:\QQ-AI-Assistant\App\Design\chat-first-approved-20261019.png`.

## Deployed and verified

- Guarded Release build: zero warnings/errors. All 510 tests passed, zero skipped
  or failed; App 211, Platform.Windows 54, Core 32, Search 16, OneBot 63,
  Sources.Import 15, MCP 56, SourceProbe 63. Source-path policy passed.
- Versioned installation:
  `D:\QQ-AI-Assistant\App\release-20261018-234639-0109901ba9984fe48b9fa1e5eb54d027`.
  27 files, 27,189,804 bytes. Manifest SHA256
  `320C72EF9331E6FBE5512221592AE04E53DD707D34F0CD682FFBA884F83A5B8E`;
  App DLL `A4793B4EF61D55664862E4E2E7510B73E819F2B1FC96A03CA7070CC111583146`.
- Desktop shortcut readback targets the new native entry with `--live`, exact
  version working directory and university icon. Prior releases and shortcut
  backup retained; current MCP working directory was not moved.
- Real native window observed at approximately 1268 x 814 capture size: compact
  white header, selected groups/date sidebar, central chat, fixed bottom composer
  and model toolbar, collapsed collection/permission and source-search settings.
  No browser mock was used for acceptance.
- Exact capability question answered locally without connected model, reporting
  selected group, visible time and zero archived messages. Today's range visibly
  warned no archive, not model failure. No QQ login or sync was started.
- Explicit `使用已有归档时间` click selected Beijing 2026-10-12 07:14 through
  2026-10-16 19:09 exclusive, with 781 archived messages. It did not silently
  widen the earlier empty selection. Active scope readback matched the visible
  selection; allow_context remained false.
- First observed Connect reused existing subscription OAuth, listed 13 models
  and selected gpt-6.1-sol automatically. A real completion returned using that
  model; the closed request unit tests and fixed proxy translator establish the
  sent `reasoning_effort: low` parameter. No provider response claim is made that
  low was independently echoed as server telemetry.
- Real question scanned 781 unique candidates, matched and sent one source.
  Answer and expanded citation matched a separate native MCP archive search.
  No original text, question, answer, sender identity or credential body is
  stored in the acceptance receipt.
- OAuth file metadata: one JSON plus one empty paired lock; contents not read.
  Proxy runtime logs after completion: zero files. D free space about 35.96 GiB.
- D-drive user guide matches source; SHA256
  `9455F2D19F63EF9A662E400F3CE983820A72A4FC5B31E4B284D1CFEC713F01C2`.

## Limits retained

- The computer-use resize attempts did not yield a smaller target capture;
  minimum 980 x 640 layout was statically checked, not visually accepted. Do not
  report that smaller size as a completed native test.
- Automatic scroll and in-memory scoped history have implementation and
  regression evidence; browser DOM/console checks are inapplicable to this WPF
  app. A later optional independent read-only review could not finish because
  that agent hit its usage limit; it is not counted as completed review.
- This update does not complete attachment/web-page parsing, OCR, Tencent Docs,
  tray/startup, recoverable backups, AstrBot or new live QQ collection acceptance.
  `productionEndToEndVerified` remains false. Historical completeness is not
  asserted. Existing security/network and QQ storage exceptions are unchanged.
