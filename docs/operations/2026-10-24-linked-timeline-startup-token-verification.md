# 2026-10-24 双层时间轴、启动补查与无损精简核验

## 当前交付状态

源码及 Release 构建已完成，完整回归通过。用户 10 月 24 日确认正常关闭旧助手后，已备份加密库、安装新版本并读回桌面入口和清单；没有强制结束客户端或 QQ。新版实机界面与在线验收尚待完成，不能将以下合成测试描述为真实 QQ 全历史测试。

## 修复与边界

- 双层时间轴：上层粗选，下层线性放大，两端细线相连，原生可访问端点支持 1 分钟/Shift 15 分钟调整。拖动开始使旧范围结果失效，保留灰色轨道；松手后 700 ms 读取最终范围。不清空后重建所有按钮。144 个真实区段改用细斜线，点击可查看区段原因与重试。
- 业务同步也跟随交互：拖动开始取消已排/进行中的自动历史补查，按住不移动也不触发新查询；松手只排最终范围一次。不停止独立实时收件。密集状态聚合及启动基线读取转后台，UI 发布前重查版本/取消状态。
- 正在提问且等待补查决定时，可在原问题内重试同步；不创建第二个问题，也不先把原文发给 AI。范围改变、授权撤销和取消仍使旧决定失效。QQ 同步通知不再因含“未向 AI 发送”而误显示模型设置入口。
- 启动过去的固定历史总时限改为连续 2 分钟无实际进度；页数、处理数或会话推进延长等待。登录恢复和单次接口仍各自有限时。历史未完成时，健康实时连接可以保持收件进入，不再被迫离线。删除“完成当前地标再进入”文字；v6 加载器本身、顺序、SVG 和退出协议未修改。
- 复用成功核对历史与上次核对开始前 5 分钟的交集。首次没有可信时间时保守重查；旧缺口不能被最新实时消息隐藏。较新的失败/暂停扣掉旧完成收据，冲突只重开所在时间桶；扩展重试起点时撤销该会话旧完成标记。普通提问前核对也扣除后来的失败，避免红色时间条却被旧完成收据判 Ready。
- 无损请求精简：仅编码来源标签本来已有的群名、成员、日期、时间与编号；每条全文、空白、重复、顺序及质量注记不改。未知/非公历旧标签完整回退，资源 metadata 不新增上传。派生汇总维持原格式；引用仍有随机 nonce、白名单与冲突防护。未实现摘要缓存、只读新增问答或抽样。
- 回答底部显示模型请求次数及接口实报的累计输入/输出 token；不把未报告用量填 0，不把字节节省说成 token/费用节省。

独立复核纠正了早先对日志 200 的解释：SourceApiRejected 行中 ApiReturnCode=200，而 HttpStatusCode=null，不能将这个 200 写成 HTTP 200。源码的该分类发生在 HTTP 传输成功之后，是 OneBot 来源业务查询失败；CursorRepeated 是来源不推进游标。它们与“QQ 未连接”不同。未放松账号/会话/消息身份核验、未跳过无效页冒充成功、未修改来源接口协议。仍可能有真实来源拒绝、游标或登录限制，需要在线重试验证，不能保证已经全部消除。

## 测试证据

Release 构建零警告、零错误。最终官方完整回归：1412 通过、0 失败、0 跳过：App 806、Windows 305、Gateway 106、SourceProbe 72、MCP 60、Core 32、Search 16、Import 15。

主要新增用例：原生双层端点/细轨交互，拖动期间零元数据查询/零自动业务补查、松手一次；旧结果迟到不得回绿；原问题 busy 状态重试只调用一次合成模型；健康收件不被历史失败停止；上一启动交集、时钟回退、失败顺序、冲突桶与扩大起点重开；逐字解码、Unicode/空白/重复、未知标签/资源防泄漏、135 个前缀的预算上界、长文完整重构及原始/派生请求区分。

另一次独立纯合成测量通过：2000 条重复群名/成员/日期的短消息，模型材料 JSON 从 439,029 降至 119,404 UTF-8 bytes，减少 319,625 bytes（约 72.8%）；逐行解码与旧格式原文、标签完全相同。这里只比较该合成分布的请求材料字节，不包括所有系统提示/汇总请求，不是真实 QQ 文本的 token/费用节约承诺。日志 `D:\QQ-AI-Assistant\Temp\compact-measure-20261024.log`。没有发起云端请求。

日志：`D:\QQ-AI-Assistant\Temp\build-combined-final2-20261024.log`、`test-combined-final2-20261024.log`；构建主体输出另在本次工具执行记录，磁盘日志主要记录前置核验。较早未通过记录保留：测试旧包装分段等价断言已按新共享表包装更新为原文/顺序/预算等价，保留严格内容检查；Nullable 测试比较修正。一次独立 ACL 策略自测与预检扫描交错，导致扫描正确拒绝临时的合成不可信目录；该目录由原自测清理，重新串行运行构建/全测通过。未改真实权限来绕过保护。

源码路径策略通过；62 项共享 ACL 描述符、26 项精确缺失路径策略及全部 D 盘策略测试通过。D 盘最近读回剩余约 32.47 GB。原 v6 `splash/nju-splash.js` SHA256 仍为 `23EE5C948FC25665B78AB03D0E688DE46FB7BEDCF1E2E299D1E0C1B1B542069A`，顺序仍为北大楼、南大星、杜厦、苏州。

## 修改文件

界面：`MainWindow.xaml`、`MainWindow.xaml.cs`、`Presentation/RangeTimeline.cs`、新增 `Presentation/PrecisionTimelineViewport.cs`、`Presentation/SplashHostPolicy.cs`、`StartupWindow.cs`、`App.Startup.cs`、`App.xaml.cs`。

状态/同步：`ViewModels/TimeRangeViewModel.cs`、`MainWindowViewModel.CoverageTimeline.cs`、`MainWindowViewModel.Sync.cs`、`MainWindowViewModel.Workspace.cs`、`ChatTurnViewModel.cs`；`Services/CoverageTimeline.cs`、`LiveDesktopSession.cs`、`LiveDesktopSession.Inbox.cs`、`LiveDesktopSession.Startup.cs`、`StartupIncrementalSync.cs`、新增 `StartupHistoryReusePolicy.cs`；存储层 `EncryptedMessageArchive.CoverageTimeline.cs` 的有界桶数上限。

AI：新增 `Services/LocalAi/CompactEvidenceTransport.cs`，修改 `LocalAiRequestSizer.cs`、`CitationAliasTransport.cs`、`LocalAiModels.cs`、`Services/FullReadPlanner.cs`。

测试：新增/扩展 `RangeTimelineTests`、`TimeRangeViewModelTests`、`CoverageTimelineViewModelTests`、`CoverageTimelinePlannerTests`、`ArchiveReadinessViewModelTests`、`WorkspacePreferencesTests`、`StartupIncrementalSyncTests`、`StartupHistoryReusePolicyTests`、`AutomaticArchiveTimelineInteractionTests`、`FullReadMainWindowViewModelTests`、`CompactEvidenceTransportLosslessTests`、`CompactEvidencePackingContractTests`、`FullReadPlannerEfficiencyTests`、`QwenCitationAliasTests`、`QwenAiClientTests`、`AiTokenUsageTests`。

说明及设计：`docs/live-user-guide.md`、双层时间轴设计、本次启动复用/精简设计及此记录。工作区既有其他修改保留，未整体提交、清理或重置。

## 安装与数据保护读回

正常关闭后未发现助手进程，数据库无 WAL/SHM。以独占只读句柄复制加密库至 `D:\QQ-AI-Assistant\Backups\Managed\before-linked-startup-20261024-55aca708b81944dcbe628c0687e615b8\messages.db`；193,298,432 bytes，源库/备份 SHA256 均为 `F473E0C249137676172C3127C047249B595E16C37187B8CC908237F98DE4F981`。旧使用说明也保存在同一备份目录。未导出明文聊天、未清除登录资料/密钥，未迁移或清理任何旧发布。

新发布：`D:\QQ-AI-Assistant\App\release-20261024-002728-15cb550e682c4094a2da6597c296114d`。43 文件、30,365,617 bytes，清单 SHA256 `8BFB5D06A519E7F37C22C0D69D415639EC41D1D4C0423235CA30191A0D6BB1FD`。版本安装器已核验逐文件长度/哈希，并独立读回桌面快捷方式目标和工作目录为该发布，参数仍为 `--live`。旧快捷方式备份在 `App\LiveBackups\versioned-20261024-002728-15cb550e682c4094a2da6597c296114d`，旧发布保留。

正式使用说明更新后与源码文档 SHA256 一致：`4988B406B142D31867571DB01675DB2FF3C01066F6C16DF06DFED1CF6E22BE14`。安装结束可用空间 32,250,449,920 bytes。

桌面核验受工具启动限制：list_apps 首次超时，等待后重试成功；两次通过返回后再验证无进程的显式新版路径启动均报 `accessibility window-opened handler did not become ready`。刷新窗口列表及进程检查均没有助手窗口/进程，因此没有把工具错误误当成客户端启动成功。已请求用户双击桌面入口。尚未进行新版真实收件、补查或 AI 问答；本次没有发送 QQ 消息或云模型请求。
