# 输入框与时间轴整合验证（2026-10-25）

按用户要求，上层粗选轴移到输入框上沿，下层精调轴及彩色状态移到下沿。拖动时编辑区用 Hidden 保留草稿和布局，在原位置展示图例、时间及说明；查看色段详情也使用同一区域。正常状态不在输入文字上绘制跨框连接线，拖动时保留原有两条原位线、灰色标记和第三条紫色预选线。

## 实现文件

- `src/QqAiAssistant.App/MainWindow.xaml`：184 DIP 固定区域，输入与定位说明切换，详情重试/收起；拖动时为下层浮动时间预留独立空间。
- `src/QqAiAssistant.App/MainWindow.xaml.cs`：现有 TimelineHost 创建 RangeTimeline 时启用嵌入布局。
- `src/QqAiAssistant.App/Presentation/RangeTimeline.cs`：嵌入时使用上下沿位置，只由轨道和滑块接收鼠标，中间编辑区可正常点击。独立布局默认尺寸保留。
- `tests/QqAiAssistant.App.Tests/Presentation/EmbeddedRangeTimelineTests.cs`、`TimelineComposerPresentationTests.cs`：布局、草稿、等比例联动、冻结色段、键盘和释放回归。
- `tests/QqAiAssistant.App.Tests/QqAiAssistant.App.Tests.csproj`：复制真实样式供合成 WPF 布局验证。
- `docs/live-user-guide.md`：补充整合后的操作说明。

未改动启动、QQ 连接、收件、补查、模型请求或预算逻辑。合成界面测试不读取真实账号和归档，不启动 QQ，不向模型发出问题。

## 验证与交付

Release 解决方案构建 0 警告、0 错误；应用测试 **979 通过、0 失败、0 跳过**，含本次 18 项新测试，原有联动、预算、问答和收件相关应用回归通过。路径策略检查通过。检查了 520/900/1240 DIP 下真实样式的编辑、模型、停止/同步/发送控件边界；拖动中不卸载时间轴，不重建 TextBox，草稿双向绑定保留。无全局 Application 或真实窗口参与合成测试。

- 构建：`D:\QQ-AI-Assistant\Temp\build-integrated-composer-final-20261025.log`
- 测试：`D:\QQ-AI-Assistant\Temp\test-integrated-composer-20261025.log`
- 合成渲染：`D:\QQ-AI-Assistant\Temp\timeline-composer-normal.png`、`timeline-composer-drag.png`。图中是合成草稿及单个测试色段，背景透明；实际主窗为白底。已目视检查输入区布局、灰色原位、三条连线、浮标独立带和帮助文字。

20:33 正常关闭旧助手前核对没有进行中的问答、提问框为空。退出后无 App 进程和数据库 WAL/SHM，独占复制数据库并验证源/备份 SHA256 一致。

- 备份：`D:\QQ-AI-Assistant\Backups\Managed\before-integrated-composer-20261025-b6a0bff3ee3d4034a35798d7db3b029e`
- 数据库 621,723,648 字节，SHA256 `6690713DB59A3D4696523D71D5D069A4EF8BE00441828C8735BAADF4421D1CDF`
- 收据：`D:\QQ-AI-Assistant\Temp\integrated-composer-backup-20261025.json`

20:34 安装至 `D:\QQ-AI-Assistant\App\release-20261025-123423-b21cad8972bd44b781e5e9af2c17d399`，43 文件，30,463,317 字节。清单 SHA256 `483DC703AC03B044648492977E576A609CCA182C63E18BCC3EF8147F1A38CF03`。独立读回源/安装 DLL 一致；桌面入口目标、工作目录、`--live` 一致，旧 release 和快捷方式恢复副本保留。安装收据 `D:\QQ-AI-Assistant\Temp\installed-integrated-composer-20261025.json`。

正式说明已同步至 `D:\QQ-AI-Assistant\App\正式客户端使用说明.md`，SHA256 `BAF09B4A94FEBDE382EF8294D3BBA43CE38713AD0E62444427742923D0520F17`。

20:38:55 +08 已实际启动新 release，PID 49108。QQ 自动恢复成功，进入真实新消息核对；20:42 左右界面显示已完成 3/74 个会话、正在第 4 个、222 页、累计处理 1,467 条（含重复）。没有点击跳过或暂停，保留正在进行的核对。

当前实机仍在开屏同步阶段，因此本轮已验证安装/启动/自动连接，以及合成界面中的完整拖动和草稿行为；尚未在真实工作台做鼠标拖动验收。未把正在进行的同步声称为已完成，未增加真实模型请求。
