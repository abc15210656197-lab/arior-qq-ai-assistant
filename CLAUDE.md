# CLAUDE.md

请严格阅读并遵守同目录下的 [AGENTS.md](./AGENTS.md) 中的全部项目边界、构建规范、Git 规范与多 Agent 协同协议。

核心速查：
1. **协同通信与文件锁**：通过已配置的 `mcp-agent-mail` MCP（`http://127.0.0.1:8765/mcp/`，`human_key` 为 `C:\Users\brad\Documents\Codex\2026-08-20\new-chat-2`）在动工前查收件箱并声明文件租约（`file_reservation_paths`），完工后释放租约并向其他 Agent 发送交接消息。
2. **共享任务看板**：使用 `D:\AgentCollab\scripts\bd-qqai.cmd`（`ready` / `list` / `create` / `update` / `close`）读写共享任务与依赖，数据库固定在 D 盘，勿在 C 盘初始化新的 `.beads`。
3. **D 盘构建红线**：编译和测试必须使用 PowerShell 7 配合 `eng\` 脚本与 D 盘构建回执，所有产物落在 `D:\QQ-AI-Assistant\`。
