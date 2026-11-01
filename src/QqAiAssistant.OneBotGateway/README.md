# 本地只读 OneBot 网关

此项目仅通过 HTTP 调用九个固定只读动作：`get_login_info`、`get_group_list`、`get_friend_list`、`get_recent_contact`、`get_group_msg_history`、`get_friend_msg_history`、`get_forward_msg`、`get_group_root_files`、`get_group_file_url`。正向 WebSocket 只接收事件，归档前按已核实账号和当前会话目录过滤（安全上限 10000 个会话，不再限制三个群）。项目没有公开 action 字符串入口、发送消息、标记已读或管理群聊方法。

连接只接受 `127.0.0.1` 或 `::1` 数字地址，HTTP 根路径和 WebSocket `/event`（或 `/`）路径；禁止用户信息、查询参数、代理与重定向。访问令牌仅保存在实例内并通过 Authorization 头发送。错误信息不会附带服务端正文、请求 URL 或令牌。

历史请求明确指定逆序，每页最多 100 条。`GetConversationHistoryPageAsync` 返回单页和下一游标，由宿主逐页落库、保存检查点；没有累计 1000 条上限。旧群级一次性读取接口仍限每轮最多 50 页（默认 50 条、20 页）。游标为最早消息的 `message_id`，按照固定 NapCat 版本的 `message_seq` 处理逻辑使用短消息 ID。宿主必须对游标停滞、空页和取消停止，不能无限重读同一页。到达指定起始时间也不代表离线历史完整。

私聊使用账号隔离键 `qqdm:{账号}:{对方QQ}`，不会与同号群冲突；群的旧规范消息 ID 保持不变。私聊历史的请求对方是会话身份，不能把自己发出的历史误归到自己的好友会话。实时事件必须含匹配账号的 `self_id`；收到私聊按 `user_id` 选择对方，`message_sent` 按 `target_id` 选择对方，缺目标不猜测。非目录会话暂不接收，由宿主刷新目录后重启只读事件订阅。

消息规范化保留文本空白、回复引用、文件标识、图片/链接元数据和合并转发指针；不自动下载附件或递归展开转发。转发节点不生成群原生消息身份，避免与真实群消息错误合并。JSON/XML 等暂未支持的段以有警告的占位元素保留，原始载荷只留下 SHA-256，不记录原始 JSON。

## 客户端采集编排

`OneBotCollectionCoordinator` 接收已构建的 `IReadOnlyOneBotClient`、由客户端实现的 `IOneBotArchiveSink`，以及可选状态回调。客户端自行获取登录状态和群列表并保管连接生命周期；网关不接触资料库加密密钥。状态回调在工作线程执行，客户端需要自行切回界面线程。

- `BackfillAsync(groups, start, end, token)` 捕获限定数量的群，按群串行、按页写入。仅写入 `[start,end)` 内的消息，已经提交的页面不因下一页失败而丢失；取消也不回滚之前的页。每群返回真实页数、已提交观察数、QQ 返回的最早/最晚时间、游标和停止原因。重放观察也提交，由资料库保存来源并检查内容冲突；`MessagesStored` 不是新增规范消息数。达到起始时间不等于完整；返回边界也不能证明中间没有缺口。
- `RunRealtimeAsync(groups, token)` 捕获限定数量的群，仅将有效原生实时事件提交到 sink。断线、空流或网关异常最多重连四次（总计五次连接），指数退避上限 30 秒，之后标记失败并停止，等待用户重新连接。计数不因收到一条消息就重置，避免无穷连接风暴。尚未观察到所选群消息时只显示连接或等待，不能把它误报为已证实在线或完整。
- 同一编排器最多运行一个实时任务和一个历史任务，两者可并行。切换白名单或模式时，客户端必须取消并等待旧实时任务结束，再以新的群快照启动；旧任务的取消令牌在写入前复核。
- 每页最多 100 条、最多 50 页；默认 50 条/20 页。跨群、错误来源、非原生身份和时间元数据不一致都会在写入前拒绝。资料库/状态回调失败会立即安全停止，不被当成可重试网络错误。异常只保留本地固定说明，绝不输出上游正文或原异常的内层信息。

这层不自动展开转发、不下载附件，也不执行 QQ 写操作。加密/空间阈值由 sink 的宿主负责，故无 Platform 项目依赖。

## 实现依据

2026-10-12 查阅项目维护者的当前源码与协议文档。测试载荷使用以下公开协议形状，并采用虚构群号、人物、文字与文件标识；没有真实 QQ 数据。

- [NapCat 群历史动作源码](https://github.com/NapNeko/NapCatQQ/blob/main/packages/napcat-onebot/action/go-cqhttp/GetGroupMsgHistory.ts)
- [NapCat 4.18.38 好友历史动作源码](https://github.com/NapNeko/NapCatQQ/blob/v4.18.38/packages/napcat-onebot/action/go-cqhttp/GetFriendMsgHistory.ts)
- [NapCat 4.18.38 好友目录动作源码](https://github.com/NapNeko/NapCatQQ/blob/v4.18.38/packages/napcat-onebot/action/user/GetFriendList.ts)
- [NapCat 4.18.38 最近会话动作源码](https://github.com/NapNeko/NapCatQQ/blob/v4.18.38/packages/napcat-onebot/action/user/GetRecentContact.ts)
- [NapCat 合并转发动作源码](https://github.com/NapNeko/NapCatQQ/blob/main/packages/napcat-onebot/action/go-cqhttp/GetForwardMsg.ts)
- [NapCat 根文件列表源码](https://github.com/NapNeko/NapCatQQ/blob/main/packages/napcat-onebot/action/go-cqhttp/GetGroupRootFiles.ts)
- [NapCat 文件 URL 动作源码](https://github.com/NapNeko/NapCatQQ/blob/main/packages/napcat-onebot/action/file/GetGroupFileUrl.ts)
- [NapCat 群文件 DTO 构造源码](https://github.com/NapNeko/NapCatQQ/blob/main/packages/napcat-onebot/helper/data.ts)
- [OneBot 11 正向 WebSocket 协议](https://github.com/botuniverse/onebot-11/blob/master/communication/ws.md)
- [OneBot 11 消息段协议](https://github.com/botuniverse/onebot-11/blob/master/message/segment.md)
- [OneBot 11 群消息事件](https://github.com/botuniverse/onebot-11/blob/master/event/message.md)
