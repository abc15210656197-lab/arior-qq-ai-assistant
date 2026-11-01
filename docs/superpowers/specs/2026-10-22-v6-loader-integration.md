# v6 原版开屏接入（用户已指定，不重新设计）

- 唯一来源：桌面 nju-landmark-lines-v6-flow.zip，忽略 v4 与此前版本。
- 先读包内 HANDOFF-CODEX.md 与 README 的开屏 API。直接调用原版 createLoader，不改模块、SVG path/渐变，不写动画内部覆盖 CSS。
- 用户最后指定顺序：北大楼 → 南大星 → 杜厦图书馆 → 苏州校区。通过传入 svgs 的顺序实现，startIndex=0。
- 保留已批准的主窗尺寸、紫底、金色细线。整个容器铺满；背景与状态文字只位于加载器外层。
- WPF 通过已有 Edge WebView2 内核运行本地 ES 模块；仅本地白名单资源，不接触消息、密钥或 QQ；缓存指定 D 盘。
- 应用就绪：await loader.stop()，再 destroy 与移除容器，等当前建筑一轮完全离场；故障/取消立即 destroy。
- 删除自写 StartupFlowElement/Timeline/FanAnchors/LandmarkLineAsset 及相应仅验证旧实现的测试，先将源文件备份到 D 盘，旧发布目录仍可恢复。
- 主流程不在开屏下偷偷启动两个工作台；同一窗口位置平滑交接，取消与关闭期间不得迟到打开主窗。
- 验收：原版文件 hash 一致、北大楼首位、stop 等本轮/临时节点清零/没有脚本报错、原生窗口显示；保留 D 盘路径与完整回归门槛。

此前闪退、补查冲突与认证错误分别排查，不把动画成功当成这些问题均已修复。
