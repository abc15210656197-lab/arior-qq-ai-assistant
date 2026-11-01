# 2026-10-24 下层定位与重复启动提示修正

## 范围与当前状态

用户已明确批准下层游标、垂线、准确时间共同跟随；色段改为较粗的窄实心平行四边形；进入后不重复开屏缺口，但保留左侧通知和失败状态。设计已记录于 `docs/superpowers/specs/2026-10-24-linked-locator-and-quiet-entry-design.md`，仅该设计文件独立提交为 `61f39d4`；既有用户修改与其他实现未整体提交。

源码修改和 Release 编译完成，零警告零错误。最终完整回归 1423 项全部通过，零失败零跳过；已安装并核验清单与桌面入口，实机视觉验收尚未完成。本记录不将合成布局测试冒充实机运行或来源端错误已修复。

## 直接原因与修改

1. 上层拖动每次执行 `new(start,end)` 重建下层域，使下层起止点恒为左右边界。现交互时冻结线性坐标域，越界按倍数仅扩展并留余量，折返不缩；松手才将最终所选区间重新铺满。下层两个原生端点同步高亮，垂线和本地分钟时间标签以真实 UTC 映射定位。标签测量排除旧 Margin，防止连续移动时位置反馈偏移。
2. 144 个原生色段按钮由均分布局改为 Canvas，按每条元数据自己的时间起止定位、裁剪，不能随新选区拉伸旧颜色。填充路径 `M3,0 L6.5,0 L3.5,16 L0,16 Z`，宽 6.5、高 16 DIP，平行斜边间距 3.5 DIP，无描边。按钮继续原位复用、可点击，未知范围不被染为绿色。
3. `ContinueStartupWithLiveReception` 原来显式将开屏结果再放入工作台横幅；历史失败 setter 还可能留下另一条同源失败横幅。现仅确认清除精确匹配的已披露接收/历史失败提示，将完整缺口保留到左侧通知。单独跟踪历史失败字符串，处理 Failed→其他会话 Completed 后旧横幅仍存留的边界；进入后清掉跟踪，不设置全局静音。无关新错误不被清，之后同样的历史失败或新的写入失败仍会显示。

没有更改已归档内容、来源页身份核验、自动收件偏好、AI 授权/请求、密钥或登录资料。原 v6 建筑、扇面、流星模块及 SVG 完全不在此次修改范围内。

## 来源失败解释的只读核对

截图“21 个会话未完成”不是已保存归档被删除。最新脱敏记录的前后两段各有 21 次历史读取终止：CursorRepeated 14、SourceApiRejected 5、SourceInvalidMessage 2；记录是尝试次数，不含稳定会话标识，不能从合计 42 次尝试去重宣称为 42 个不同会话。业务拒绝码为 ApiReturnCode=200，HttpStatusCode=null，不把业务码误写成 HTTP 200。没有在这段记录中找到 SourceTimeout、SourceTransport、StorageDenied。

Connect/ResumeInbox/StartAllCollection 只负责目录及实时 WebSocket，不能将两段相同分布归因于“开始收件必然额外扫一遍历史”。启动选择重试可以重新核对未完成窗口，但日志未记录本人选择，不能据此确定该次重跑触发者。

14:37 不能仅凭截图精确分摊。界面等待计时包括等待本人选择；最后失败批次的计时还包括本地检查点保存，并非纯 HTTP、也不是所有成功批次总时长。每批持久化和检查点仍有安全门禁；不是每批全树扫描。本次只处理 UI 重复和定位，不把这些来源失败或总耗时报告成已经消除。

## 测试与文件

新增 `Presentation/LinkedLocatorContractTests.cs` 七个合成布局用例：起/止粗拖内点、左右越界与折返、松手回填、极值日期、颜色按自身时间裁剪、144 按钮复用、实心几何、无障碍文本、标签中心与垂线实际对齐。原时间轴/覆盖状态/自动补查交互测试保留。

`WorkspacePreferencesTests.cs` 更新已确认进入用例，新增后续新失败仍提示、无关 UI 错误不被清除、实际 HistoryProgress 失败路径及 Failed→Completed→进入→新 Failed。测试只使用合成状态，不连接 QQ 或调用云模型。

生产文件：`Presentation/RangeTimeline.cs`、`Presentation/PrecisionTimelineViewport.cs`、`ViewModels/MainWindowViewModel.cs`、`ViewModels/MainWindowViewModel.Workspace.cs`。说明文件：`docs/live-user-guide.md`、此次设计和本记录。

首轮回归记录：本次工具输出（PowerShell 转录未完整收进原生命令输出，`build-locator-20261024.log` / `test-locator-20261024.log` 不能单独证明全量结果）。App 首轮 817 例中 814 通过，3 例指出交互开始前的等值域对象被无意义重建；生产代码已改为日期边界不变时复用同一不可变视口，保持开始冻结到实际拖动的稳定性，未删除或放宽相关断言。其余 7 个项目均通过。

最终回归重新使用独立官方脚本进程并捕获其输出到 `D:\QQ-AI-Assistant\Temp\build-locator-final-20261024.log` 与 `test-locator-final-20261024.log`。结果 1423 通过：App 817、Windows 305、Gateway 106、SourceProbe 72、MCP 60、Core 32、Search 16、Import 15，零失败零跳过。源码路径策略通过；没有并行执行会改变合成 ACL 的策略自测。

## 更新前数据保护

客户端进程数为 0，数据库无 WAL/SHM。独占只读复制加密库到 `D:\QQ-AI-Assistant\Backups\Managed\before-locator-20261024-6055d03b55974057af0c44c8b68479e0\messages.db`，235,081,728 bytes；源库与备份 SHA256 一致：`0F789250619A9A5BE922AE3EB44B5455E5903E2A818476888A476EBBE92AC856`。旧正式说明同时保留。没有删除登录、密钥、消息或旧发布。

## 安装读回

新发布 `D:\QQ-AI-Assistant\App\release-20261024-023920-607450f4c76b4b9691facc55c1806197`，43 文件、30,369,405 bytes；清单 SHA256 `FE88C45374DF9F8ACDEF855DF9954BAC590854DA2EE07594A8A4B7ED7739B871`。版本安装器逐文件验证通过；独立读回桌面快捷方式目标及工作目录均为该发布，参数 `--live`。旧发布不改，旧快捷方式备份在 `App\LiveBackups\versioned-20261024-023920-607450f4c76b4b9691facc55c1806197`。新正式说明源/目标 SHA256 都为 `9D78F02A49B4A5F8F74B9866E0FF2881AA8580BCC59E9238E5811519C3712109`。安装后可用 31,985,623,040 bytes。

开始实机查看时 list_apps 首次超时，按规则等待后恢复；随后用户追加明确要求继续修复同几个会话反复出现的来源错误。底层诊断作为后续独立工作继续，本轮 UI 改动的合成测试/安装不能证明底层来源故障已解除。
