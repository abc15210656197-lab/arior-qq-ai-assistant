# QQ AI 助手（Arior）项目开发与多 Agent 协同规范

本文件是 **Claude Code**、**Codex**、**Antigravity（Gemini）** 三个 Agent 共享的项目权威操作入口。任何 Agent 开始改动本仓库代码前，请先阅读并遵守本规范。

按功能找源码、测试和协作边界，请看[架构与修改入口](docs/architecture.md)。在 PowerShell 7 运行 `./eng/Test-ProjectArchitecture.ps1 -ShowGraph -TopFiles 10` 可检查项目依赖并查看大文件排行。

---

## 1. 目录边界与 D 盘铁律

- **源码仓库**：`C:\Users\brad\Documents\Codex\2026-08-20\new-chat-2`（解决方案 `QqAiAssistant.sln`）
- **构建、测试、运行与工具链根目录**：`D:\QQ-AI-Assistant`
  - `.NET 10 SDK`：`D:\QQ-AI-Assistant\Toolchain\dotnet\dotnet.exe`（固定版本 `10.0.400`）
  - 编译输出：`D:\QQ-AI-Assistant\Build\`（`Directory.Build.targets` 强制校验 D 盘构建回执）
  - 正式客户端发布：`D:\QQ-AI-Assistant\App\release-*`
  - 运行数据：`D:\QQ-AI-Assistant\Data\`
- **多 Agent 协同基础设施（全量落 D 盘）**：`D:\AgentCollab\`
  - Agent Mail 服务与 CLI：`D:\AgentCollab\mcp-agent-mail\`（数据位于 `D:\AgentCollab\data\agent-mail\`）
  - Beads 任务图谱：`D:\AgentCollab\beads\bd.exe`（数据位于 `D:\AgentCollab\data\beads\qq-ai-assistant\.beads`）
  - 封装与运维脚本：`D:\AgentCollab\scripts\`

> **硬性约束**：禁止将新缓存、依赖、构建中间文件、临时数据库或测试输出写入 C 盘；禁止绕过 `Directory.Build.targets` 的 D 盘构建回执检查。

---

## 2. 正确的构建、测试与安装方式

仓库 `eng\` 下的策略脚本（如 `DDrivePolicy.psm1`、`Enter-DevEnvironment.ps1`、`Invoke-Build.ps1`、`Invoke-Test.ps1`）使用 .NET Core API，**需要 PowerShell 7（`pwsh.exe`）**，不可直接用 Windows PowerShell 5.1 裸跑，也不可在未生成 D 盘回执的情况下直接调用 `dotnet build` / `dotnet test`。

- 全量构建：`eng\Invoke-Build.ps1 -Configuration Debug`（或 `Release`）
- 全量测试：`eng\Invoke-Test.ps1 -Configuration Debug`（或 `Release`）。默认先调用同配置的构建入口还原依赖并构建当前源码，构建成功后才运行测试。
- 仅重跑已经构建的同配置测试产物：`eng\Invoke-Test.ps1 -Configuration Debug -UseExistingBuild`。此模式不会构建当前源码，适合复跑刚验证过的产物。
- 定向跑单个测试类（示例）：先通过 `eng\Enter-DevEnvironment.ps1` + `New-DDriveBuildReceipt` 生成回执，再执行 `D:\QQ-AI-Assistant\Toolchain\dotnet\dotnet.exe test ... --no-restore --filter "..."`，并在 `finally` 中调用 `Remove-DDriveBuildReceipt` 清理回执。
- 安装新版客户端：`eng\Install-VersionedLive.ps1`（如客户端正在运行且不立即重启，可加 `-NextLaunch` 预置）。

---

## 3. 三端多 Agent 协同协议（防隔离、防踩文件）

三个 Agent 通过两套共享本地基础设施打通协作：

### A. 通信与文件锁：MCP Agent Mail（`mcp-agent-mail`）
- **MCP 端点**：`http://127.0.0.1:8765/mcp/`（三端均已配置）
- **人类查看面板**：`http://127.0.0.1:8765/mail`
- **服务启停与巡检**：
  - 启动：`powershell -File D:\AgentCollab\scripts\Start-AgentMail.ps1`
  - 状态：`powershell -File D:\AgentCollab\scripts\Status-AgentCollab.ps1`
  - 停止：`powershell -File D:\AgentCollab\scripts\Stop-AgentMail.ps1`
- **项目统一标识（`human_key`）**：`C:\Users\brad\Documents\Codex\2026-08-20\new-chat-2`

**每个 Agent 的标准协作流程**：
1. **开工前同步**：
   - 调用 `ensure_project`（`human_key` 为本仓库绝对路径）与 `register_agent`（在 `program` / `task_description` 注明自己是 `Claude Code`、`Codex` 或 `Antigravity` 以及当前任务）。
   - 调用 `fetch_inbox` 检查其他 Agent 的最新交接消息、设计决策和风险提示；调用 `list_agents` 确认当前活跃协作者。
2. **改文件前先声明文件租约（File Reservation）**：
   - 修改代码前调用 `file_reservation_paths` 锁定自己要改的精确文件或目录 glob，避免两个 Agent 同时修改同一个文件（尤其是 `MainWindow.xaml`、`App.xaml`、`MainWindowViewModel.*.cs` 等高频文件）。
   - 如发现目标文件已被另一 Agent 锁定，先发消息协调或改做不冲突的任务，**禁止强行覆写**。
3. **完工后交接与释放**：
   - 完成改动并验证测试通过后，立即调用 `release_file_reservations` 释放文件锁。
   - 调用 `send_message` 通知其他协作者：改了哪些文件、做了哪些验证、是否已提交 commit、遗留事项或接口变化。

### B. 共享任务与依赖图谱：Beads（`bd-qqai`）
- **统一调用命令**：`D:\AgentCollab\scripts\bd-qqai.cmd <子命令>`
  （该脚本已将 `BEADS_DIR` 锁定至 `D:\AgentCollab\data\beads\qq-ai-assistant\.beads`，避免在 C 盘生成数据库）
- **常用命令**：
  - 查看当前可执行任务：`D:\AgentCollab\scripts\bd-qqai.cmd ready`
  - 查看所有任务：`D:\AgentCollab\scripts\bd-qqai.cmd list`
  - 创建任务：`D:\AgentCollab\scripts\bd-qqai.cmd create "任务标题" -t task -p 1`
  - 认领任务：`D:\AgentCollab\scripts\bd-qqai.cmd update <id> --status in_progress --assignee <你的Agent名>`
  - 记录进展备注：`D:\AgentCollab\scripts\bd-qqai.cmd comment <id> "进展/决策说明"`
  - 完成任务：`D:\AgentCollab\scripts\bd-qqai.cmd close <id> --reason "验证结果与对应 commit"`

---

## 4. Git 提交与安全卫生

- 本仓库为纯本地 Git 仓库，**严禁未经用户明确指令擅自添加远端或 `git push`**。
- 每完成一个独立功能或修复并通过对应测试，应及时提交小颗粒度本地 `git commit`，避免长时间积累大量未提交变更导致多 Agent 协作冲突。
- 严禁提交密钥、Token、`.dpapi` 凭据、本地数据库（`*.db` / `*.sqlite`）、日志或临时输出文件。
