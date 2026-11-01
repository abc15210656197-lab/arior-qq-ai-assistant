# 2026-10-24 重复历史页读取修复

用户要求修复总是同几个会话报错，已批准候选翻页位置局部容错和无正文的字段诊断。设计独立提交 `6bcfb0a`。本记录分开列出本地合成验证与真实来源验证，不将未核对的区段标为完整。

## 可复现缺陷及边界

`ChooseOlderCursorAsync` 在有效原页的最早时间包含当前锚点时，最多试三个页内候选。此前任意候选 `ApiRejected` 立即终止，原页也无法返回给持久化层。合成原页 `10,2,3,90`，候选 2 返回业务失败、候选 3 可返回更早消息时，以前必然卡住。现只对候选的 `ApiRejected` 继续余下受限候选；成功则返回有效原页及经回复证明可前进的锚点。全失败则返回原页和重复锚点，由补查先保存原页，再标未完成。

主请求的业务失败、候选身份不符、格式不符、HTTP/传输错误及取消继续上抛。没有盲目改变 reverse_order、使用 real_seq 排序、放宽时间/身份/消息长度或跳过消息。

本机固定 NapCat 4.18.38 `bundle/napcat.mjs:76540-76549,76689-76699`：message_seq 经短 ID 的进程内映射回 native msgId；无消息和其他 handler 异常均可能被包装为业务失败。因此返回码 200 不等于 HTTP 200，也不能单凭它判断权限拒绝或历史已经结束。

## 闭集诊断

共享契约 `SourceValidationDiagnostics.cs` 仅有读取阶段、校验阶段、字段、原因枚举；异常逐层附加这些信息，保留原错误分类及状态码。归一化明确定位时间、缺字段、元素数量、正文/属性长度、控制字符、链接协议等。消息内容不进入诊断。

`DiagnosticEvents` 只透传闭集元数据，`LocalDiagnosticLog` 限定来源细节只能用于历史来源操作，并拒绝未知枚举。无新增 string、异常、URL、账号、群名、ID、哈希或任意字段值。现有日志开关、大小限制、后台有界写入和不自动上传规则不变。

独立只读代码审查确认取消/身份/格式拒绝及不转绿的边界；指出的字段归因和旧失败分类问题已修正。没有接受 NapCat 在时间无效时使用 Date.now() 的历史时间后备，没有加入尚无真实字段证据的猜测性兼容。

## 更新保护

助手关闭、无数据库 WAL/SHM 时独占只读复制加密库：
`D:\QQ-AI-Assistant\Backups\Managed\before-history-recovery-20261024-969b4fb18ce14ee6adc5e9bd56faa0ab\messages.db`。
240,062,464 bytes，源与备份 SHA256 `48D904663BD99402FD23E67CEFC2D24988AAFE1E645DF03C86DBB98D0E631525`。未导出原文或删除旧库/旧发布/认证资料。

## 目前验证边界

初次及最终源码 Release 构建均成功、零警告零错误。官方完整回归 1467 项通过，零失败零跳过：App 818、Windows 306、Gateway 148、SourceProbe 72、MCP 60、Core 32、Search 16、Import 15。源码路径策略通过。日志为 `D:\QQ-AI-Assistant\Temp\build-history-recovery-final-20261024.log` 和 `test-history-recovery-final-20261024.log`。

新增 44 项回归：Gateway 42（候选业务拒绝后成功/全失败、主请求拒绝、候选格式/HTTP/传输拒绝与阶段、取消、群/私聊的明确校验字段及原因、诊断枚举）；App 1（闭集映射不记录异常文本）；Windows 1（诊断元数据合法性和来源操作约束）。实际来源字段诊断及重试尚未执行，不能据代码和合成用例声称所有反复失败的群已恢复。

源码范围：Contracts/Sources/SourceValidationDiagnostics.cs；OneBotGateway 的 OneBotModels.cs、OneBotMessageNormalizer.cs、LoopbackOneBotClient.cs；App/Services/DiagnosticEvents.cs；Platform.Windows/Storage/LocalDiagnosticLog.cs；对应 Gateway/App/Windows 测试及使用说明。此前下层联动定位与安静进入的 UI 修复保留。

## 版本化安装及读回

新发布 `D:\QQ-AI-Assistant\App\release-20261024-072651-ad7c418502f74b0fa76f835d6ed09ede`，43 文件、30,377,457 bytes；清单 SHA256 `4D473E0732B9BD2E92BD9D4861D0EEC8E61DF822CED31D17871CE08A062FDC77`，安装于 2026-10-24 15:26:56（+08）。版本安装器逐文件校验通过；独立读回桌面入口目标与工作目录均为新发布，参数 `--live`。旧发布和旧快捷方式均保留；安装未结束任何进程。

最新使用说明源与安装副本 SHA256 同为 `921E832BB5F85CDCBF82F0350223E4A440AED9AD5EA08DF7C5ED0EB0219D13F1`，旧说明备份与上述库备份在同一文件夹。安装后可用 31,682,838,528 bytes。完整安装输出：`D:\QQ-AI-Assistant\Temp\install-history-recovery-20261024.log`。

## 真实来源验证状态

电脑控制按支持的 launch_app 连续两次报 `accessibility window-opened handler did not become ready`；第一次后窗口清单为空且无助手进程，未通过其他工具绕过启动。已请本人打开桌面新入口。此错误属于电脑控制启动失败，不是 QQ 历史读取结果；新诊断尚未在真实失败页运行，不能据合成 1467 项通过报告全部群恢复。

本人之后打开了新发布，PID 30260；17:47 的 Startup Started 记录包含新的闭集诊断字段，确认运行了修复版。17:48 后出现助手启动的 QQ 内核，但静默恢复未就绪，开屏给出本人登录入口。已通过该入口打开二维码窗，等待本人扫码确认；没有代填或代确认认证。只读 `--login-phase` 的 PanelDisabled 仅表示状态面板关闭，不能据其默认布尔值认定 QQ 真实离线；`--live-status` 在此阶段返回本机认证 API 不可达。尚无本轮 HistorySourceRead 记录。

另只读发现登录准备有重复全目录扫描：NapCatLoginSession.CreateAsync 的 ValidateReadOnlyManagedPath 与 Run 均扫全树，连接时 CreateApprovedClient 再扫一次；这些同步扫描不响应已启动 Task.Run 的取消。两分钟预算是协作取消，不是强制返回，故恢复文案可能停留超过两分钟。此发现与来源页失败分开，暂不在真实诊断中途修改存储核验或登录规则。
