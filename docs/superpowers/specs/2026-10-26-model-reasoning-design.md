# 可选思考深度

用户已确认增加切换并记住选择，沿用订阅低、千问关闭的默认值，并已关闭助手同意更新。

- 模型旁增加紧凑深度框，设置页给出预算说明；仅列经过核实的模型档位。无能力资料的模型保留原有低档默认值。
- 选择按入口和模型分别保存到 D 盘非敏感设置文件，保留原文授权、收件、问答历史和每题一百万 token 预算。
- 发送时捕获档位，所有原文批次、合并与最终回答使用同一值，生成期间禁用修改。
- 订阅发送 reasoning_effort；千问关闭时保留原有请求格式，开启时发送 enable_thinking 与 reasoning_effort，使用 max_completion_tokens 共同限制思考和回答，不发送 thinking_budget，不保留思考过程。
- 测试范围：能力边界、请求保存与转发、两个入口的实际请求体、流式一致性、分段汇总、重启恢复、非法或不支持档位、预算上限。测试不调用真实完成接口。

实施顺序：请求契约与模型规则 → 分段转发 → 界面和本地保存 → 回归测试 → 备份安装及实际界面检查。

核对来源（2026-10-26）：
- https://developers.openai.com/api/docs/models/gpt-6.1-sol
- https://developers.openai.com/api/docs/models/gpt-6-astra
- https://developers.openai.com/api/docs/models/gpt-6-sol
- https://developers.openai.com/api/docs/models/gpt-6-luna
- https://developers.openai.com/api/docs/models/gpt-5.6-sol
- https://help.aliyun.com/en/model-studio/qwen-api-via-openai-chat-completions
