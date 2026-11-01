# 2026-10-24 真实重试与诊断追加恢复

## 第一轮真实结果

本人打开 `release-20261024-072651-ad7c418502f74b0fa76f835d6ed09ede` 后，静默恢复未就绪；打开本人登录入口后，QQ 就绪并实际开始历史补查。观察到进度从 0/72、341 条推进到 25/72、1422 条；结束仍有 21 个未完成会话，列出的包括 2026南苏大合集迎新民间群、工业文明的社会问题（悦读平台）、英语读写三人小组、线性代数-技术科学2026、aqd、Y..。不把先前候选 ApiRejected 修复当作全部来源问题已解决。

闭集日志确认发生一次 Group / InitialPage / ApiReturnCode=200 的旧游标恢复；此条是 HistoryCursorRecovery，不是最终失败。进入后工作台收件健康，开屏缺口没有再作为同一大横幅重复；设置竖排标签实际完整显示，已完成回答也仍可恢复。

## 诊断停更原因边界

日志在 17:53:46 后停更；设置显示本次丢弃 649 条诊断事件。调查时 root 曾用 File.ReadLines 在解析期间持有默认 FileShare.Read 的读句柄，可能与追加打开冲突。独立合成小文件复现该读法使实际参数的追加打开返回 Windows sharing violation 32；共享 ReadWrite|Delete 的读法则追加成功。合成文件精确清理后回查 0 个。只能确认机制与可能性，不能仅凭停更时间断言此轮实际异常必然就是 IO32。

生产链：追加打开 IOException 被诊断独立 StorageWriteGate 锁为只读；外层仅累加 dropped，之后即使占用消失也不再写。消息归档使用另一个写入门，此问题未被当作归档写入失败。

## 最小修正

LocalDiagnosticLog.TryOpenAppend 仅在日志追加打开时，把精确 HRESULT 0x80070020 / 0x80070021 转为丢弃本批，后续批可再试；不捕获实际 Write/Flush、路径、ACL、容量或其他 IO 错误，不修改归档门。查看日志一律使用允许 ReadWrite|Delete 的 FileStream。轮转/过期删除的共享冲突保护未扩展，本次也没有跨日或达轮转大小；不宣称已处理所有日志文件占用情形。

ConversationHistoryBackfill 的失败提示加入闭集字段与原因的中文标签，例如“发送时间：超出可用范围”；不拼接任何上游异常文本、字段值、账号或 URL。这样当前页和同步详情即可显示具体原因，同时保留重试入口。

## 合成验证

Release 编译零警告零错误，官方完整回归 **1476 通过、0 失败、0 跳过**：App 821、Windows 312、Gateway 148、SourceProbe 72、MCP 60、Core 32、Search 16、Import 15。新增 6 项临时共享与其他 IO 仍锁只读的边界测试，以及 3 项可读错误标签不回显敏感异常的测试。源码路径策略通过。完整输出：

- `D:\QQ-AI-Assistant\Temp\build-history-diagnostic-resilience-20261024.log`
- `D:\QQ-AI-Assistant\Temp\test-history-diagnostic-resilience-20261024.log`
- `D:\QQ-AI-Assistant\Temp\install-diagnostic-resilience-20261024.log`

## 保护与安装

主窗无未发送输入或生成任务，真实补查结束后经标题栏正常关闭；没有强制结束进程。数据库无 WAL/SHM，独占只读备份到 `D:\QQ-AI-Assistant\Backups\Managed\before-diagnostic-resilience-20261024-072ff79cc423442cbde3ea5dc350ed3a\messages.db`，244,604,928 bytes，源/备份 SHA256 同为 `0FDDCEBCB1E6D7EF63C6A3656B2760385FE8572BA62B00B414DA3278AF14A764`。

新发布 `D:\QQ-AI-Assistant\App\release-20261024-100605-f90ad0761835488ea9529ebcf7a2cf58`，43 文件，30,378,305 bytes；清单 SHA256 `6B177547AF238430BF24FFCC10DFB9C5075555BC493CAD60D6399C95D2B006F1`，2026-10-24 18:06:14（+08）安装。桌面目标、工作目录和 `--live` 独立读回一致；旧发布与旧快捷方式保留。说明副本 SHA256 `47BB9F73749FF5845195F18A2046F7ADD3BD509F79DDD04A655B4B45EF29E891`，旧说明保存在同一备份目录。

这次通过支持的 `sky.launch_app({ app: 'process:<exact exe path>' })` 启动成功，已独立读回新 PID 24284 和新发布路径，未再次请求本人手动打开。后续真实来源诊断继续进行，尚不能报告 21 个会话全部恢复。

## 第二轮真实字段证据

新发布此次自动恢复成功，18:08:41 记录一次旧锚点恢复；18:09:34 首次真实 SourceInvalidMessage 为 **Group / InitialPage / ElementConstruction / Text / UnsupportedControl**。整轮结束的 21 次终止分布：2 Group 的正文控制符校验；14 CursorRepeated（6 Group、8 Private）；5 Private / InitialPage 的业务返回码 200。此计数是本轮各会话请求终止，不把较早旧游标恢复条目算入最终失败。日志持续增长到 18:13:15、626424 bytes，未再出现上一轮 17:53 后停止的现象；读取均共享 ReadWrite|Delete，先快照后解析。

控制符说明了两个群为什么重复卡在同一批，不能泛化解释全部 21 个会话。已向本人提出无损转义方案并等待批准：可逆保留原字符、查阅使用可读标记、不覆盖旧归档、继续后续页。暂未实施控制符兼容，未放宽校验或跳过任何条目。

另外固定来源审查确认 retcode 200 丢失原始 native result/errMsg；仅剩 anchor 无 isEnd/hasMore，甚至成功 messages=[] 也可能来自解析过滤，不能靠这些结果改成绿色或声称完整。后续需进一步只读核对翻页方向与来源行为；本轮没有把任何未完成记录改为完成。

已选择“进入并继续收件”，恢复工作台；主窗新句柄 1707944，进程仍为新发布 PID 24284。电脑控制 list_windows 曾连续两次超时，按文档重置 JS 并重新 Initialize 后恢复。日志仍在 18:19:13 更新（660534 bytes），验证本轮未永久停止记录。
