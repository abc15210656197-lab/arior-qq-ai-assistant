# 思考深度与模型目录更新验证

完成：模型旁与模型设置页可选深度，按入口及模型分别保存。默认订阅 low，千问 none。每题捕获档位，原文批次、摘要合并、流式与最终请求沿用同一值；生成中禁止改档。Qwen 开启时使用合并思考和回答的 max_completion_tokens 上限、preserve_thinking=false，流式仅丢弃思考字段并保留既有字节及协议检查；不展示或写入思考内容。原有一百万总预算及单次 8192 上限未提高。

Release 编译零警告、零错误；App 全量 1119/1119 通过；源路径检查通过。测试涵盖错误档位、请求体、流式不泄露思考、所有分段转发、发送时捕获与忙碌锁定、保存恢复和模型目录竞态。未发送真实完成请求。

安装：D:\QQ-AI-Assistant\App\release-20261026-062932-92a0d240479645f3b643696e437cacde

43 个文件；30616781 字节。清单 SHA256：179AE23253245E3C95AD1308BBAF9CA27F1117B1A69BF9491E9C4298898BA281。已独立核对编译 DLL、安装清单与桌面快捷方式 --live。

升级前归档备份：D:\QQ-AI-Assistant\Backups\Managed\before-reasoning-20261026-426bb36a8cd443498ec6da33584c2dcb。数据库 663072768 字节，SHA256：81C4D3B9F5D5005AE6641B380649A82B6EB6DF478FC380462434BF3DAC0FFDC8。

实际窗口验证：切到 Codex 订阅后自动显示 gpt-6.1-sol 与低档，未手动刷新；千问菜单显示关闭、低、中、超高。临时选择低档后，D 盘设置读回 qwen|qwen3.8-max=low；切换入口回来仍显示低，随后恢复为 none 并读回确认。最终千问默认关闭，订阅默认低，autoReceive=true。

当前主窗口已打开，既有回答、分组与数量保留。QQ 自动恢复仍未就绪，选择已有归档离线进入以检查界面，尚未恢复收件；未修改登录流程或收件开关。功能验收不能视为 QQ 登录或真实模型完成成功。

日志：D:\QQ-AI-Assistant\Temp\build-model-reasoning-20261026.log、test-model-reasoning-full-20261026.log、installed-reasoning-20261026.json、reasoning-backup-20261026.json。
