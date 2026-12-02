# Arior 架构、状态归属与治理任务

本页用于定位改动、核对兼容行为和分配并行工作。以治理前的 `39cbbed` 和本轮整合后的源码为依据。历史设计与验收记录见本目录，操作入口见 [AGENTS.md](../../AGENTS.md)。

## 项目依赖

基线有 17 个受 Git 跟踪的项目和 32 条直接项目引用。下表省略统一前缀 `QqAiAssistant.`。每行列出直接引用，可与 [解决方案](../../QqAiAssistant.sln) 和对应项目文件对照。

| 项目 | 职责 | 直接引用 |
| --- | --- | --- |
| `Contracts` | 规范消息、会话身份、来源与接收契约 | 无 |
| `Core` | 固定运行目录、存储容量策略和写入门限 | 无 |
| `Search` | 查询、消息目录接口、范围确认和代次 | Contracts |
| `Platform.Windows` | Windows 路径与密钥保护、加密归档、原件、诊断和模型用量 | Core、Contracts、Search |
| `OneBotGateway` | 回环 QQ 传输、消息归一化和采集工具 | Contracts |
| `Sources.Import` | 文件样本和来源导入适配 | Contracts |
| `Mcp` | 归档只读工具、Arior 控制协议、stdio/命名管道 | Search |
| `App` | WPF、启动和生命周期、采集、问答与学业编排 | Platform.Windows、Search、Sources.Import、OneBotGateway、Mcp |
| `SourceProbe` | 源接入、登录、收件和历史诊断，以及脱敏样本查询 | Contracts、Search、Sources.Import、Platform.Windows、OneBotGateway、Mcp |
| 8 个测试项目 | App、Core、Mcp、OneBotGateway、Platform.Windows、Search、SourceProbe、Sources.Import 的测试 | 分别引用同名生产项目。Platform.Windows.Tests 另引 Core、OneBotGateway、Mcp。Search.Tests 另引 Contracts、Sources.Import。Sources.Import.Tests 另引 Contracts |

## 运行路径与状态归属

`App.xaml.cs` 完成运行目录预检和客户端启动，装配共享服务并创建 WPF 主窗口。`App.ChatWindows.cs` 创建附加对话。个别对话的取消、范围和附件工作区由各自的 ViewModel 与 `LiveDesktopSession.ChatScopes` 协作管理，收件和归档属于进程内共享的 `LiveDesktopSession`。

| 路径与真实调用者 | 状态归属和兼容契约 |
| --- | --- |
| **登录和会话目录。** `App` 的 QQ 登录回调胶合 `NapCatLoginSession` / `SnowLumaLoginSession`，`LiveDesktopSession.ConnectCoreAsync` 创建 `LoopbackOneBotClient`，核验登录和会话目录。 | 登录核验与会话账号绑定归 `LiveDesktopSession` 和 `EncryptedMessageArchive`。连接更换会停止旧收件，账号变化需通过核验才能绑定归档。保留后端各自的授权、检查点与受保护凭据。 |
| **实时收件。** `MainWindowViewModel.Workspace` → `StartAllCollectionAsync` → `StartInboxCore` → `LoopbackOneBotClient.ReadConversationEventsAsync` → `ArchiveRealtimeMessage`，按学业来源追踪状态调用 `_archive.IngestAcademicRealtime` 或 `_archive.Ingest`。 | 实时连接状态、停止意图和目录刷新归 `LiveDesktopSession`。通道连上、收到并持久化消息、历史区间有覆盖是三种独立状态。新会话待核验时进入受限目录刷新。消息身份冲突保留既有原文并报告潜在缺口，归档写入失败停止收件。 |
| **历史补查。** UI 手动同步、提问范围就绪和启动增量分别从 `SynchronizeWithReadinessAsync`、`EnsureQuestionArchiveRangeAsync`、`SyncStartupIncrementAsync` 进入；控制 MCP 的精确群补查走 `RetryExactGroupBackfillAsync`。 | `ConversationHistoryBackfill` 和 `LiveDesktopSession.HistoryRetry` 管分页、预算、取消和超时冷却，`HistoryRetryCircuit` 保存账号相关退避，`StartupIncrementalSyncLedger` 跟踪启动增量。归档拥有持久的覆盖状态，失败或未证实区间保留缺口。保留去重、重复页退出和落盘失败后停止翻页的语义。 |
| **本地浏览与授权检索。** `LiveDesktopSession.QueryService` 向主/附加 ViewModel 提供 `LocalMessageQueryService`，`ScopedMcpToolService` 使用 `ScopedMessageQueryService`。归档实现索引和受限查询。 | 本地浏览由调用方明确给定范围。模型或归档 MCP 取材须走 `ActiveQueryScopeManager` 的授权代次。有新增覆盖的范围进入确认流程，代次失效使旧读取失效。保留账号、会话、UTC 左闭右开、稳定排序和资源上限。归档 MCP 跟随主范围，附加对话持有自己的范围。 |
| **正文、附件和图片。** `LiveDesktopSession.HarnessFiles` / `HarnessImages` 分别读取 `ReadScopedFileMessages` / `ReadScopedImageMessages`，显式附件准备由 `LiveDesktopSession.Attachments` 和 `AttachmentWorkspace` 完成。 | 归档拥有消息与媒体目录，`ProtectedArtifactStore` 拥有加密原件。知道目录项、准备好原件、获准发送、接收方实际读取是独立状态。保留账号、消息 ID、元素位置、范围代次、文件和图片各自的授权和读到的证据。候选数或字节超限要能向上游说明列表不完整。 |
| **主/附加对话。** `MainWindowViewModel.LocalAi` 冻结当前材料和问题，`LocalAiEvidenceBuilder` / `FullReadPlanner` 读取证据，`FullReadAiService` 做分批和编排，`ChatHistoryStore` 写入归档。 | 传输由 `QwenAiClient`、`CodexCliAiClient` 或 `HarnessLocalAiClient` 负责，Harness 网关和材料服务在会话绑定下工作。房间各自持有模型门面和授权。保留实际选中接收方、材料顺序、引文映射、历史范围和取消/预算限制。普通问答的手动复核已纳入基线，相关契约见 [普通全量问答](../full-read-findings-contract.md)。 |
| **学业和群记忆。** `App` 按账号、群类别和忽略设置为 `AcademicWorkflowController` 配置上下文。控制器编排正式通知、社群顺读、复核、群背景和学习，`AcademicWorkflowStore` 管任务、用户选择和派生状态。 | 持久读写经 `EncryptedMessageArchive.Academic*` 等接口。同一批次的范围、授权来源、被处理的 ID 与断点决定能否提交结果。后台模型使用 `BackgroundLocalAiClient` 等待前台问答。正式与社群来源、用户时间、学习记忆与本轮原文的依据分开处理。详见 [学业提示词契约](../academic-prompt-contract.md)。 |
| **外部工具。** `Mcp.Program` 暴露 stdio，`LiveDesktopSession` 托管归档命名管道，`App` 托管独立的 Arior 控制管道。 | 归档工具按代次只读，Arior 控制按各工具的定义限定读取、写入或补查，使用当前 Windows 用户管道。长任务接受后以状态查询为准。协议和错误码见 [归档工具](../../src/QqAiAssistant.Mcp/README.md) 与 [Arior 控制](../arior-control-mcp.md)。 |
| **运行观察和界面。** `MainWindow` / `ModelMonitorView` 订阅 `ModelActivityHub`，`UiStallMonitor` 记录 UI 卡顿上下文。 | Hub 拥有本进程调用、活动和最近结果快照，监控胶囊、详情与学业抽屉负责投影。`LocalModelUsageLedger` 负责持久用量，`LocalDiagnosticLog` 与 `LocalTokenAuditLog` 分别负责本地诊断和令牌审计。区分取消、权限拒绝、存储拒绝、失败和部分覆盖，避免由监控页面的显示推导归档或授权状态。 |

### 持久存储与发布

- `FixedRuntimeLayout` 给出生产根目录 `D:\QQ-AI-Assistant`，`StoragePreflight`、`ManagedPathGuard` 与 `StorageWriteGate` 管写入前检查和容量约束。`EncryptedMessageArchive` 持有 `Data\Database\messages.db`，`LocalModelUsageLedger` 持有独立的 `model-usage.db`，各自使用 `Data\State` 下的 DPAPI 密钥。连接由 `EncryptedSqliteConnection` 固定 SQLite3MC、启用 SQLCipher v4 兼容鉴别和 WAL。存储状态还包括 `Data\Attachments\Originals` 与 `Data\State\HarnessCheckpoints` 中的加密文件，不能仅用数据库行数判断原件覆盖。详见 [存储管理验证](2026-10-28-storage-management.md)。
- `ClientPreferences` 持有 `Data\State\client-preferences.json` 的默认值和写入，`AriorMemoryDocument` 持有 `Arior-memory.md`，另有按职责存储的授权、模型凭据和诊断开关。保留已有 JSON 字段和旧值默认行为，写入时保留其他字段。诊断与审计各按其启用状态与保留策略存放在 `Logs\Diagnostics`，日志中保留分类与计数，并遵循现有内容遮蔽规则。
- 源码在 C 盘，`Directory.Build.props` 的默认 bin/obj 按项目名共用 D 盘根，`Directory.Build.targets` 验证输出根与构建回执。用 PowerShell 7 调用 [构建](../../eng/Invoke-Build.ps1) 和 [测试](../../eng/Invoke-Test.ps1)。默认测试根据当前源码先构建，明确传入 `-UseExistingBuild` 才使用已有产物。`Install-VersionedLive.ps1` 产出有清单的 `App\release-*`，`-NextLaunch` 更新下次启动指向。安装记录与运行中进程的版本应分别核对。详见 [版本化安装](2026-10-27-next-launch-installer.md)。

## 重复项与本轮决策

下表列出已整合的代码路径和对应的兼容要求。

| 范围 | 决策和生产调用者 | 验收重点 |
| --- | --- | --- |
| 归档媒体目录 | `Files` 与 `Images` 通过 `EncryptedMessageArchive.MediaCatalog` 共用有界候选读取。所有解码后的文件和图片载荷均与索引的消息 ID、会话 ID、时间及请求范围对照。两个 `LiveDesktopSession.Harness*` 入口各自选择允许的媒体类型。 | 账号、左闭右开、行数/字节上限和顺序。候选或字节限额造成截断时，调用方能识别列表不完整。 |
| 本地与授权搜索 | 由 `ScopedMessageQueryService` 取得代次后复用 `LocalMessageQueryService` 的查询路径。App 本地和 MCP 客户端共享结果语义。 | 并发撤销和代次、索引优化与内存回退、排序和上限。 |
| QQ 就绪响应 | `NapCatLoginSession` 与 `SnowLumaLoginSession` 共用 `OneBotLoginResponseReader`，最多读入 16 KiB 加 1 字节，借额外字节检出超限。两端各用各自的 JSON 方言和就绪判断。 | 空、超限、异常响应和取消仍不视为登录就绪，保留各后端的原有核验。 |
| 私有旧收件路径 | 已移除基线 `LiveDesktopSession` 中无调用的 `ObserveRealtimeAsync`、`OnCollectionUpdate` 和私有类 `ArchiveSink`。公开的工作区收件和同步经现有入口，`OneBotCollectionCoordinator` 有独立测试。 | `MainWindowViewModel.Workspace` 的实时收件、暂停、重新连接和手动补查照常使用生产路径。 |
| Qwen/Harness 授权材料 | 在 `AuthorizedMaterialTransport` 收口共同材料 JSON 和引文映射逻辑；调用者是 `QwenAiClient` 与 `HarnessLocalAiClient`，保留各自的网络协议。 | 比较真实请求构建中的字节、顺序、缓存、引文和来源附带信息。验证清理会话别名与变更授权后旧材料隔离。 |
| Qwen 结构输出降级 | `QwenAiClient` 的普通响应与流式响应共用结构拒绝处理，按端点和模型记录能力缓存并选择下一级结构输出。 | 两通路保持相同的降级和缓存语义。无关服务错误按原错误处理。 |
| 两个窗口的模型装配 | `App.ChatAiServices` 的同一装配入口供启动和附加对话使用，每窗创建同类门面；材料端点、网关和运行时共享。 | 两窗的选中模型/提供方、时序、重试、取消、范围和工具配置，尤其是 Qwen 与 Codex 两条路径。 |
| 社群定时顺读和手动重读 | 在 `AcademicWorkflowController.Community` 复用 `ReadCommunityAcademicMessages` 与 `ExtractCommunityReadingAsync`，保留各入口的调度、断点和写入时机。 | 范围与重读目标、媒体准备、拆批、失败回退以及标记完成的时机。 |
| 设置 JSON | `ClientPreferences.LoadFromDirectory` 以一份 JSON 文档解析现有字段。主/附加窗口共享配置对象。 | 缺字段、坏字段、旧文件、合并写入与保留默认值。 |
| 模型监控与胶囊 | `ModelMonitorView` 将带开销的快照拉取移出 UI 回调并协调刷新，`MainWindow.ModelMonitor` 从 Hub 读取胶囊所需轻量状态。 | 监控开合与快速翻页、频繁变化时合并刷新、晚到结果、无调用/有调用与最近完成状态。离线线程/行为回归后，用真实界面数据确认卡顿改善。 |
| 依赖与测试入口 | `ProjectDependencyTests` 在 Core.Tests 复查解决方案成员、本地项目引用、项目引用环和可移植层依赖。默认测试脚本先按当前源码构建。 | 测试结果可对应仓库当前构建图和本次产物。 |

## 并行任务池

治理记录归 `qqai-cyc`。后续工作按 [协作约定](../../AGENTS.md) 在 Agent Mail 租用所需文件，在 `bd-qqai` 检查与 `qqai-0w5`（监控材料语义）和 `qqai-lfd`（手动群聊范围）等既有任务是否重叠。完成时记录提交、输入、命令、结果和覆盖范围。

| 下一项工作 | 可并行归属 | 前置条件与完成证据 |
| --- | --- | --- |
| 评估真实界面的刷新成本和列表虚拟化 | WPF/性能线 | 固定数据量、操作和刷新频率，按版本分别记录高频监控和学业/时间线的 UI 延迟、分配及元素数量。用测量定位适合虚拟化的具体列表，框架迁移单独决策。 |
| 评估数据库热点和恢复边界 | 存储线 | 复用脱敏且隔离的 D 盘快照，测消息归档并发读写、查询计划、解密/磁盘开销。数据拓扑和密钥变更须先证明旧数据兼容、备份可读和回退。 |
| 核对真实 QQ 登录/重连和历史缺口 | QQ 接入线 | 使用已授权的实际连接，比较两后端核验和账号切换、补查/暂停语义。登录协议演进依赖独立验收。 |
| 验收两个窗口和社群人工重读的模型行为 | 模型与学业线 | 先用离线请求测试确认字节范围。获准用实际模型后，固定同一份授权输入、问题、模型和设置，人工先立评分标准，再作前后对照。检查素材缺口、遗漏、更正、条件和引文。使用 [总结质量核验](../summary-verification-workflow.md) 的样本隔离和评分方法。 |

## 验证与回退

- **全量验收**　在当前工作区由默认测试入口重新构建 Release。8 个测试项目共 5,969 项通过，0 项失败。22 项需显式启用的原生引擎、真实 QQ、模型或本地数据测试跳过。Release 为 0 警告、0 错误。12 个实现提交从 bf29e92 到 853a60b。逐一逆序应用这 12 个差异并核对每次的父提交文件树，最终完全还原 39cbbed。本轮未安装客户端或调用真实模型。
- **监控胶囊合成 A/B**　两轮对照，每轮每档 7 对窗口，每窗 2,048 次读取。2 条活动加 40 条历史时，单次读取分配从 17,408 字节降至 0。4 条活动加 80 条历史时，从 67,376 字节降至 0。对照范围是胶囊读状态，整页帧率待实测。
- **撤销本轮改动**　先用 `git status --short` 与 `git log --oneline 39cbbed..HEAD` 检查工作区和目标批次。在当前分支按依赖从后向前对相应提交执行 `git revert <提交>`。如未提交改动与回退文件重叠，先保存这些改动再操作。运行版本的恢复使用既有版本化安装记录和相应版本清单。
- **仓库丢失时恢复**　基线 `39cbbed` 对应标签 `rollback/pre-architecture-20261203`。源码 bundle 位于 `D:\QQ-AI-Assistant\Backups\architecture-20261203\pre-architecture.bundle`，已从 bundle 取回相同提交到空 Git 数据库并通过 `git fsck`。仓库丢失时可用 `git clone --branch rollback/pre-architecture-20261203 <bundle路径> <原仓库路径>` 恢复受跟踪源码，随后用 `git rev-parse --short HEAD` 核对提交。
