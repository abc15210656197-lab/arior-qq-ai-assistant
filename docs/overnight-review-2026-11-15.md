# 2026-11-15 夜间审查与修复记录（Claude）

范围：工作区当前全部未提交改动，包括 Codex 在 11-15 00:10–00:20 的一版。
约定：每项单独修改、单独构建并跑全量测试；未安装、未提交。

## 已修复

### 1. 学业通知遇到模型额度/限流/服务故障时，约 70 秒内耗尽 4 次重试

- 文件：`src/QqAiAssistant.App/Services/AcademicWorkflow/AcademicWorkflowController.cs`
- 原问题：官方通知提取每条最多 4 次，重试间隔 10/20/40 秒。Codex CLI 额度用尽（`provider_rate_limited`）或服务不可用时，所有待处理通知会在约 1 分钟内被标记为失败；额度通常数小时后才恢复。
- 修改：以下错误码视为"模型服务暂不可用"，不计入该通知的失败次数，整个后台暂停后再试：`rate_limited`、`provider_rate_limited`、`provider_unavailable`、`provider_transport_failed`、`connection_failed`、`cli_unavailable`。暂停时间依次为 5、10、20、40 分钟，之后保持 60 分钟。成功一次或手动重试、修改范围后清零。
- `timeout`、`invalid_response`、引用校验失败仍按原规则计入次数（单条超长通知可能每次都超时，次数必须能用完）。
- 界面提示："待处理通知已保留，未计入失败次数；约 N 分钟后自动重试，也可在学业页手动重试。"
- 测试：`AcademicLearningScheduleTests` 新增两项。

### 2. Codex 新版带来的 13 个测试失败（测试未同步，产品代码无误）

- `TimelineComposerPresentationTests`（10 个）：Codex 给模型选择页加了 `IsVisibleChanged="ComposerModelPage_OnIsVisibleChanged"`。该测试把 XAML 脱离 MainWindow 单独加载，没有对应的处理方法，所以加载失败。`ComposerModelPickerPresentationTests` 已去掉这个属性，这里补上同样的处理。正式程序编译时签名匹配，不受影响。
- `MediaReceiptFollowUpUsesLocalHistoryWithoutReopeningArchiveOrModel`（3 个）：回执文字由"已返回 N 个文字分段"改为"所选群聊的文件已提供 N 个文字分段（候选 M 个文件）"，断言改为新文字。

### 3. 右侧浮层滑出动画测试在全量运行中稳定失败（测试时序问题）

- `RightSlideVisibilityTests` 两项单独运行能通过，全量运行时失败。
- 原因：`dotnet test` 跑整个解决方案时，各测试项目并行；Platform 测试在另一个进程占用大量 CPU，WPF 渲染帧变得稀疏，190 ms 的退出动画可能只有"开始""结束"两帧，固定等待 90 ms 后检查位置的写法就会失败。
- 修改：改为在每个渲染帧里采样。只要出现了动画中间帧，就必须看到面板向右移动且仍可见；帧过于稀疏时只检查最终状态。产品代码 `RightSlideVisibility.cs` 未改。

### 4. 全文阅读把 Codex CLI 的具体错误说成"其中一次模型请求失败"，且客户端的尺寸错误不会触发自动拆分

- 文件：`src/QqAiAssistant.App/Services/FullReadAiService.cs`（新增 `ClientFailure`）、`src/QqAiAssistant.App/Services/DiagnosticEvents.cs`
- 原问题：全文阅读只放行少数几个错误码，其余一律变成 `full_read_request_failed`。Codex CLI 的额度用尽（`provider_rate_limited`）、服务容量不足（`provider_unavailable`）、网络中断（`provider_transport_failed`）、找不到 CLI（`cli_unavailable`）、空回复（`empty_response`）都显示同一句"其中一次模型请求失败"，诊断日志里也记为"未预期错误"。
- 附带问题：批次过大时本应自动拆成两半重读（最多两层），但这个逻辑只认 `full_read_output_limit` / `full_read_input_too_large`。Codex CLI 自己报出的 `response_too_large` / `input_too_large` 被改写成 `request_failed`，拆分从未触发，整题直接失败。
- 修改后：
  - 额度 → "当前 AI 额度、余额或请求频率受到限制"。
  - 服务不可用 → "当前模型服务暂时不可用（容量不足或服务端错误）"。
  - 网络中断 → "与模型服务的网络连接中断或超时"。
  - 找不到 CLI → "未找到可验证为 OpenAI 发布的 Codex CLI"。
  - 空回复 / 不支持的回复 → "模型没有返回可用正文"。
  - `response_too_large` → 按输出超限处理（会自动拆分）。
  - `input_too_large` → 保留原码（会自动拆分）。
  - 未知错误码仍是通用文字，且不回显原始错误内容。
- 诊断分类：`provider_rate_limited` → 额度受限，`provider_unavailable` → 模型不可用，`provider_transport_failed` → 连接问题。社区群提取的失败标签也因此能显示具体原因。
- 测试：`FullReadAiServiceTests` 新增 7 项（5 个错误码映射，2 个客户端尺寸错误触发拆分）。

### 5. 直连 Codex CLI 时，"上一轮读了哪些材料"的回答前后矛盾

- 文件：`src/QqAiAssistant.App/Services/ChatHistoryStore.cs`（`ChatHistoryMediaReceipt.ToolAvailability`）
- 原问题：直连 CLI 没有按需读取工具，由本机在提问时直接附带部分 QQ 图片、文件分段和 PDF 首页。回执的"工具可用"三项因此恒为否。用户问"上一轮看了图片吗"，回答会同时出现"QQ 图片已发送 2 张"和"本题工具（QQ 图片未提供……）"。
- 修改：某类材料没有提供工具，但实际发送数量大于 0，只能是直接附带的。此时改为说明"本题没有按需读取工具；上面已发送的 QQ 图片、文件分段和 PDF 页面由本机在提问时直接附带给模型。"其他情况的文字不变。
- 没有改存储格式。回执是严格 JSON（不允许未知字段），加字段会让回退到旧版本时读不出这些记录。
- 已确认：直连时的全文阅读提示词 Codex 已用 `directMaterial` 单独处理，不受此问题影响。
- 测试：`FullReadMainWindowViewModelMediaReceiptTests` 新增一项。

### 6. 全文阅读超过请求上限的问题，要等花掉约 512 次请求后才报错

- 文件：`src/QqAiAssistant.App/Services/FullReadAiService.cs`（新增 `MinimumModelRequests`）
- 原问题：准备阶段只检查"批次数 ≤ 512"。执行时 512 次的上限包含文字复核请求，而复核默认开启、每批多一次请求。所以 257–512 批的问题能通过准备阶段，执行到第 512 次请求时才报"资源上限"，前面的额度已经花掉。
- 修改：执行开始、发出第一个请求前，检查"批次数 ×（开复核时 2，否则 1）"是否超过 512，超过就直接报错。错误文字补充"开启文字复核时每段多一次请求；请缩小时间范围或关闭复核后重试"。
- 可达性：直连 CLI 的单批预算约 64 万字节，加上 64 MB 文本上限，最多约 100 批，碰不到这个门槛。harness 提供方的单批预算会扣除记忆和引擎开销，可能小得多，所以仍有可能触发。
- 测试：新增 `ARunThatCannotFinishWithinTheRequestCapIsRejectedBeforeItsFirstRequest`（270 批、开复核，要求一个请求都没发出就报错）。

### 7. 遗留的 WPF 临时工程文件

- `src/QqAiAssistant.App/QqAiAssistant.App_3vi0akrh_wpftmp.csproj` 是 11-08 某次中断的构建留下的，未被忽略，`git add -A` 时会被误提交。
- 已移到 `D:\Temp\qqdiag\stale-wpftmp\`（没有删除），并在 `.gitignore` 加了 `*_wpftmp.csproj`。

### 8. 缩略图测试在全量运行中偶发失败（测试问题，产品行为符合设计）

- `FileLibraryThumbnailReaderTests.CameraJpegLargerThanGeneralPixelLimitHasAThumbnailWithoutEmbeddedPreview` 在 6 次全量运行中失败 2 次，单独运行都通过。
- 原因：`WindowsAttachmentOcr.CanDecode` 要求可用内存（物理内存与可提交内存取较小者）的 1/16 不小于像素数。这张 6600×5000 的测试图约需 528 MB 可用内存。本机共 15.4 GB，空闲时可用约 2.2 GB；全量测试多个进程并行时会低于这个值，读取器就按设计拒绝解码、返回空值。
- 修改：测试改为，若返回空值，必须是内存保护拒绝了解码（解码前或解码后 `CanDecode` 为否），否则仍判失败。产品代码未改。
- 附带说明：这个保护对实际使用的影响是，内存紧张时，没有内嵌预览的超大照片可能不显示缩略图。手机照片通常带 EXIF 内嵌缩略图，会优先使用。

### 9. 单个 QQ 附件准备超过 3 分钟时，整个提问被当成"已取消"中止

- 文件：`src/QqAiAssistant.App/Services/LiveDesktopSession.Attachments.cs`（`PrepareQqAttachmentAsync`）
- 原问题：这个方法给每个附件设了 3 分钟总时限。超时判断写成 `when (!token.IsCancellationRequested)`，而 `token` 就是带时限的那个令牌，到期时它已被取消，条件为假，于是原样抛出"已取消"。harness 和直连 CLI 读取 QQ 文件时都遇到"已取消"就直接上抛（`catch (OperationCanceledException) { throw; }`），所以一个慢文件会让整个提问以"已取消"结束，而不是只把这个文件记为读取失败、用其余材料继续回答。
- 修改：改成同文件夹里 `ReadAnswerAttachmentCopyAsync` 已经在用的写法：调用方没有取消、程序也没有退出时，视为"下载 QQ 附件超时"。
- HttpClient 自己的 2 分钟超时原本就能被正确识别，所以只有多个步骤累计超过 3 分钟时才会触发这个问题，概率不高。
- 验证：只做了构建和全量回归。没有写单元测试，因为时限写死为 3 分钟，测试要等 3 分钟，或者得把时限改成可注入。

## 审查过但未修改（附理由）

- 历史补查的总页数不设上限（`HistoryPageBudget.WithoutPageLimit`）：补查按用户所选时间窗翻页，翻到开始时间就停，另有重复游标、重复消息的检测，不会无限请求。
- 群快照从不删除：增量快照只存新增消息和有限的上下文，并通过祖先链引用之前的快照，删除旧快照会破坏链条。增长量与消息本身同量级。如果以后觉得占用过大，需要专门设计"压缩祖先链"，不适合夜里顺手改。
- 直连 CLI 在勾选"关联图片/文件"时，每题都会预先读取：最多尝试 8 张图片候选，实际附带不超过 4 张画面（含 PDF 首页，与手动附加的图片共用这个上限、总计 5 MiB），另有最多 4 个文件的前两段文字。即使问题与图片无关也会读取；本机没有保存的原件就要向 QQ 请求，会增加请求量。这是 Codex 的设计取舍（直连没有按需读取工具），是否调整需要你决定。另外，能力说明里"由模型按需读取"的说法只适用于订阅代理路径，直连 CLI 是预先附带的。
- 天气卡片：固定使用南京坐标，不含个人数据；响应限制 16 KB，8 秒超时，隐藏时取消请求，失败 2 分钟后重试。没有发现问题。
- `file_size` 的提示改为"附件没有可读取的内容"：现在只在下载结果为空时抛出这个码，新提示与之相符。
- MCP 控制端（`McpJsonRpcServer` 的 Arior 控制模式）：工具名白名单、参数校验、结果校验、错误不回显原文，都没有问题。

## 当前状态

- 最后一次全量构建与测试（修复 9 之后，`verify-fix7-attachment-deadline.txt`）全部通过：App 3195 项通过、17 项跳过（需要真实模型的联网测试），Platform 452 项，其余 6 个测试项目全部通过。
- 已安装（11-15 09:59，按你的要求）：`D:\QQ-AI-Assistant\App\release-20261115-020018-473987e462544c6bb6dd57053e3ff441`，桌面快捷方式已指向它。安装的 App.dll 与测试通过的构建哈希一致（`486C5C7A…27CD0`）。安装前 messages.db 已备份到 `D:\QQ-AI-Assistant\Backups\Managed\before-prompt-20261108-008aa44bef7b47fbae4db81aa512ac77`，旧版本和旧快捷方式都保留着。
- 未提交：所有修改都在工作区里。

今晚改动的文件（共 12 个，另有本清单）：

- 产品代码：
  - `src/QqAiAssistant.App/Services/AcademicWorkflow/AcademicWorkflowController.cs`（第 1 项）
  - `src/QqAiAssistant.App/Services/FullReadAiService.cs`（第 4、6 项）
  - `src/QqAiAssistant.App/Services/DiagnosticEvents.cs`（第 4 项）
  - `src/QqAiAssistant.App/Services/ChatHistoryStore.cs`（第 5 项）
  - `src/QqAiAssistant.App/Services/LiveDesktopSession.Attachments.cs`（第 9 项）
  - `.gitignore`（第 7 项）
- 测试：
  - `tests/QqAiAssistant.App.Tests/Services/AcademicLearningScheduleTests.cs`
  - `tests/QqAiAssistant.App.Tests/Services/FullReadAiServiceTests.cs`
  - `tests/QqAiAssistant.App.Tests/Services/FileLibraryThumbnailReaderTests.cs`
  - `tests/QqAiAssistant.App.Tests/ViewModels/FullReadMainWindowViewModelMediaReceiptTests.cs`
  - `tests/QqAiAssistant.App.Tests/Presentation/TimelineComposerPresentationTests.cs`
  - `tests/QqAiAssistant.App.Tests/Presentation/RightSlideVisibilityTests.cs`
- 移出工作区：`QqAiAssistant.App_3vi0akrh_wpftmp.csproj` → `D:\Temp\qqdiag\stale-wpftmp\`

## 验收方法

- 全量测试：`D:\Temp\qqdiag\verify.ps1 -Name <名字>`，结果在 `D:\Temp\qqdiag\verify-<名字>.txt`。
- 安装后可以手动看到的变化：
  - 第 1 项：要等 Codex 额度用尽时才能观察。学业页状态应显示"约 N 分钟后自动重试"，待处理通知不应变为失败。
  - 第 4 项：额度用尽时，全文阅读应提示"额度、余额或请求频率受到限制"，而不是"其中一次模型请求失败"。
  - 第 5 项：用直连 CLI、勾选关联图片提问一次，再问"上一轮看了图片吗"，回答不应同时出现"已发送 N 张"和"QQ 图片未提供"。
- 第 2、3、7、8 项只涉及测试或仓库整理，安装后没有可见变化。第 6、9 项的触发条件很少见，日常使用中不容易观察到。
