# 时间状态条、启动跳过及补查卡顿修复核验

## 已确认原因

补查原实现捕获 WPF 同步上下文，HTTP 页返回后的落库、保存检查点、部分归档查询继续在 UI 线程执行。正常页也逐条调用 IngestHistory，每条独立事务及即时容量/ACL 门禁。实机只读 WMI 容量查询暖态抽样约 53–64 ms，等待不表现为高 CPU，却阻塞界面。并非据硬件低占用推测。

部分补查失败是成功返回但游标缺失/重复，被错误兜成 SourceUnavailable。旧日志也有零页来源失败，但没有 HTTP/API 数值或传输分类，无法证明全部会话同一原因。

## 实现边界

- 连接、收件准备、精确范围核对/补查由单个后台操作承接，原互斥与捕获范围不变，不按消息并行。
- 正常历史页单次事务并保留即时 D 盘安全门禁；批次内容冲突回滚后才逐条隔离。已归档原文不覆盖，取消不冒充完成。
- 收件本地已读写入移出 UI；会话目录只通知实际变化，不因单计数重建整个列表；归档计数读取单飞。
- 时间状态条分桶查实际归档元数据、精确完成收据、闭合失败/暂停记录及内存活动。多选全部覆盖才绿色；绿色不是完整历史保证。运行中不持久化永久紫色。
- 主页面左下通知，设置分区左侧竖排，错误独立占位不覆盖内容。
- 开屏保留用户原 v6 模块与 SVG，独立底栏文字；随时可选择跳过联网，本地安全核验仍必须通过。联网任务取消排空，离线锁定拒绝迟到连接通知，不保存为自动收件关闭。
- 网关使用闭合错误分类和独立 HTTP/API 数值，只记运行内会话序号、Group/Private 类型、计数与错误码。无正文/账号/游标/URL/密钥。

## 验证记录

源码策略及原模块 SHA 已核对。Release 编译已成功，零警告零错误。首次回归暴露了新增诊断字段契约、Incomplete 期望和测试超时下限；均修正测试或对应实现，没有放宽安全断言。最终完整回归、版本安装与真实启动结果将在完成后追加，不以源码或单次编译替代实际验收。

最终 Release 完整回归 1338 项通过、零失败零跳过：App 732、Windows 305、Gateway 106、SourceProbe 72、MCP 60、Core 32、Search 16、Import 15。Source path、62 描述符/26 精确消失策略用例、重复模块导入、D 盘策略均通过。

已安装版本 `D:\QQ-AI-Assistant\App\release-20261023-123747-1956c9828c3c4484939db9fb48778a10`，43 文件，30,324,304 bytes。清单 SHA256 `66C09D0794D8F38EFCB495F21E855AF82C4D7955252BB11043B5CA7C13D3BDDC`；安装器核对全部载荷、桌面快捷方式和卷标识，未修改旧发布、未强杀进程。

用户正常关闭旧助手、确认无 WAL/SHM 并独占打开数据库后，备份加密库至 `D:\QQ-AI-Assistant\Backups\Managed\before-coverage-performance-20261023-bb998801996d4fefa23e6bd96dea497c\messages.db`，174,354,432 bytes。原库/备份 SHA256 一致：`7E9E38A077B33204F3DDE65513257F5B3DF34001A864472CC8A6D6C563B3FAA4`。旧使用说明同时保留，新使用说明读回 SHA256 `D1A6099E86A1136057E9B0ADC8B869AFA4E1F1A62C3B1D09EA419B719F8618F7`。

实机启动已看到原版金线建筑在完整本地准备和 QQ 恢复期间持续显示，底栏文字与操作不覆盖建筑。其余在线收件/补查、跳过和工作台布局仍在实机核验中。

实机补充：开屏 QQ 自动登录未恢复，未自动弹扫码；点“跳过联网准备”后排空登录恢复任务，完成当前动画退出并进入唯一主窗口，未见该固定 profile 的 WebView2 进程残留。主窗默认千问 qwen3.8-max 已选中；左下通知区、左侧竖排设置和独立不遮挡的故障区域均可见。选定原有参考群后，24 个分段显示历史核对收据及最新橙色缺口，点击橙段已展开准确区间、归档计数、未完成原因和重试按钮。未把今天缺口涂绿，未发送 AI 请求。

真实自然新消息接收、在线补查吞吐/界面响应和全体失败会话的精确来源错误仍需本人完成 QQ 登录后核验。本轮不能声称已解决所有上游 QQ 历史不可用，或保证任何时段完整；仅已修正有证据的软件卡顿、错误归类、续传停滞与显示逻辑。

## 主要文件

开屏：`App.xaml.cs`、`App.Startup.cs`、`StartupWindow.cs`、`Presentation/SplashHostPolicy.cs`、`Presentation/StartupSkipRequest.cs`、`Services/StartupIncrementalSync.cs`、`Services/LiveDesktopSession.Startup.cs`、v6 外层 `host.html/host.js`。用户原 `nju-splash.js` 及四幅 SVG 未改。

界面与状态：`MainWindow.xaml/.cs`、`Services/CoverageTimeline.cs`、`Services/LiveDesktopSession.CoverageTimeline.cs`、`EncryptedMessageArchive.CoverageTimeline.cs`、VM 的 `CoverageTimeline/Workspace/Sync/Chat/Diagnostics/Inbox` partial、`GroupOptionViewModel.cs`。

补查与性能：`LiveDesktopSession.cs`、`LiveDesktopSession.Inbox.cs`、`HistoryBackgroundWork.cs`、`HistoryPageWriter.cs`、`ConversationHistoryBackfill.cs`、`ILiveDesktopSession.cs`；来源分类在 `OneBotModels.cs`、`LoopbackOneBotClient.cs`、消息格式核验，闭合日志在 `DiagnosticEvents.cs` 和 `LocalDiagnosticLog.cs`。精确缓存策略在共享 ACL 策略、`WindowsStorageProbe.cs`、`WindowsAcl.cs` 和 PS 扫描器。对应新增与回归测试一起通过。
