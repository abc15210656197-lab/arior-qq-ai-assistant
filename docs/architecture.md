# Arior 架构与修改入口

先按要改变的行为定位代码。下表中的客户端路径相对 `src/QqAiAssistant.App/`，测试在对应的 `tests/QqAiAssistant.*.Tests/` 下。构建、文件租约和本地提交遵循 [AGENTS.md](../AGENTS.md)。

## 一条消息经过哪些地方

1. `OneBotGateway` 接收 QQ 消息。会话类别、来源和时间边界在归档前确定。历史翻页可以跨越多个时间戳相同的页面。
2. `Platform.Windows/Storage` 负责本机加密归档、检索所需数据和分页。`Contracts` 保存跨项目使用的类型。`Search` 与 `Sources.Import` 分别承担查询和导入。
3. 客户端从授权范围取材料。主对话按问题准备材料并阅读，学业整理从持久队列取通知，两者分别产生回答和学业事项。模型调用经过所选通道，监控从调用状态生成画面。
4. `Mcp` 提供查询与请求控制，`SourceProbe` 是单独的工具入口。修改客户端交互时，无需同步改变这两个入口的协议。

## 改哪里，怎么验证

| 任务 | 先读这些文件 | 相关测试 |
| --- | --- | --- |
| 收件、补查、断点续读 | `OneBotGateway/OneBotCollectionCoordinator.cs`、`LoopbackOneBotClient.cs`、`OneBotMessageNormalizer.cs` | `GroupHistoryStartBoundaryTests`、`GroupHistoryConversationKindTests` |
| 归档深分页和字节预算 | `Platform.Windows/Storage/EncryptedMessageArchive.Conversations.cs` | `ConversationArchiveTests` |
| 收件界面、定位图片 | `Presentation/Workspace/InboxView.xaml`、`MainWindow.InboxNavigation.cs`、`MainWindow.ImagePreviews.cs` | `InboxQqStyleTests`、`WorkspaceCompositionTests` |
| 存储、文件库、备份 | `Presentation/Workspace/StorageView.*` | `StorageManagementPageLayoutTests`、`FileLibraryPageLayoutTests` |
| 模型设置、用量、补查面板 | `Presentation/Workspace/` 下的 `ModelSettingsView`、`ModelUsageView`、`CoverageBoardView` | `SettingsColumnsLayoutTests`、`CoverageBoardViewModelTests` |
| 对话记录刷新 | `ViewModels/MainWindowViewModel.History.cs` | `ChatHistoryRefreshRaceTests` |
| 阅读、附件、传输 | `Services/FullReadAiService.cs`、`Services/LocalAi/CodexCliScopedMedia.Streaming.cs`、`CodexCliAppServerPool.cs` | `FullReadDispatchAuthorizationTests`、`CodexCliSelectedImageReuseTests`、`CodexCliTransportIsolationTests` |
| 整理调度、恢复、手动重试 | `Services/AcademicWorkflow/AcademicWorkflowController.cs` 和 `AcademicWorkflowStore.cs` | `AcademicOfficialDispatchProgressTests`、`AcademicWorkflowStoreTests` |
| 通知提取和时间理解 | 同目录的 `AcademicNoticeExtractor.cs` 是流程入口，找具体逻辑看 `.BatchRules`、`.CandidateValidation`、`.DateTimeParsing`、`.Schedule*` 和 `.Registration` | `AcademicNoticeExtractorTests`、`AcademicImplicitClockTests` |
| 学业卡片、周历和交互 | `Presentation/AcademicDrawer.xaml` 放布局，`.Cards.xaml`、`.Week.xaml`、`.Controls.xaml` 分别放对应资源 | `AcademicDrawerResourceTests`、`AcademicDrawerLayoutTests` |
| 监控和轨道 | `Services/ModelActivityHub.cs`、`Presentation/ModelMonitorView.xaml.cs`、`ModelMonitorCanvas*`、`ModelMonitorMaterialOrbits*` | `ModelActivityProviderCooldownTests`、`ModelMonitorDockedMaterialTests.cs`、`ModelMonitorMaterialOrbitGeometryTests` |
| MCP 取消、请求身份 | `Mcp/McpJsonRpcServer.cs` | `McpRequestIdentityTests` |

## 容易改错的边界

- **界面**。主窗口负责页面组合与导航，页面内部控件使用各自的 WPF 名称范围。跨页调整先看 `WorkspaceCompositionTests` 的真实编译视图。共用样式在 `Workspace/ShellStyles.xaml` 和 `SettingsStyles.xaml`，设置分栏由 `SettingsColumnsPanel` 布局。
- **监控**。画面上的工作中心决定唯一轨道，单中心用圆，两中心用横向八字，三中心用三瓣曲线。所有参与材料共用同一条虚线及运动路径，保留各自的真实归属、占比和详情。按中心计数时包括发送前补查，并保留三路阅读的临时空槽。验证时覆盖只共享一项、仅图片不共享、完全不共享、三路降到两路、详情暂停、缩放和关闭系统动画。
- **授权与归档**。准备好的材料在实际发送及重试时仍须有效。用合成会话和隔离测试目录验证撤销、取消、重启和乱序场景。真实账号、归档和 API 凭据不属于回归样本。

## 协作前后快速检查

在仓库根目录用 PowerShell 7 执行。第一条读取项目文件里的静态引用，检查依赖方向和循环，大文件排名仅用于定位。第二条按项目的 D 盘策略构建并运行测试。

```powershell
./eng/Test-ProjectArchitecture.ps1 -ShowGraph -TopFiles 10
./eng/Invoke-Test.ps1 -Configuration Debug
```

多人同时工作时可分别认领页面或服务及相应测试。涉及同一窗口、测试项目文件或共享资源时，由一人合入公共入口并统一验证，避免多个构建共用一套中间文件。
