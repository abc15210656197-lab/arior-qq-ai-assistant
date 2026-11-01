# 2026-10-25 时间轴、启动复用及滚轮验证

本次用户要求修复后重启，替代先前暂不重启限制。登录卡住排查继续取消；未完成阶段桥已从生产撤回，不运行派生 NapCat。保留独立的有效二维码到达后再显示窗口及单次目录预检修正。

## 修改

- `TimelineScale.cs`、`RangeTimeline.cs`：上下域均线性，拖动连续预览，松手分钟吸附；原两条线、灰色原位标记、第三预览线及彩条冻结保留。周、日标签按真实比例布置，拥挤时省略。
- `StartupHistoryReusePolicy.cs`、`LiveDesktopSession.Startup.cs`：启动直接复用全部可靠绿色，只建立非绿及新增时间任务。
- `EncryptedMessageArchive.Conversations.cs`：有界读取同账号、同会话、当前窗口内未完成的精确窗口元数据；保留原起止与游标，新增尾段独立核对，不能把旧游标套在更晚结束时间上。不能跨绿色复用；其余缺口仍纳入计划。
- `WheelScrollBehavior.cs`、`MainWindow.xaml/.cs`：四个列表像素虚拟化；每格 36 DIP，小 delta 比例累计，单事件最多 72 DIP，嵌套只消费一次，到边界交父区域；不改系统设置、键盘和原生拖条。
- `DeferredLoginPresentation.cs`、`LoginWindow.xaml/.cs`、`App.xaml.cs`、`MainWindowViewModel.Workspace.cs`：有效二维码赋图后才显示登录窗，隐藏阶段在开屏/主页面报告；代际、取消和所有权转移测试覆盖。
- `docs/live-user-guide.md`：更新绿色规则、旧窗口与新增尾段，以及匀速时间轴和滚轮说明。

## 编译与回归

初次构建发现新增测试单个 params 参数的 target-typed new 歧义，改为显式 ArchiveRequestedInterval 后通过。路径检查发现 XAML 本地 CLR 附加属性会触发 C 侧 WPF 临时项目，因此移除该接线，改为构造器调用；没有放宽路径策略。

Release 构建零警告、零错误。完整回归 1594 通过、0 失败、0 跳过：App 873，Windows 320，Gateway 202，SourceProbe 76，MCP 60，Core 32，Search 16，Import 15。移除 XAML 接线后的最终包再次构建并复测 App。路径检查通过。

日志：

- `D:\QQ-AI-Assistant\Temp\build-linear-green-wheel-final-20261025.log`：首轮编译错误，已修正。
- `D:\QQ-AI-Assistant\Temp\verify-linear-green-wheel-20261025.log`：完整回归。
- `D:\QQ-AI-Assistant\Temp\verify-final-wheel-wiring-20261025.log`：最终接线构建及 App 回归。

## 备份

旧助手正常关闭后，无 App 进程、数据库 WAL/SHM 均不存在；数据库独占复制，源与备份 SHA256 一致。正式使用说明也已备份。

- 目录：`D:\QQ-AI-Assistant\Backups\Managed\before-linear-green-wheel-20261025-38234f857a5f4628b49703fac8f0821b`
- 数据库：616083456 字节。
- SHA256：`A823E45DC45D11754F30A211792794DD446B11690D0F064D25D97C5864B17DAC`
- 时间：2026-10-25 10:36:30 +08。
- 收据：`D:\QQ-AI-Assistant\Temp\linear-green-wheel-backup-20261025.json`

## 已知边界

旧运行日志中 19 个未完成会话由 14 个重复翻页（6 群、8 私聊）与 5 个私聊初次请求业务返回码 200 构成；未出现本轮控制字符验证错误或来源超时。不能把业务 200 当作 HTTP 成功或空历史完成，重复页也不能证明已到底。仍不可核实的范围保留非绿与重试，不删除原归档。

QQ 无按时间直接跳转接口，定位旧非绿缺口可能仍经过绿色来源页；旧游标失效仍有一次从最新定位恢复。绿色不会再作为启动补查目标，不代表运输层绝不重复经过该页。

## 安装和实机

最终接线 Release 再次构建零警告、零错误，App 873 项复测通过。2026-10-25 10:40:53 +08 安装至 `D:\QQ-AI-Assistant\App\release-20261025-024045-8ad0b683710c4b04a9a1f995d238ccab`，43 个文件；清单 SHA256 为 `C3B88DD15F2B154080A2F4D6C1016ECC0904BAE9937FB293853DFFBDA6920075`。桌面快捷方式的目标、工作目录、`--live`、清单以及源/目标 DLL 哈希均独立读回一致。正式使用说明已复制并核对 SHA256 `8821D14227D6AFB79B6FD429605E900DEF34B3F156D62B05CE84BEA3C9EF2FC3`。

10:41:26 +08 已实际启动新版本 PID 37672，开屏地标动画和本地准备页可见。用户随后提供 19 会话仍未完成的开屏截图；只读本次日志仍有重复页与私聊业务 200 拒绝，两类来源异常未被这次调度复用修复消除。日志累计失败事件可能包含同会话不同窗口或重试，不能等同唯一会话数。10:58:47 日志仍有补查进度，未再次关闭或重启。

实机滚轮和时间轴拖动尚未完成验收；合成 WPF 行为回归已通过。不能把安装和构建通过写成来源历史已补齐。
