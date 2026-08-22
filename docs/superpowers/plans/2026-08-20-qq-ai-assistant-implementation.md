# QQ AI 学业助手实施计划

- 日期：2026-08-20
- 对应规格：`docs/superpowers/specs/2026-08-20-qq-ai-assistant-design.md`
- 当前批准范围：阶段 0～1G；Codex 配置启用、QQ 主号登录、本地 QQ 数据库密钥实验、腾讯文档 Token 和 QQ 写回仍各有独立停点
- 正式根目录：`D:\QQ-AI-Assistant`

## 1. 交付策略

先证明最关键的资料链路可用，再逐步增加界面和真实 QQ 接入：

> 脱敏消息源 → 加密资料库 → 全文检索 → 当前群/时间授权 → 本地只读 MCP → 带来源回答

先用 `fixture` 证明机械链路，再用一个真实、版本明确的数据样本证明数据源可行；只有真实来源通过，才完成薄 WPF 客户端和 20 个带金标准证据映射的问题。NapCat 用于实时采集和实验性历史补查；用户主动导出只有拿到当前版本真实脱敏样本并验收后才成为受支持来源。本项目自有代码和另行的本地库导入实验在首版不调试 QQ 进程、不读写 QQ 运行内存、不提取 `nt_msg.db` 密钥；NapCat 固定版本自身的 passphrase/native 行为按任务 5 审计并单独批准。

源码和 Git 保留在当前 C 盘工作区。所有本项目可控的 SDK、NuGet 缓存、构建输出、发布程序、数据库、附件、备份、日志和显式临时文件写入 D 盘。D 盘异常时失败关闭，绝不把资料库静默转存 C 盘。

## 2. 强制停点

1. **Codex 配置停点**：写入或启用项目级 `.codex/config.toml` 前，说明检索出的消息/附件文本会发送给 OpenAI，并等待用户明确同意。拒绝时不写、不启用。以后新范围相对旧范围只要包含任何新增可访问数据，或从无授权重新授权，都要重新确认；纯子集缩小才免确认。
   - 项目配置不会自动隔离用户级/插件 MCP。启用时先枚举最终生效的 MCP inventory；发现本项目之外的 MCP 即失败关闭，让用户选择显式禁用已知额外项或使用隔离的 Codex 配置/Windows 用户环境，不擅自修改现有配置。
2. **QQ 登录停点**：完成 NapCat/NTQQ 的真实落盘路径、监听端口、配置和动作防火墙审查后，向用户展示结果；再次确认后才启动 NapCat 并显示主号二维码。
3. **本地库取密钥停点**：首版完全不包含。若导入覆盖确实不足，另行提交仅针对原库只读副本的实验设计、进程/内存风险和版本约束；批准前不下载或运行取密钥工具。
4. **腾讯文档 Token 停点**：只引导用户在腾讯官方授权页取得 Token，并直接保存到 Windows 凭据保护区；不要求粘贴到聊天。启用前展示三个允许的只读工具、空间/文件范围和“命中及正文片段会发送给 OpenAI”的单独同意。
5. **QQ 写回停点**：AstrBot 回复属于阶段 2B。动作防火墙单独设计并再次批准前，不实现 QQ 发送路径。

## 3. 目标仓库结构

```text
QqAiAssistant.sln
NuGet.Config
Directory.Build.props
Directory.Packages.props
global.json
eng/
  toolchain.json
  Bootstrap.ps1
  Enter-DevEnvironment.ps1
  Invoke-Build.ps1
  Invoke-Test.ps1
  Publish-Local.ps1
  Verify-DDrive.ps1
src/
  QqAiAssistant.Contracts/
  QqAiAssistant.Core/
  QqAiAssistant.Platform.Windows/
  QqAiAssistant.Storage/
  QqAiAssistant.Sources.Import/
  QqAiAssistant.App/
  QqAiAssistant.OneBotGateway/
  QqAiAssistant.SourceProbe/       # 仅开发验证，不进入发布包
  QqAiAssistant.Mcp/
  QqAiAssistant.TencentDocsBridge/
  QqAiAssistant.FileWorker/
tests/
  QqAiAssistant.Core.Tests/
  QqAiAssistant.Platform.Windows.Tests/
  QqAiAssistant.Storage.Tests/
  QqAiAssistant.Sources.Import.Tests/
  QqAiAssistant.App.Tests/
  QqAiAssistant.OneBotGateway.Tests/
  QqAiAssistant.Mcp.Tests/
  QqAiAssistant.TencentDocsBridge.Tests/
  QqAiAssistant.FileWorker.Tests/
  QqAiAssistant.AcceptanceTests/
.codex/
  config.toml                 # 仅在 Codex 配置停点获批后生成
```

首版没有独立常驻 Worker；托盘客户端进程内托管采集服务。文件解析和网页获取因安全边界可使用短时受限子进程。只有真实稳定性数据证明有必要时，才拆独立后台进程。

运行布局：

```text
D:\QQ-AI-Assistant\
  App\current\
  App\staging\
  Data\Database\
  Data\Attachments\
  Data\State\
  Backups\Managed\
  Backups\Exports\
  Logs\
  Temp\
  ThirdParty\
  Toolchain\dotnet\
  Toolchain\home\
  Toolchain\nuget\packages\
  Toolchain\nuget\http-cache\
  Toolchain\nuget\scratch\
  Build\bin\
  Build\obj\
  Build\test-results\
```

## 4. 实施任务

### 任务 0：D 盘工具链与下载前护栏

**文件**

- `eng/toolchain.json`
- `eng/Bootstrap.ps1`
- `eng/Enter-DevEnvironment.ps1`
- `eng/Verify-DDrive.ps1`
- `global.json`
- `NuGet.Config`
- `Directory.Build.props`
- `Directory.Packages.props`
- `.editorconfig`
- `.gitignore`

**步骤**

1. `Verify-DDrive.ps1` 在任何下载、SDK 启动、日志初始化或临时文件创建前，验证 D 盘存在、固定、NTFS、健康、非重解析根目录、可原子写入且空闲至少 15GB。
2. 预检通过后，立即把当前进程及其子进程的 `DOTNET_ROOT`、`DOTNET_CLI_HOME`、`NUGET_PACKAGES`、`NUGET_HTTP_CACHE_PATH`、`NUGET_SCRATCH`、`TEMP` 和 `TMP` 全部指向 D 盘；不永久修改用户全局环境变量。
3. 只从微软官方源取得固定版本的 .NET 10 SDK；把版本、下载 URL 和官方 SHA-512 写入 `eng/toolchain.json`。哈希不符即停止。
4. `Directory.Build.props` 把 `bin`、`obj` 和测试结果导向 D 盘；NuGet 使用锁文件和集中版本管理。
5. 启动脚本只能直接调用 D 盘 SDK，不能退回系统 PATH 上的其他 `dotnet`。

**验证**

- 模拟盘符缺失、非固定盘、非 NTFS、只读、14GB 空闲、根目录 junction 指向 C 盘和 SDK 哈希错误，均在下载或初始化前失败。
- 用干净测试账户或虚拟机，对 Bootstrap、restore、build、test、publish 和应用进程树做 ProcMon/ETW 写入追踪；按规格列出的 Windows 系统管理例外逐条白名单，不用笼统“扫描 C 盘前后差异”代替归因。
- 源工作区不出现 `bin`、`obj`、NuGet 缓存、数据库或应用日志。

**提交**：`build: bootstrap reproducible D-drive toolchain`

### 任务 1：解决方案骨架与固定存储布局

**文件**

- `QqAiAssistant.sln`
- `src/QqAiAssistant.Core/Storage/FixedRuntimeLayout.cs`
- `src/QqAiAssistant.Platform.Windows/Storage/StoragePreflight.cs`
- `src/QqAiAssistant.Platform.Windows/Storage/StoragePressurePolicy.cs`
- `src/QqAiAssistant.Platform.Windows/Security/WindowsAcl.cs`
- 对应测试项目

**步骤**

1. 建立 .NET 10 解决方案和最小项目集合；启用可空引用、警告视为错误、确定性构建和依赖锁定。
2. 生产根目录是编译期固定的 `D:\QQ-AI-Assistant`；只有测试装配可注入假根。
3. 所有组件只接受经过验证的布局对象，拒绝相对路径、`..`、重解析逃逸、根盘目标和隐式 `%APPDATA%`/`%TEMP%`。
4. 实现 15GB 安装门槛、预计写入后 5GB 暂停附件/补查、2GB 停止资料库写入并切只读的策略。
5. 启动第一项工作必须是预检；成功前不创建文件日志、数据库或应用临时目录。

**验证**

- 单元测试覆盖规范化、盘符大小写、路径穿越、重解析点、运行中掉盘、只读和空间阈值竞态。
- 全仓静态检查禁止未豁免的 C 盘数据路径和系统临时目录调用。

**提交**：`feat: enforce fixed D-drive runtime layout`

### 任务 2：数据源契约与加密资料库

**文件**

- `src/QqAiAssistant.Contracts/Messages/*`
- `src/QqAiAssistant.Contracts/Sources/IMessageSource.cs`
- `src/QqAiAssistant.Storage/Database/*`
- `src/QqAiAssistant.Storage/Crypto/*`
- `src/QqAiAssistant.Storage/Migrations/*`
- 对应测试

**步骤**

1. 定义统一消息信封：稳定/辅助 ID、群、发送人、服务端与首末观察时间、有序用户可见元素、解析警告和原始载荷哈希。
2. 把规范消息与来源观察分离：`message_observations` 只记录来源类型、批次 ID、上游 ID、原始哈希、schema/解析器版本和观察时间，不保存正文或完整 payload。同一消息由导入、实时和补查多次取得时只去重规范消息，不删除任何来源观察。
3. 来源类型至少包含 `fixture`、`user_import`、`napcat_realtime`、`napcat_backfill`；只有真实样本验收后才增加具体导出工具/格式枚举，以后本地库快照也必须新增独立枚举。
4. 审查 SQLCipher 兼容实现的官方来源、许可证、Windows x64 支持和真实加密状态；不接受“普通 SQLite 改扩展名”。截至 2026-08-20，公开免费的 `SQLitePCLRaw.bundle_e_sqlcipher 2.1.11` 已被维护者标记为 deprecated/legacy，且内置的是旧版 SQLCipher Community 4.5.2；它不得成为主号真实资料的默认存储引擎。先冻结存储/事务/检索接口并继续使用脱敏内存切片；下载原生加密依赖前另设确认门，在受支持的当前 Zetetic 构建、可复现自编当前 SQLCipher、或“仅脱敏短期原型且禁止真实数据”的旧 bundle 之间明确选择。
5. 建立消息、观察、元素、附件元数据、派生文本、导入批次、覆盖台账、当前授权范围/代次和审计表。
6. 主密钥随机生成并由当前 Windows 用户数据保护机制包裹；数据库、WAL 和迁移文件均在 D 盘。
7. 完整上游 payload 只在采集管线内存中解析；持久化用户可见的原文元素、规范字段和载荷哈希/schema 版本，解析器升级不能悄悄改写原文。

**验证**

- 数据库头和文件搜索均找不到测试正文；错误密钥/错误 Windows 用户无法打开。
- 模拟 WAL 中断后只恢复完整事务，重复导入/重放不产生重复消息。
- 同一消息先导入、再由实时和补查重放时，规范消息只有一条，三个来源观察和批次边界全部保留；启发式键有歧义时不强行误合并。

**提交**：先 `feat: define encrypted message store boundary`；加密原生实现完成单独确认和验收后再提交 `feat: add encrypted multi-source message store`

### 任务 3：脱敏机械检索切片

**文件**

- `src/QqAiAssistant.Sources.Import/*`
- `src/QqAiAssistant.Storage/Search/*`
- `src/QqAiAssistant.Core/Scopes/*`
- `src/QqAiAssistant.Mcp/*`
- `tests/Fixtures/SanitizedMessages/*`
- `tests/Questions/academic-questions.json`
- 对应测试

**步骤**

1. 实现仅供测试的受控 NDJSON/JSON `fixture` 导入器，形成可重复固定样例；它不是用户功能，也不是对 QQ 导出格式的承诺。
2. 建立中文全文索引以及群、发送人、UTC 时间、来源和关键词组合查询；上下文永不跨授权边界。
3. 首版只维护一个 `active_scope_state`。每次授权、扩大、缩小或撤销都更换/清除随机 `scope_generation`。
4. `qq_get_active_scope()` 是唯一无参工具；其余工具要求当前代次，参数只能进一步收窄。每次按消息/附件 ID 读取都在返回前重验范围。
5. MCP 以 STDIO 运行，代码层只注册规格白名单工具；无发送、删除、通用数据库查询或通用工具透传。
6. 跑通“fixture→加密落库→检索→MCP 返回证据”的合约测试；只证明机械链路，不做真实回答质量结论。
7. 这一任务只生成可执行 MCP 和候选配置模板，不写 `.codex/config.toml`；到 Codex 配置停点后等待用户明确同意。

**验证**

- 无活动范围时除 `qq_get_active_scope()` 外全部拒绝且不泄露群名。
- 覆盖旧/伪造代次、跨群、跨时间、猜测消息/附件 ID、参数扩大、上下文越界及调用中撤销。
- 固定种子生成 100 万条消息，以至少 200 条固定查询、`top_k=20` 测量：冷测新进程且无应用预热；热测先跑一轮、再测 5 轮。冷/热 p95 硬上限 2 秒，热 p95 低于 500ms 仅为非阻塞目标，并保存原始结果。
- 此阶段不做真实 Codex 配置或回答验收。

**提交**：`feat: complete fixture-based retrieval slice`

### 任务 3.5：不可发布的脱敏 WPF 交互样机

这一任务提前验证用户已经批准的客户端交互，但不冒充任务 7 的正式客户端，也不跨越真实数据源、加密存储、NapCat 登录或 Codex 配置停点。

**步骤**

1. 新增 `IsPublishable=false` 的 WPF 样机，只加载随 Debug 构建输出复制的固定脱敏 fixture；启动时只做读取式 D 盘边界校验，不能选择用户文件、访问网络、打开端口、启动 QQ/NapCat、写探针/数据库或更改 `.codex/config.toml`。
2. 显示四个完全虚构群，默认均为“不处理”；最多允许 3 个群选择“打开后补查”或“持续采集”。两种模式此阶段只显示真实限制说明，不启动任何采集组件。
3. 把本机原文搜索与 AI 授权彻底分开：样机用显式 `QueryScope` 调本地查询服务，不创建、扩大或暗示 Codex 的活动授权范围。
4. 实现两个时间滑块与精确本地时间输入、群/时间/关键词过滤、完整原文和引用展示；可见的默认结束时间向上对齐到下一分钟，无效时间文本禁用查询，范围或关键词变化立即清空旧结果并更新状态。
5. 窗口始终显示“QQ 未连接、NapCat 未启动、AI 未连接、数据仅为脱敏内存样例、不能证明真实 QQ 历史可读取或完整”。

**验证**

- 第 4 个群无法启用且不会静默替换已有选择；模式提示与在线要求准确。
- 起点包含、终点排除，群和时间外的同关键词消息不会泄漏；空查询禁用、无结果不生成 AI 推测。
- 样机项目不可发布，Release 不包含 fixture；XAML 不引用本地 CLR 类型，避免 WPF `*_wpftmp` 临时项目落入源码目录；`OutDir` 等覆盖也不能逃出 D 盘。

**提交**：`feat: add sanitized desktop interaction prototype`

### 任务 4：真实主动导入可行性门

**文件**

- `docs/research/qq-export-formats.md`
- `src/QqAiAssistant.Sources.Import/Detectors/*`
- `src/QqAiAssistant.Sources.Import/Parsers/*`
- 对应脱敏夹具与测试

**步骤**

1. 查证当前 Windows QQ 或明确工具的实际导出入口；只有用户取得工具/格式/版本明确的真实脱敏样本后才实现该适配器。
2. 应用直接以只读流解析用户外部管理的源文件，记录哈希但不复制、不长期托管原文件；删除界面提示外部原文件不受应用控制。
3. 自动检测格式但不猜测缺失字段；每批记录工具/格式版本、文件哈希、解析器版本、实际时间边界、跳过数量和警告。
4. 附件只记录实际存在的引用/缓存状态，不能因为消息有文件名就宣称附件可取。
5. 调研公开本地库工具只形成事实报告；不运行取密钥脚本、不调试 QQ、不读写运行内存。

**验证**

- 真实版本化脱敏 fixture 验证群/成员身份、时间、回复和警告；损坏、截断、重复、未知版本、乱序和缺字段样例安全失败或带警告导入。
- 同批重复导入幂等；重叠批次只保留一个规范消息和多个来源观察。
- 拿不到真实样本时明确记录“当前没有受支持的历史导入格式”，不以自造 fixture 通过此门，转入 NapCat 路线。

**提交**：`feat: validate versioned user-provided history`

### 任务 5：NapCat 无登录审查与 OneBot 防火墙

**文件**

- `eng/Inspect-NapCatLayout.ps1`
- `docs/operations/napcat-path-audit.md`
- `src/QqAiAssistant.OneBotGateway/Configuration/*`
- `src/QqAiAssistant.OneBotGateway/Protocol/*`
- `src/QqAiAssistant.SourceProbe/*`
- 对应测试

**步骤**

1. 先审计拟固定的 NapCat 官方源码提交，记录数据库 passphrase 监听、native bypass、注入和相关环境开关；当前源码的 `NAPCAT_DISABLE_BYPASS=1` 不能被误称为同时禁用 passphrase 获取。
2. 在任何二进制下载/启动前展示源码审计和剩余行为；若用户不接受任一组件取得密钥或使用注入/绕过，则 NapCat 路线硬停。批准后才从项目 GitHub Releases/官方文档取得固定版本，记录 URL、提交、版本和 SHA-256。
3. 启动前注入 `NAPCAT_WORKDIR=D:\QQ-AI-Assistant\ThirdParty\NapCat` 和经源码验证有效的 `NAPCAT_DISABLE_BYPASS=1`，但不声称这些变量能控制全部 NTQQ 账号路径或禁用 passphrase 监听。
4. 新增仅开发期的 `QqAiAssistant.SourceProbe` 可执行宿主，复用最终依赖注入、网关、采集和存储组合；其发布和输出均在 D 盘，正式安装包排除它。
5. 未登录主号时审计已出现目录和监听；随后必须用隔离测试账号/虚拟机对同一版本完成登录后进程树写入追踪，因为账号级配置/数据路径可能只在登录后出现。没有测试账号/隔离验证时视为未验证并硬停。
6. 所有必需第三方程序、状态、缓存以及可配置临时目录必须在 D 盘；只有逐项列名、无法由应用控制的 Windows 系统管理写入可例外。任何其他 C 盘写入都硬停，除非用户明确修改存储需求。
7. 首版网关与托盘客户端同进程，进程技术上持有全权限 token；依赖注入只把 token 交给网关模块，UI、MCP、导入器和解析器代码路径不接收、不记录、不返回它。
8. 阶段一采用显式读动作 allowlist。发送、撤回、禁言、踢人、群管理、未知/新增 action 和通用 JSON pass-through 全部硬拒绝。
9. WebUI 和 OneBot 只允许 loopback，令牌随机生成；配置目录限制为当前 Windows 用户，同时承认同用户恶意进程的剩余风险。
10. 输出实际路径、监听、版本、内部 passphrase/bypass、风险和清理办法报告；全部满足后才进入主号登录停点。

**验证**

- 用户批准依赖行为之前不下载/启动 NapCat；全程无自动扫码、密码输入、安全验证绕过或主号连接。
- `SourceProbe` 能独立承载扫码后的事件循环和最终采集组合，且不会进入正式发布清单。
- 合约测试枚举已知写 action，并验证未知 action、大小写/别名和通用透传不能绕过。
- 日志和诊断包不含 token、二维码或会话凭据。

**提交**：`feat: add audited read-only OneBot boundary`

### 任务 6：真实数据源验证、采集与实验性补查

**前提**：任务 4 已有真实导入样本，或者任务 5 通过且 QQ 登录停点获得用户明确批准。

**步骤**

1. 若任务 4 已有真实样本，先完成真实导入的重叠与检索验证；否则在隔离账号路径验证和主号登录停点都通过后，由 `SourceProbe` 承载用户本地扫码且不要求 QQ 密码，先用一个非敏感测试群验证。
2. `SourceProbe` 与最终客户端复用同一组合；事件进入采集服务后再次校验白名单，规范化文本、回复关系和附件元数据，幂等落库。
3. 心跳/生命周期检测到断连后记录缺口；表面在线仍可能静默漏事件，绿色仅代表连接观测。
4. 历史补查使用 `message_seq + count + reverse_order` 分页并按时间本地停止；保存游标、返回边界和终止原因。
5. 空页、重复页、乱序、过期转发、无法前翻和限流都有页数、数量、耗时上限；全部标为尽力补查。

**验证**

- 至少一个真实来源的群/成员/时间/回复映射正确；相同消息跨导入、实时和补查只形成一个规范消息且保留所有观察。
- 每秒 50 条持续 60 秒的录制事件不静默丢失；过载留下明确缺口/错误。
- 重放幂等；D 盘低于 5GB 暂停补查，低于 2GB 停止资料库新写入。
- 出现安全验证、频繁掉线或异常设备提醒时停止自动重试。

**提交**：`feat: ingest live and best-effort QQ history`

### 任务 7：薄 WPF 客户端与 Codex 验收

**文件**

- `src/QqAiAssistant.App/App.xaml*`
- `src/QqAiAssistant.App/Views/*`
- `src/QqAiAssistant.App/ViewModels/*`
- `src/QqAiAssistant.App/Controls/TimeRangeSelector.xaml*`
- `src/QqAiAssistant.App/Controls/CoverageTimeline.xaml*`
- `tests/Questions/academic-questions.json`
- 对应 UI/核心/MCP 测试

**步骤**

1. 单个 WPF 托盘进程承载界面、设置和进程内采集宿主；默认不开机自启。
2. 实现群列表默认全不选、先选 1～3 个、三种模式、双端滑块与精确时间框双向同步。
3. 显示来源观察、导入批次、连接观测、补查返回、已检测中断和未知区间，不显示无法证明的“完整率”。
4. “关闭窗口”缩到托盘；“停止后台并退出”结束整个客户端进程。只有以后拆 Worker 才引入常驻 IPC。
5. 授权卡片持续显示群、绝对时间和代次。新范围只要含旧范围没有的数据（含同数量换群、时间平移、撤销后重授）就重新同意；纯子集缩小免确认。
6. 到 Codex 配置停点获批后才生成项目 `.codex/config.toml`：`enabled_tools` 精确白名单、`default_tools_approval_mode = "prompt"`，所有工具声明只读。重启后枚举最终生效的 MCP inventory；额外用户级/插件 MCP 存在即保持 QQ 查询禁用，等待用户选择项目层禁用或隔离环境。
7. 使用 20 个 QQ 资料库问题，每题带人工金标准答案、关键事实和允许证据映射，计算引用覆盖率、引用正确率和关键事实召回率。

**验证**

- 键盘操作、缩放、跨日/月、Windows 时区转换、起止颠倒、托盘生命周期和默认不自启。
- 拒绝首次启用、同数量换群、时间平移、从无授权重授、纯子集缩小、撤销和调用中撤销均有可重复测试。
- 从可信项目重启 Codex，确认 STDIO 程序来自 D 盘；最终生效的 MCP inventory 只有获批 server/白名单（不把 Codex 内建工具混入此断言），每次工具调用出现批准提示，且未擅自修改用户级 `~/.codex/config.toml`。
- 引用覆盖率和正确率均至少 90%，关键事实召回率至少 85%；无答案题不编造，有答案题不能用拒答通过。
- 至少 20 次启动测试从创建进程计到窗口完成首帧且搜索框可输入，p95 不超过 5 秒。在 100 万消息/接近 10GB 附件元数据场景下空闲 10 分钟记录 `Private Bytes`；低于 600MB 为非阻塞目标，未达要记录。

**提交**：`feat: add tray client and verified Codex workflow`

### 任务 8：腾讯文档本地只读桥

**前提**：腾讯文档 Token、空间/文件范围和内容发送停点获得用户明确批准。

**步骤**

1. 只连接 `https://docs.qq.com/openapi/mcp`，Token 从 Windows 凭据保护区加载并只以精确 `Authorization` 头发送；不得把该头带到其他主机。
2. 读取实际 `tools/list` 并同时核验远端名称与输入 schema；不兼容即禁用。
3. 本地桥保存独立的空间/文件 allowlist 和 `docs_scope_generation`。三个工具都携带代次，在远端调用前和返回内容前各校验一次并过滤 allowlist。任何新增可访问数据或从无授权重授都重新同意，纯子集缩小免确认，撤销使进行中调用失败。
4. 只暴露 `tencent_docs_query_nodes`、`tencent_docs_search_files`、`tencent_docs_read_content` 三个本地包装工具：节点每页最多 50 项、搜索词 1～200 字符且每页最多 20 项、正文单次最多 20,000 字符并用受控游标继续。
5. 创建、编辑、删除、未知/新增工具、跨空间猜 ID、额外 schema 字段和任意方法透传全部拒绝。
6. 结果使用腾讯文档证据格式：本地证据编号、file_id、标题、空间、实际定位、检索时间和摘录哈希；无权限、格式不支持、登录或验证码限制时只留链接和原因。
7. 单独新增 `[mcp_servers.qq_ai_tencent_docs]`，不改 `qq_ai` 的 8 工具白名单；文档 server 的 `enabled_tools` 精确为三个包装工具，`default_tools_approval_mode = "prompt"`。
8. 若用户启用腾讯文档，增加至少 10 个纯文档问题和 5 个 QQ+文档混合问题，分别使用金标准证据映射计算三项指标；未启用则标为 N/A，不能声称文档问答已验收。

**验证**

- Token 不出现在配置、环境转储、日志、诊断包、异常消息或模型上下文中。
- 用假远端动态改变 schema、加入写工具并尝试跨空间 ID，确认桥不会自动暴露；三个工具的过期代次/调用中撤销、输出上限、断网、限流和 Token 过期均清楚降级。
- 重启可信项目中的 Codex，确认最终生效的 MCP inventory 只有获批的 `qq_ai` 与 `qq_ai_tencent_docs` 两个 server，各自只有精确白名单且每次调用提示；任何其他用户级/插件 MCP 使文档查询失败关闭，不擅自修改用户级配置。
- 纯文档题和混合题各自达到引用覆盖率/正确率 90%、关键事实召回率 85%，不能用 QQ 题总体占比掩盖失败。

**提交**：`feat: bridge Tencent Docs read-only tools`

### 任务 9：备份、删除、附件与网页

**步骤**

1. 本机轮换快照保留 7 份；一键导出使用用户另设恢复密码，并验证在不同 Windows 安装/不同 DPAPI 用户下恢复。
2. 按群/时间级联删除规范消息、`message_observations`（其本身仅含哈希/元数据）、有序元素、索引、派生文本、附件、临时文件和含旧正文的托管快照；应用目录外用户源文件/导出副本明确不受删除控制。
3. 附件默认只记元数据。链接仍有效且用户授权时才下载；默认单文件 100MB，超限逐件确认。
4. 原附件、OCR 和解析产物均加密落盘。Defender 不可用或扫描失败时不自动解析。
5. 解析器无数据库/附件主密钥、默认无网络且有 CPU/内存/时间/输出上限；不运行宏、脚本或压缩包。
6. 网页获取不带 QQ/浏览器 Cookie 或默认凭据；每次解析、重定向和连接前阻断私网/保留地址与 DNS 重绑定。登录/验证码页只留链接。

**验证**

- 持久静态文件搜索不到原附件或派生文本明文；处理中允许的单任务受限临时明文在正常完成后立即清理，模拟崩溃后须在下次启动清理完成再通过扫描，并测试缓冲区/临时文件最佳努力清零。
- 跨系统备份恢复、删除后空闲页/索引/快照检查、半下载清理、容量/收藏策略、恶意文件和 SSRF 负测全部通过。

**提交**：`feat: add recoverable encrypted content handling`

### 任务 10：发布与第一阶段总验收

**文件**

- `eng/Publish-Local.ps1`
- `eng/Verify-PhaseOne.ps1`
- `docs/operations/install.md`
- `docs/operations/privacy-and-removal.md`

**步骤**

1. 发布到 `D:\QQ-AI-Assistant\App\staging`，验收后原子切到 `App\current`；安装/卸载只操作解析并验证过的固定子目录。
2. 跑完设计规格第 16 节验收并保存不含敏感正文的报告。
3. 用一个非敏感测试群完成试运行后，再由用户决定是否扩大群范围。

**验证**

- 干净启动、升级、崩溃恢复、仅卸载程序、保留数据重装、全部清除和备份恢复。
- 实际监听无非 loopback；进程树写入追踪只出现已披露路径/Windows 管理例外。
- 工作区只保留源码与 Git 元数据；所有生成物在 D 盘。

**提交**：`release: package QQ AI assistant phase one`

## 5. 当前执行范围

当前已完成任务 0、1、脱敏检索切片和任务 3.5 的不可发布交互样机。下一步仍处在真实数据源/NapCat 的强制停点之前；未经新的明确批准，只保留源码、D 盘工具链与脱敏测试设施：

- 不安装或启动 NapCat；
- 不显示二维码、不登录 QQ；
- 不读取聊天记录；
- 不下载或运行 QQ 数据库取密钥工具；
- 不写入 `.codex/config.toml`；
- 不取得腾讯文档 Token；
- 不实现 QQ 写回。

到达任一强制停点时，先展示实际检查结果，再等待用户决定。
