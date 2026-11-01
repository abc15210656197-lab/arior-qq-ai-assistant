# QQ AI 学业助手：2026-10-16 Process Monitor 准备

## 已获授权

用户明确答复“允许”，对应上一轮请求：微软官方 Process Monitor 短时文件路径诊断，程序/配置/记录在 D 盘；允许必要管理员权限、临时诊断驱动和工具系统设置；首次条款及权限提示由用户亲自确认。不是允许自动接受 EULA、无限制采集、读取聊天正文、全群收录、扩大时间范围、关闭用户普通 QQ、放行新的未知 C 路径或创建验收标志。

初始回查 QQ/NapCat 进程零、Procmon 进程零、应用资料库 45056 字节、路径验收标志不存在。D 盘 NTFS/健康、ACL 与非重解析根预检通过，可用 47753273344 字节，超过 15 GiB。没有继续清理，空间变化不归因于本轮操作。

## 官方工具包

从微软官方页面解析到 `https://download.sysinternals.com/files/ProcessMonitor.zip`，下载到 `D:\QQ-AI-Assistant\Temp\downloads\ProcessMonitor-4.11.zip`；只展开至新的 `D:\QQ-AI-Assistant\ThirdParty\ProcessMonitor\4.11\bundle`，没有覆盖既有目录。临时目录设置为 D 盘。下载包 SHA256 `80A6442B46AF762ED1432F6FEC3F7E20366BED62A2522B3486503398A40A1128` 是本地记录基线，不是声称官网发布了此哈希。

包含 Eula.txt 和三个架构的 EXE，无独立 CHM。三个 EXE 文件版本均为 4.11、Authenticode Status 均 Valid、Signer 均 Microsoft Corporation。四个文件精确长度及 SHA256 记在同版本根目录的 `artifact.json`；展开树未见重解析点。没有执行 x86/ARM64 程序。

读取已签名公开程序的内置 Usage 文字确认有 `/NoConnect`、`/BackingFile`、`/LoadConfig`、`/SaveApplyFilter`、`/Runtime`、`/RingBufferSize` 等开关。其 Usage 明确 `/Runtime` 为指定秒数后退出，接受 1–3600 秒；`/SaveApplyFilter` 仅用于导出，不能拿它当采集丢弃过滤开关；`/Terminate` 是结束所有 Procmon 实例，不能当按 PID 隔离。仍须在本版界面/Usage 核对完整含义及大小单位，不能猜 `/NoCapture` 或手造 PMC 二进制。

## 当前准确停点

已在再次确认没有 Procmon 实例后，用 x64 官方 EXE 打开配置窗口：

`/NoConnect /BackingFile "D:\QQ-AI-Assistant\Temp\procmon-setup\configuration\configuration-only.pml"`

使用用户已批准的手动 UAC，进程 PID 50284。没有 `/AcceptEula`、`/Quiet`、`/NoFilter`、开机记录、网络/注册表采集或 QQ 启动。当前返回的唯一窗口标题为 `Process Monitor License Agreement`；配置输出目录尚无文件，QQ/NapCat 进程仍零。

已请求用户亲自阅读并选择 Agree/Decline。助手没有点击条款同意、处理安全权限提示或开始捕获。不能把打开许可窗口称为诊断已完成或工具过滤已配置。

## 用户确认后才能继续的步骤

1. 确认工具仍处于未采集状态；用官方界面完成只保留目标进程的文件系统活动、丢弃过滤事件、排除注册表/网络/进程/线程/分析/IPC 类别及 D backing file。
2. 从官方界面导出配置到 D，先验证本版过滤/时间/空间能力和全体 PML 分卷的总字节看门狗；不能只监测一个主文件。全局 Terminate 前必须核对实例归属，无竞争时才使用。
3. 先以不含真实 QQ 数据的短时合成测试证明过滤、落盘和停止有效，再安排覆盖登录成功阶段的一次有界验证。不因设置已勾选而声称过滤有效，也不在配置阶段启动无限制全系统采集。
4. 保留既有群/时间与消息读取停点；QQ 路径验收、实际收录及 AI 分享均仍未通过。

微软官方说明：<https://learn.microsoft.com/en-us/sysinternals/downloads/procmon>。

## 用户确认条款后的界面连接故障

用户明确回复“已确认”。随后只读进程窗口元数据已从许可窗口变为 `Process Monitor - Sysinternals: www.sysinternals.com`，PID 仍为 50284、Responding=true；不再重复要求用户接受许可。

Computer Use 的 `sky.list_windows()` 超时；按技能故障恢复规则，等待两秒重试一次，仍超时；重置 node_repl、重新导入 `@oai/sky` 并再试一次，依然超时。到此停止自动 UI 调用，不猜坐标、不绕过到 PowerShell UI Automation、自建 helper 客户端或自动处理安全提示。未进入过滤、开始采集、导出配置等界面动作。

2026-10-16 08:02 左右只读检查：配置输出目录仍无文件，PROCMON* 已登记驱动数零，QQ/NapCat 进程数零，资料库仍 45056 字节，路径验收标志仍不存在。由于界面控制组件未能恢复，自动配置和合成测试均未执行；不能声称捕获过滤或限额已生效。Procmon 配置窗口保留，原来的 NoConnect 启动方式未被助手改动。

## 用户再次要求开始后的恢复尝试

用户要求“开始，并解释一下现在这是干啥”。主流程解释这是接入前的 QQ 文件路径/操作结果核验，而不是读取群正文；成功登录、设置截图、实际归档和 AI 问答四种状态分开。初始只读回查 Procmon 已退出、QQ/NapCat 仍零、资料库 45056 字节、路径标志不存在；没有假定原 PID 仍然有效。

界面组件 `list_windows` 本次已恢复响应。重新核验四文件哈希、x64 微软签名、D 路径/ACL/15 GiB 门槛及无竞争实例后，重新以相同 NoConnect 参数打开 x64 Procmon，PID 7808。没有自动接受条款。当前返回的主窗口 ID 为 1182478；截图明确显示 `No events (capture disabled)`。

重要：截图底栏还显示 `Backed by virtual memory`，因此不能以命令行中有 BackingFile 参数就声称 GUI 当前 backing 配置已指向 D。实际文件保存位置尚须配置和复核，严禁现在开始捕获。

自动点击 File、Alt+F，以及显式激活刷新后尝试 Ctrl+L，均未见菜单/过滤窗口或其他可证实变化。没有继续重复输入或改用 PowerShell UI Automation；原因未确认，不能仅据此断言是管理员权限/UIPI。只读窗口清单未返回 LockApp 窗口，但这不等于证明所有安全桌面状态。当前只读回查配置目录仍无文件、QQ/NapCat 仍零、路径标志仍不存在。

因此停在需要用户手动打开过滤窗口并提供截图的具体一步；不要求再次扫码、不启动 QQ、不进行未过滤采集。后台合成验证方案已独立整理，但尚未执行，不能把过滤/时长/容量保护当已验证。

## 已保存配置及合成验证准备

用户后续照片确认三条已勾选的 Include：`Process Name is QQ.exe`、`Process Name is NapCatWinBootMain.exe`、`Event Class is File System`；Filter 菜单中 Drop Filtered Events 勾选。Backing Files 的 Use file named 选中，照片只足以确认 D 盘目录前缀，不能证明采集实际 backing 已切换。

用户先把完整文件名输入另存为地址栏而失败，后续“好了”后找到默认导出文件 `D:\QQ-AI-Assistant\Temp\procmon-setup\configuration\ProcmonConfiguration.pmc`，不是原计划的 `qq-path-check.pmc`。接受实际默认文件名，不要求用户重复导出。文件长度 2967，LastWriteUtc `2026-10-16T00:36:37.9037999Z`，SHA256 `A8E488BB97D52E5DEC7C9E369AB9A1238CA31208D7D1FCB22044C458D6940E57`。

该单文件原所有者为 Administrators。新增固定目标的 `eng/Repair-ProcmonConfigOwner.ps1`，依靠当前用户已有 FullControl 把 owner 设回运行根目录所有者；运行前检查精确长度/时间、祖先非重解析和身份，运行中只读句柄固定文件，运行后 hash、DACL SDDL、继承保护位均不变，owner 回读一致。没有新增权限、递归修改或额外 UAC。

只读结构检查完整走到文件末尾，记录名/值区间均在边界内；读到 `DestructiveFilter=1`、`Profiling=0`、`FlightRecorder=0`、RingBufferSize/Min 均 0，并找到两个目标进程名和 D backing 文字。未修改 PMC 字节，亦不以静态字段代替实测。

已准备 `eng/Test-ProcmonSynthetic.ps1`：固定已签名 Procmon 与 PMC 哈希；D 全新 GUID 单层目录；只运行微软 cmd.exe 的逐字节副本（命名为 QQ.exe 仅测试进程名条件），原 cmd.exe 作为排除对照，均只读自造 marker。真实 QQ/NapCat 不启动。先核对并关闭本会话唯一配置实例 PID 7808、精确启动时刻/映像/NoConnect 命令行，任何竞争实例均拒绝。

计划两轮：10 秒 Runtime 自退；第二轮两对照完成后用 1 字节低阈值故意触发停止。独立轮询整个会话目录大小、D 剩余空间、时间和竞争进程；128 MiB/15 GiB 是采样触发阈值，不是无越界保证。只对原始**合成** PML 使用 OpenLog/NoFilter/NoConnect/SaveAs CSV，不加 SaveApplyFilter，检查正对照成功读取、负对照缺席及所有保留事件 PID，再人工核对操作类别。该设计未执行前不称通过，不验证真实 QQ 路径，不生成路径验收标志。

### 第一次模拟运行：安全停止，但测试失败

会话 `D:\QQ-AI-Assistant\Temp\procmon-synthetic\69316996f81b4d4faa0b092621412a63`。执行前 PS5 纯解析 0 错误、复制的微软 cmd 签名 Valid，采集关闭时 marker 烟测退出 0。用户授权下启动诊断宿主 PID 10296，主号 QQ/NapCat 始终未启动。

Procmon 初始 PML 逻辑长度预分配 134217728 字节，整个会话峰值 134581946，立即超过原 128 MiB 触发阈值；helpers 尚未启动。主循环与后台监控同时进入停止路径，后台发现临时 Terminate helper 后不能再安全全局终止，最终保留句柄紧急停止，ExitCode=-1。最终 PML 658874 字节，报告 failed，不导出或判断过滤通过。保留失败记录，不删除或伪装成成功。

已修正：总会话阈值为 256 MiB，包含全部文件及初始预分配；每轮先检验已有文件加 128 MiB 的余量，不自动提高额度。只有独立 Job guardian 发起容量/空间/时长停止；主流程失败时写本轮固定 stop.request 等待握手，收尾等待 guardian 完成后才能兜底。guardian 保留进程 handle 后核验身份、发布 ready，markers 必须等 ready。低容量演练仅把同一总目录阈值降到 1 字节；实际退出码和起止时间保留，普通自然退出不直接断言由 Runtime 导致。

重新生成独立会话 `D:\QQ-AI-Assistant\Temp\procmon-synthetic\dc2b86515a1e47b4bfc45e78945eeb22`，脚本 SHA256 `329022F4AF770CD99E1154504CB269F7FE305BF468EAFCD7A903EDB2FC10861E`；2026-10-16T01:00:51Z 启动诊断宿主 50236。配置 SHA 未变，无真实 QQ/NapCat 与竞争 Procmon。结果待回读，不能预记成功。

### 第二次模拟运行：启动对照成功，正常停止未通过

独立 guardian 于 `2026-10-16T01:00:53.7835905Z` 认证进程并发布 ready。正 marker 的合成 QQ.exe PID 2100 和负 marker 的系统 cmd.exe PID 51112 均正常退出 0，没有启动真实 QQ/NapCat。运行期间记录 72 次 guardian 轮询，会话峰值 134583130 字节，低于 256 MiB。

但是 `/Runtime 10` 未产生所要求的正常自退；20 秒后 guardian 按时触发停止，官方 `/Terminate /Quiet` 在当前停止等待期内也未完成，最终用已认证的保留句柄强停，ExitCode=-1、实际进程存活约 26.3 秒，PML 最终 2609403 字节。报告仍为 failed，不执行后续低阈值轮次/CSV导出，不把单纯“有 PML”称为过滤/停止通过。`Runtime` 内置公开 Usage 确实写明秒数后 terminate，实际差异尚未查明，不能直接猜为权限、UIPI 或配置错误。

结束回查：两个诊断宿主及 Procmon 均已退出；全会话文件 owner/ACL 检查通过；原 PMC SHA 未变。D 约 46.96 GiB 可用，消息库仍 45056 字节，真实路径验收标志仍不存在。准备只打开该**合成** PML 的 NoConnect 导出/界面观察，查有无阻挡对话框；不新增真实采集。

### 合成 PML 只读导出与可见窗口观察

`eng/Inspect-ProcmonSynthetic.ps1` 固定上述 PML SHA256 `45CA77B1181BFC2A0B1424BC18BC66C459B9380BC60552CFF0528C8E3A4E6567`，只用 OpenLog/NoConnect/NoFilter/SaveAs/Quiet，不重新采集；独立 runspace 20 秒精确保留进程对象停止、主循环 30 秒/128 MiB/空间保护，不使用全局 Terminate。

第一次保护原 PML 的只读共享句柄时，截图发现“Unable to open … for reading”模态；输出会话 `dd50f4e4fa3745ef975c02822fa39fa4`，没有导出，20 秒停止有效。不能把该提示当作原来 Runtime 失败的原因，它也可能由此处共享保护影响。

修正为保留原 PML 的只读保护，复制并校验工作副本后只让工具打开副本。会话 `787fd91eee2b45c6a4e4491882a018c3` 在约 1.1 秒退出 0，生成全部保留事件 CSV；原文件与工作副本最终 SHA 均未变化。独立复核 1861 行：进程名仅 QQ.exe，PID 仅合成 2100；正 marker 有 200 次 SUCCESS ReadFile，负 marker 0 次。12 种操作均是文件活动：CloseFile、CreateFile、CreateFileMapping、FileSystemControl、QueryAttributeInformationVolume、QueryBasicInformationFile、QueryDirectory、QueryEAFile、QueryNameInformationFile、QueryOpen、QueryStandardInformationFile、ReadFile。该合成对照符合采集过滤预期，但强停仍不等于干净完整关闭，不能由此通过真实路径门槛。

为观察原采集卡住状态，去掉 Minimized、增加最多八次窗口标题变更记录，使用新会话 `4bff0ee3df0341e2aa5292efe73ba67c`。首次可见截图是正常事件主窗口，展示 1861 行并明确 D backing，无可见错误模态。后续仍未自然退出，由独立 20 秒监控触发并最终精确句柄停止。只能说明该观察时点未见弹窗，不断言不存在任何阶段的模态、不猜权限原因。

官方 Usage 及微软采集文档支持 Runtime 与 Quiet/Minimized 组合；没有找到足以解释本机行为的官方已知问题。仅核验当前官方工具候选版本，固定 4.11 和 QQ/NapCat 均不自动替换。真实消息、路径标志和 AI 授权范围保持未通过状态。

## 用户提供过滤器照片并要求代操作

用户手动打开过滤器并提供照片，随后明确要求“你来弄”。主流程重新尝试：第一次窗口清单超时，两秒后的限定重试恢复；当前窗口快照确实含 Process Monitor Filter 对话框、仍显示采集关闭和虚拟内存 backing。没有把用户照片中的像素坐标直接用于输入，先取了新快照。

按新快照点击 Architecture 下拉箭头后未见可证实变化。尝试使用返回的对话框索引 2、已显示的 Raise secondary action，接口明确返回 `element 2 has no cached secondary actions for Procmon64.exe`。没有猜测子窗口 ID 或通过其他 UI Automation 客户端绕过。后续只读 `list_apps` 仍只给主窗口 1182478，没有可单独选择的过滤器 Window 对象。

只读回查 PID 7808 仍响应、配置目录仍无文件、QQ/NapCat 零、资料库 45056 字节、路径标志不存在。不能声称已经添加 QQ/launcher Include，也不能声称 D backing、过滤丢弃、停止上限或合成验证已完成。当前阻塞是电脑控制接口不能操作此窗口，不是缺少用户对 Procmon 的授权；管理员权限或 UIPI 只能算待验证可能原因，未当成已确定根因或擅自扩大整个 Codex 的运行权限。

## 后续合成验证通过与早期判断更正

本节是后续证据追加，保留上述各时点的历史记录，不把先前失败会话改记为成功。尤其更正“进程在 10 秒后仍存活，所以 `/Runtime 10` 没有停止采集”的判断：**采集停止、窗口消失、PML 收尾及进程最终退出不是同一时点。**早期 20 秒后再等待约 6 秒就强停的测试，等待不足以观察本机完整退出；其强停结果本身仍有效，但不能据此认定 Runtime 失效或存在版本缺陷。

后续固定候选为从微软官方下载、单独放在 `D:\QQ-AI-Assistant\Temp\procmon-candidate\0ad17e805128460794b389ff87c27eaa\bundle\Procmon64.exe` 的 4.12。文件 2237720 字节，SHA256 `28495E642B2A465474A4EDC58380EAF8B7EE580F3FBCB4141061DEADAFE9B885`；本次独立回读 Authenticode 为 Valid、签署者 Microsoft Corporation。候选 ZIP 的本地 SHA256 为 `477754BF299C9E5B311C5666F7A4A48DFDB21265EAA8F0CCA70EF9D9552E3A10`。这些是本地固定基线，不声称微软公布了这些哈希。候选用于受控验证，没有替换 `ThirdParty\ProcessMonitor\4.11`；4.11 x64 文件当前 SHA256 仍为 `FC3AF5317C707E0555AD6E7590AD65CEB5C5085B053B41221944AC3CA3492D9C`。QQ/NapCat 版本也没有因此更换。

最终对照会话：`D:\QQ-AI-Assistant\Temp\procmon-synthetic\2441cca376df4624bc856363966286b1`。实际报告起止为 `2026-10-16T01:27:52.9749362+00:00` 至 `2026-10-16T01:28:57.5878868+00:00`，状态 `synthetic-comparison-complete-needs-operation-review`，FailureType/FailureMessage 均 null。独立读取报告、两份 guardian JSON 及两份原始合成 CSV，得到：

| 核验项 | Runtime 轮 | 容量看门狗轮 |
| --- | --- | --- |
| Runtime 参数 | 10 秒 | 30 秒，避免与容量触发混淆 |
| 对照开始前预热 | 5 秒 | 5 秒 |
| 合成正对照 PID / 导出总行数 | 52720 / 1861 | 49656 / 1856 |
| 正 marker 的 SUCCESS ReadFile | 200 | 200 |
| 负 marker 任意事件 / 停采后 marker 任意事件 | 0 / 0 | 0 / 0 |
| 晚到同名合成程序开始时点 | 约第 13 秒 | 约第 10 秒 |
| PML 首次从 128 MiB 预分配收缩 | 第 11.654 秒 | 第 6.727 秒 |
| 最终进程停止观测耗时 | 31.638 秒 | 26.547 秒 |
| guardian 原因 | process-exited；未发出 Terminate | session-size-threshold；Terminate helper 退出 0 |
| 最终 Procmon 退出码 / 强停 | 1 / false | 1 / false |
| 最终单个 PML 字节数 | 2698055 | 2311974 |

Runtime 轮窗口标题约第 11 秒变为空，PML 约第 11.654 秒收缩，但进程到约第 31 秒才退出；后台收尾可比可见停采迹象晚约 20 秒。晚到程序确实执行且退出 0，而其 marker 没有出现在完整原始导出中；结合此前正对照的 200 次读取，可支持本轮停止与过滤有效，不能仅以窗口消失或 PML 收缩其中一项作为证明。两轮 `ExitCodeSemanticsUnconfirmed=true`：退出码 1 的具体语义仍未确认，**不单独按退出码 1 判成功，也不单独按它判失败**。无强停不等于已证明所有真实场景无丢失。

原始 CSV 导出未用 SaveApplyFilter。两轮全部行的进程名均仅 QQ.exe，PID 分别仅是本轮合成正对照 PID；负对照及晚到合成 PID 均不在导出中。Runtime 的 12 类操作经独立核对为 CloseFile、CreateFile、CreateFileMapping、FileSystemControl、QueryAttributeInformationVolume、QueryBasicInformationFile、QueryDirectory、QueryEAFile、QueryNameInformationFile、QueryOpen、QueryStandardInformationFile、ReadFile；看门狗轮为同集合去掉 QueryAttributeInformationVolume 的 11 类。它们均为文件系统活动，没有据此扩大到网络、注册表或真实聊天数据。此处的 QQ.exe 仅是微软 cmd.exe 的逐字节副本，用于验证进程名条件；不是登录真实 QQ，也不代表已允许合成程序自身触碰到的任何新 C 盘路径用于真实接入。

最终保护值为**全会话目录 256 MiB 与 D 盘至少 15 GiB**，包含所有文件、全部 PML 分卷及 128 MiB 初始预分配，而非只看主 PML。它们仍是采样触发阈值，不是无越界保证或硬上限。独立 guardian 单独拥有停止职责，停止时允许最多 35 秒收尾并继续检查真实容量/空间边界；只有越界或收尾超时等失败条件才考虑对已认证的保留句柄强停，不能因为退出码 1 或进程暂存而提前强停。看门狗演练在对照完成后故意把阈值降至 1 字节，实际峰值 137750463 字节；这验证了停止触发，不是宣称能把写入量限制在 1 字节。Runtime 轮峰值 134587911 字节，均由实际报告和 guardian 记录交叉核对。

可重复核验的 SHA256 基线：

- 本会话 `Test-ProcmonSynthetic.ps1`：`6B3A531B6223A5A1C55F98F87095DEA81EE0D33561E833356A55DEDD029743C8`。
- 本会话 `synthetic-report.json`：`92A305033A2EAF3893535522E6DE76C87D0DE77149542D31608E3B40E23216F1`。
- `runtime.pml`：`7F31F5299F144742E39A634950BAE4FC49379A88F4F18DE41151BB45451E1F22`；`runtime-all.csv`：`C4F63C80692E4CF688A9B9EA4869392158A8B37AB21837BE0EC39DCADD282D71`。
- `watchdog.pml`：`D4C1F2518EE056B75F7329536C22C3AEC0A36D9CD96DCB58292362CA2C6F0925`；`watchdog-all.csv`：`5E1591D5DE9497BC5769AE14E3694B673D5EDEAFC79C719478D1F2D9F2DD3A3E`。
- PMC 仍为用户导出的 2967 字节原配置，SHA256 `A8E488BB97D52E5DEC7C9E369AB9A1238CA31208D7D1FCB22044C458D6940E57`；未手改配置字节。

到上述合成验证为止，报告明确 `RealLoginTested=false`、`RealPathsVerified=false`、`ChatContentsRead=false`。本次文档追加的只读回查中，`D:\QQ-AI-Assistant\Data\Database\messages.db` 仍为 45056 字节，`D:\QQ-AI-Assistant\Data\State\napcat-login-path-verified.json` 不存在。本轮没有真实登录、归档收录、路径验收或 AI 分享；以前成功登录的事实不能代替这些门槛。下一步仍须先验证真实登录记录器的元数据/有效期/停止联动，再安排覆盖真实登录阶段的有界路径核验，不能将此合成通过称为已投入生产。

## 新记录器无真实 QQ 的接线验证

Windows PowerShell 5.1 纯元数据测试发现 `FileAccess.Write` 句柄没有 WRITE_OWNER，不能用它设置所有者。改为同一个独占 FileStream 显式请求 Write、ReadPermissions、TakeOwnership，不增加任何 ACL trustee 或放宽 DACL；复跑 5 项原子发布/所有者/DACL/拒绝覆盖/失败清理测试全部通过。有效性回执 23 项纯测试及自有进程目录 41 项全 mock 测试也通过，均未启动真实 QQ。

随后仅运行新记录器与微软 cmd.exe 的合成副本，会话 `D:\QQ-AI-Assistant\Temp\login-path-traces\62c2f86ae94a4827998d2db7cf192dbe`。记录器 SHA256 `865AC0E897D4BEF4393804D9742943F3229C19309B8E2EE269C141085E5D0261`。控制副本 PID 15824 退出 0；主流程通过新鲜 Computer Use 窗口快照看到唯一匹配会话的 D backing 和 1857 个事件，才提交 capture confirmation，随后从普通用户端成功验证 ready 回执，剩余约 142 秒。此快照不是每条 marker 读取的离线复核。

主流程随后立即请求停止，没有调用真实 QQ 启动器。实际 report 为 requested-stop、ProcessExited=true、ReadyConfirmed=true、Forced=false、Incomplete=false、ExitCode=1（语义仍未解释），PML 3118259 字节、全会话当时 3498597 字节，FailureType/FailureMessage 均 null。终态 QQ/NapCat/Procmon 数均零，资料库仍 45056 字节，路径验收标志不存在。原始合成 PML 的独立离线复核与真实登录路径检查仍分别处理；此处不作生产验收。

该 PML 的独立离线复核输出于 `D:\QQ-AI-Assistant\Temp\procmon-synthetic\a436484fb309409ca9e56afa29657c86\readiness-smoke-inspection.json`：使用工作副本、NoConnect/NoFilter/SaveAs，无 SaveApplyFilter，导出退出 0、约 0.997 秒、无强停。1857 行仅 PID 15824/QQ.exe，marker 恰 200 次 SUCCESS ReadFile，11 种操作均为文件系统活动（CSV 无 Category 列，依据完整 Operation 集合分类）。原 PML 和工作副本 hash 均未变，最终 Procmon 为零。

## 首次真实启动预检拒绝与可恢复修正

准备会话 `002ab6a14bd24c3a851011ff60f22fa2` 后调用新版启动器，685 个固定程序文件逐项校验通过，但实际程序目录有 688 个文件，未知文件数量检查拒绝。没有启动 QQ 或记录器；本机面板立即恢复禁用。额外文件精确为上次本项目登录留下的 `guild1.db`（4096 字节，2026-10-14T10:51:15.2485150Z）、`guild1.db-shm`（32768 字节，10:51:15.2518198Z）、`guild1.db-wal`（424392 字节，10:53:15.2621202Z），均在 D 盘 bundle 根，不读取内容。

最小修正是把启动进程的 WorkingDirectory 从固定程序 bundle 改为 D 盘 runtime。固定源码的 NAPCAT_MAIN_PATH、NAPCAT_PATCH_PACKAGE、NAPCAT_WORKDIR 与 import.meta.url 路径不依赖 bundle 为当前目录，未发现明确阻断；公开包不含 launcher C++ 源码，因此 guild 数据库的具体创建链尚待真实 Procmon 验证，不能仅靠文件名或时间就下源码级结论。保留全部程序 hash 与未知文件数量门槛，不把数据库加入程序白名单。

`eng/Repair-NapCatWorkingDirectory.ps1` 在 QQ/NapCat 为零、两边目录 ACL/非重解析、三个目标均不存在、精确长度/mtime 不变的条件下，打开不读取字节的保留句柄，禁止其他数据读写但允许同卷重命名，将上述整套 3 个文件精确无覆盖迁到同版本 runtime 根。失败路径可逆序回滚。实际迁移完成 461256 字节，长度/mtime/owner/DACL 均不变，未删除、未哈希或解析数据库正文；bundle 恢复 685 文件、QQ/NapCat/Procmon 仍零。需要回滚时，先停止本轮自有 QQ，再将这三个精确文件从 runtime 原路移回 bundle；不能覆盖任何已存在文件或混合新旧 WAL。启动器纯脚本回归和源路径规则复测通过。

## 修正后第二次启动：未确认采集，因此未启动 QQ

自有进程收尾回执补充仅 PID/父 PID/创建退出 ticks/层级的身份清单，方便后续按真实树归属检查 PML；没有输出进程对象、命令行或 QQ 账号。51 项全 mock 回归通过。随后同一仍未使用的四文件准备会话通过完整预检，启动独立记录器，控制副本 PID 18804 在 13:55:43 左右正常退出 0。

本次 Computer Use 返回的唯一窗口标题确实指向该会话 PML，但截图画面不是 Procmon，不能当成已经看到了控制事件或 D backing，因此没有执行 Confirm helper。之后尝试恢复前台观察返回 `foreground window did not report a process id`；该时段记录器已经进入停止阶段，不能据此断言原因就是权限、用户操作或永久组件故障。

启动器等待 60 秒仍无有效 ready，于约 13:56:36 发出本会话 stop request，最终拒绝 `The approved diagnostic trace is not actively recording.`。实际记录器报告 requested-stop、ProcessExited=true、Forced=false、Incomplete=false、ReadyConfirmed=false、退出码 1，约 13:56:59 完成，PML 3790025 字节。这是干净结束但**未确认有效采集**的模拟控制记录；没有 launch-receipt、没有真实 QQ 启动，不得按“QQ 登录测试成功”或“路径已覆盖”处理。

终态回读 QQ/NapCat/Procmon 数均零，WebUI 已恢复 disableWebUI=true，资料库仍 45056 字节，路径验收标志仍不存在，D 盘约 47.12 GiB 可用。下一轮先协调桌面观察条件，不在拿到错误画面时盲目放行 QQ；固定群/时间、正文收录及 AI 分享停点没有变化。

## 真实登录完成、已知限制接受与正式接线

后续会话 `D:\QQ-AI-Assistant\Temp\login-path-traces\cdc596a41593448d880083130e9ced10` 覆盖了用户本人扫码确认。`login-observation.json` 于 2026-10-16T06:11:44.1848223Z 记录 ready、IsLogin/CoreReady=true、IsOffline/HasError=false；没有调用群历史接口。随后请求停止并精确清理本轮自有进程树，cleanup verified、仍运行和无法归属 QQ 均为零。记录器正常结束，ReadyConfirmed=true、Forced/Incomplete=false、PML 159455387 字节，SHA256 `42284A8B14307A865289C3A7984384422601BDD41C600F5C42238A46C468274D`。

只读离线分析输出 `D:\QQ-AI-Assistant\Temp\procmon-analysis\8aac1088765c47f2a46ab190a33cfad7\analysis-summary.json`，完整处理 368507 行。已识别的原生 QQ 消息数据成功 WriteFile 共 34358 次，均位于 `D:\HuaweiMoveData\Users\brad\Documents\Tencent Files`；但还有 6 次 `C:\$CachedWriteThrough` 分页写入无法定位具体文件、1039 条 `<Unknown>` 操作，以及 109 条进程退出后的清理事件（最大约 282.589ms）。这些限制不能解释为“任何 QQ 相关写入都只在 D”。此前允许的输入法和设备标记例外继续保留。分析没有读取聊天数据库或消息正文。

用户明确回答“接受限制，继续启用”后，写入 `Data\State\napcat-login-path-verified.json`：它是基于已观察原生数据根和用户接受的**运行放行记录**，明确 exhaustivePathVerification=false、knownLimitsAcceptedByUser=true、productionEndToEndVerified=false；不授予收录或 AI 正文披露权限。之前的“尚未验收”记载为各自时点事实，未被改写为完整路径保证。

用户随后确认第一轮只收录“南哪2026级本科新生咨询①群”，北京时间 2026-10-12 00:00 至本次收录开始前固定的截止时间。本地计划保存在 `Data\State\first-collection-consent.json`，要求唯一精确群名、backfill-once、仅本地归档、AI 未授权、持续采集未授权。计划本身尚不代表实际收录完成。

Release 客户端已安装到 `D:\QQ-AI-Assistant\App\current` 并建立“南大 QQ AI 学业助手”桌面快捷方式。保留可恢复的旧版本，正式载荷不包含演示 Fixtures。日常扫码登录接线正在编译验证：管理 WebUI 全程禁用，二维码在客户端显示，仅轮询本机认证的登录/状态接口，不使用 Procmon。

Codex 全局配置已注册 `qq_academic_archive`，配置改动前的完整副本保存在 D 盘受限备份目录。新服务只允许八个归档只读工具，无发送、撤回、群管理或通用接口转发。部署 DLL 的独立 stdio initialize/tools-list 握手通过，八工具均标记 readOnlyHint；当前对话的工具目录尚未出现这些工具，所以“已配置/握手通过”不等于“已在本对话加载”。实际内容仍须客户端限定群/时间并由用户确认 AI 披露后才可查询。

日常登录接线 Release 编译 0 警告 / 0 错误，36 项应用回归、4 项 fake HTTP readiness、3 项 Native ABI 纯布局检查通过；这些不代替真实扫码。2026-10-16T11:05:45.2432492Z 安装新载荷，27 文件逐项 hash 一致、Fixtures=0，App DLL SHA256 `0EA7BE8E40EA3746150AD119E8362D8A4385501FC7E5CEBF618036D7456A57C7`。旧客户端及快捷方式保留于 `D:\QQ-AI-Assistant\App\LiveBackups\20261016-110541-6726a0b2177142b5b9ebe09d1a88d464`。主流程随后于 11:06:40Z 以普通用户启动 PID 48760，GUI 临时目录也固定于 D；启动动作不授予群收录或 AI 查询授权。

用户亲自扫码并回复“已确认”后，日常客户端进入主窗。主流程通过客户端连接到真实群列表，唯一匹配“南哪2026级本科新生咨询①群”（仅记录群号末四位 1581），只勾选该群，模式为“打开后补查（实验性）”。UI 时间精度为分钟，2026-10-16T11:10:13.1347545Z 捕获截止，向下对齐为北京时间 19:10（UTC 11:10），开始为北京时间 10 月 12 日零点；该取整缩小而未扩大批准区间，并写入 consent 记录。

点击一次补查后，客户端最终显示“补查结束，处理 797 条来源记录；历史仍可能不完整。当前没有持续采集任务。”这是处理数，不冒充已独立复核的唯一消息数或完整历史。原数据库 45056 字节，活动 WAL 已增长至 3720392 字节，未读取原文验证；AI 状态保持未授权、原文结果为零。6099 没有监听。部署 stdio 代理现已成功连接真实 GUI 的命名管道，get-active-scope 返回 active=false，未请求正文，证明配置接线与授权门槛有效但还不是内容问答验收。

首轮元数据回执位于 `D:\QQ-AI-Assistant\Data\State\first-collection-receipt.json`。正式使用说明已独立保存到 `D:\QQ-AI-Assistant\App\正式客户端使用说明.md`，与工作区新指南 hash 相同；演示版说明未改。下一停点仅由用户在客户端亲自决定是否授权限定范围的原文向 Codex/OpenAI 披露；本对话的 MCP 工具目录仍未加载新服务器，不能把全局配置存在等同于当前会话工具已生效。

## AI 实际查询通过与默认授权更新

用户在客户端亲自确认后回复“已授权，不要那么繁琐，默认全授权”。本次约定记住的是**当前明确选择的群、有效时间与上下文条件的只读 AI 查询**，不自动选择全部群、扩大历史、授予 QQ 发送/撤回/管理权限或访问无关本机文件。`Data\State\ai-selected-scope-default.json` 保存直接用户要求及 protected policy；更改选区撤销旧代次后按新选区授权，关闭开关或撤销按钮持久关闭默认，普通退出不改变偏好。Release App 回归由 36 增至 50 项，通过；部署另行核验。

通过真实 GUI 命名管道读取授权状态及归档，首轮去重后 781 条；coverage 明确“已到指定起始时间”，仍不断言完整。查询“课”返回 2 条真实原文和稳定出处；向开始时间前扩展的请求返回 outside_scope。首次临时调用端未显式指定 stdin UTF-8，而主机 stdin 实为代码页 936，导致部分中文乱码/解析失败；显式严格 UTF-8 后真实查询通过，不能把先前“通知”空结果解读为归档里没有相关文字。未将测试原文写入运维报告，验证回执位于 `Data\State\ai-query-verification.json`。

仅 `qq_academic_archive` 的八工具默认审批从 prompt 改为 approve，配置变更前完整副本已在 D 盘核验，逐文本反向比较确认其他设置不变。中断恢复后，八工具已实际出现在本对话工具目录；客户端已停止时直接调用 get-active-scope 返回 read_service_unavailable，没有绕过 GUI 或授权门槛。此时 App/QQ/NapCat 均为零，不推测退出原因。

重启更新前，在无写入进程并保留禁止写入的源句柄时，完整复制三文件至 `D:\QQ-AI-Assistant\Backups\Managed\before-default-auth-20261016-2354`。原件保留、逐字节 SHA256 相同：messages.db 45056 字节 `E7FC7D33A3407FD0641AF42566060929956BF7D3241ADD820400818D10FD723F`；WAL 3720392 字节 `3CFA9DFF28707AF642072C4AB6DB737EBCE655B69695C782A48465E18CCAA428`；SHM 32768 字节 `301348C18FFA1A6C4ADA152BD4C2AF2473E40045F74B1AFC7D19D847B85043EB`。这是受保护的一致文件副本，尚非跨 Windows/用户恢复验收。

整目录更新在 Move-Item current 时被正在运行的 Codex MCP 工作目录占用而拒绝，原 current 未改。逐项比较确认新 Release 仅 App.dll（271872→276992）与 App.pdb（48936→50392）不同，其余正式载荷 byte-identical。改用独立 App-only 事务更新：不搬 current、不替换或结束 MCP，完整旧载荷先复制备份，再逐个原子替换两文件与清单，失败逆序回滚并读回。电脑窗口控制的 native pipe 在新会话及重置重试后均不可用，不使用自制 UI helper 绕过；普通启动和用户本人手机确认仍可继续。

App-only 更新于 2026-10-16T16:03:28.7648188Z 完成，manifest SHA256 `6E625382E71DED86D0526E143DD834B9E3A37B0DADB9F162EC03DCAA297D3FFF`，旧全量载荷及清单保留 `D:\QQ-AI-Assistant\App\LiveBackups\app-overlay-20261016-160323-7a260b16e9a8441ca5187d1d80ac108e\previous`。主控独立核对两文件与测试过的新 build hash 相同，快捷方式仍为 current App.exe / --live；新 App.dll SHA256 `10B094EED647D880C05A55D0CA0907FB0156B7BC5E5488FF661B109260F06235`。普通用户于 16:04:08Z 启动新客户端 PID 5140。无目录移动、无 MCP 文件替换或进程停止、无归档修改。事务纯测试最终为 38 case / 74 assertions 全过，包括 manifest 条目非别名和已替换后抛错的恢复。

可选的本地 STDIO 调用脚本 `eng\Invoke-ArchiveMcp.ps1` 只提供同一八工具的受限转发，固定 D 运行时与 GUI 管道，不拥有数据库/QQ 凭据/授权能力。修复 Windows PowerShell 5.1 的 ProcessStartInfo 没有 StandardInputEncoding 属性的问题，保留 BaseStream 显式 UTF-8(no BOM)；53 项纯测试及真实 tools-list 元数据调用通过。正式使用优先使用当前已加载的 MCP 工具；该脚本不是绕过 GUI 或范围的后门。
