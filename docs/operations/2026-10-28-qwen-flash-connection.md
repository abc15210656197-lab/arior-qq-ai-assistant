# Qwen3.8-Flash 接入与本机验证

## 配置与原因

- 沿用既有受 Windows DPAPI 保护的“QQ学业助手”密钥，不创建、重置、删除或输出密钥。
- 既有北京业务空间 OpenAI 兼容端点继续使用；Max 默认模型、其它模型来源和两个时间轴不改动。
- 直连 Max 的合成请求原先成功；Flash 返回 HTTP 403 / `access_denied`，泛化安全诊断为 `Access denied by API-Key restrictions.`。更换官方公共端点同样被拒绝。
- 千问体验中心同账号的 Flash 合成问题返回 OK。新千问工作台只展示描述编辑；官方文档链接的旧百炼控制台可查看自定义模型白名单。
- 旧百炼控制台的“QQ学业助手”key 原本仅允许 Qwen3.8-Max。用户明确确认后只增加 Qwen3.8-Flash，保留自定义权限和原有 IP 白名单。提交后重新打开编辑窗，读回已选模型恰为 Max、Flash 两项。
- 同一密钥、同一既有业务空间端点的 Flash 合成请求随后 HTTP 200 / 模型名匹配 / `finish_reason=stop`。没有发送 QQ 消息、附件、账号、日志或问题历史。

## 客户端支持

- 千问模型目录支持 Max 与 Flash，拒绝其它未审核模型；刷新目录保留显式 Flash 选择。
- Flash 思考档位为关闭、低、中、超高；关闭时设置 `enable_thinking=false` 并省略 `reasoning_effort`，保留 `max_completion_tokens` 输出总上限。
- Flash 上下文容量为 1,000,000 token；它不是人为累计消费限额。
- 现有输入费用估算按 Flash 北京未命中输入 0.8 元/百万 token 单独计算。Max 原有价格不变。估算不含输出、也不假定缓存命中。
- Flash 列入原生图片输入的已审核模型列表；本次 API 连接合成测试没有上传真实群图片，不能据此声称真实视觉回答已验证。

## 回归与安装

- App 联合回归 1582 通过、0 失败、5 个按需原生引擎用例跳过；Gateway 280 通过；Platform 402 通过。后两项为文件/存储修复的前一轮全量验证。
- 新版本 `D:\QQ-AI-Assistant\App\release-20261028-121049-0c7e505ed51a4c55bb7cce022702b788`，54 文件、197682055 字节；独立逐文件长度/SHA256、清单、桌面快捷方式目标/参数/工作目录读回全部匹配。
- 清单 SHA256：`49743C373986E6FDF60DC426D3EEB21A3F1C4587A2D60D18B28F24815ACD4EB3`。
- 旧版在确认提问草稿为空且无生成任务后正常关闭，新版 PID 45724 已启动。Release 无参数启动按生产 live 模式运行；安装快捷方式仍显式带 `--live`，无演示数据。
- 重启后 QQ 自动登录未恢复，已打开本人扫码窗等待用户确认；真实群 PDF 的最终获取/解析验收仍待完成。

## 本机证据

- `D:\QQ-AI-Assistant\Temp\qwen-flash-after-permission-20261028.json`
- `D:\QQ-AI-Assistant\Temp\qwen-flash-permission-saved-20261028.png`
- `D:\QQ-AI-Assistant\Temp\flash-files-combined-20261028.log`
- `D:\QQ-AI-Assistant\Temp\install-flash-file-refresh-20261028.json`
- `D:\QQ-AI-Assistant\Temp\verify-flash-file-refresh-20261028.json`

## 官方依据

- https://help.aliyun.com/zh/model-studio/error-code （API key 模型白名单拒绝）
- https://help.aliyun.com/zh/model-studio/get-api-key/ （自定义权限与模型范围）
- https://help.aliyun.com/zh/model-studio/qwen3-8-flash （模型容量与北京价格）
- https://platform.qianwenai.com/docs/api-reference/chat/openai-chat （输出 token 字段）
