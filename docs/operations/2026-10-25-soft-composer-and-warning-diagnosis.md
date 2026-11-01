# 输入区柔和过渡与提示诊断（2026-10-25）

## 外观修订

按用户截图反馈，仅修改 MainWindow.xaml：去掉 QuestionComposerEditor 的上下横边和圆角，保留两端渐淡的左右边界；ConversationScroll 底部叠加 36 DIP 从透明到白色的过渡，IsHitTestVisible=false，不接收滚轮或点击。过渡不覆盖时间轴和输入控件、不增加布局高度，不改动联动、拖动草稿、同步或模型逻辑。使用说明同步更新。

App Release 编译通过，0 警告、0 错误；18 项既有嵌入时间轴和输入区呈现测试通过，0 失败、0 跳过。路径策略检查通过。未为纯样式改动新增镜像测试。

- `D:\QQ-AI-Assistant\Temp\build-open-composer-20261025.log`
- `D:\QQ-AI-Assistant\Temp\test-soft-composer-20261025.log`

21:03 正常关闭旧窗口前确认提问框为空、没有生成中的回答。退出后无 App 进程或 DB WAL/SHM，独占复制并核对数据库 SHA256：

- 备份目录：`D:\QQ-AI-Assistant\Backups\Managed\before-soft-composer-20261025-3b8b4a3cba0840109425d17e47e5eb7f`
- 数据库 625,463,296 字节，SHA256 `451C57C6F4F773372042E90A19803CC3DB1CBFA616F1BB233487C595900CF444`
- 收据：`D:\QQ-AI-Assistant\Temp\soft-composer-backup-20261025.json`

21:04 安装：`D:\QQ-AI-Assistant\App\release-20261025-130401-2525514620da41e796c69654fcc36183`，43 文件、30,463,537 字节，清单 SHA256 `C0DDF01D1283EEE529DF7AF998AAE35582D9004620D299E35EA0A92BD6B8271B`。源/目标 DLL、桌面入口目标/工作目录/--live 独立读回一致。正式说明 SHA256 `AEB7AAD2A8A1913E2A362E8801746284CB2460A188C18D21985588E698D54C2F`。旧 release、快捷方式备份保留。

已启动此新 release，PID 29380，启动时间 21:04:28 +08。QQ 自动恢复成功，随后进入真实来源核对；开屏 01:57 时显示正在第 1/74 个会话、116 页、累计处理 10 条（含重复）。未点击跳过或暂停，也未在同步进行中再次重启。真实工作台的渐隐效果尚未验收，不能把编译及合成测试描述为实机拖动已经验证。

## 报错只读诊断

检查实际旧运行窗口和本机闭合日志，未查询消息正文或密钥，也未修改冲突/失败记录。

- 20:53 有五次私聊历史初始页请求失败，Failure=SourceApiRejected，ApiReturnCode=200，返回有效历史页之前即失败；这里 200 是来源业务错误码，不是 HTTP 成功结论。不能凭此判断没有历史，也不能仅凭现有日志确定上游的详细拒绝原因。
- 20:57 后续选区检查显示已完成来源翻页，当前顶部冲突提示对应自动选区预检；它不能据此算成新的一次历史请求失败。
- `LiveDesktopSession.Inbox.cs` 的 missing=0 分支仍会读取持久冲突警告；冲突按原消息时间落入选区进行查询，不按本轮发现时间过滤。`MainWindowViewModel.Sync.cs` 因此可能在换群/改时间后再次展示同一旧冲突；关闭浮窗只关闭当前显示，不会清除归档标记或记录冲突已读。
- 收件通道在检查时正常连接。保留旧原文、冲突不确定性与未完成区段，未将错误强行改成绿色。本轮仅诊断，没有宣称根治来源拒绝或改动冲突提醒行为。
