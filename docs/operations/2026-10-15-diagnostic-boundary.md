# QQ AI 学业助手：2026-10-15 诊断兼容性收尾

## 当前授权和状态

继续原项目与昨天指定的单群、固定测试时间段；“继续”不把截止时刻延长为今天，不扩大到全群、持续收录或 AI 分享。用户已批准的 Windows 缓存/安全元数据例外及 QQ 设置截图证据沿用 `2026-10-14-continuation.md`，不扩大到新发现的 QQ/第三方路径。

18:02 左右只读回查：路径验收文件不存在，QQ/NapCat 进程数为零，WebUI 配置禁用，应用资料库仍 45056 字节，D 盘约 38.44 GiB 空闲。空间变化不归因于本轮操作；没有清理、启动 QQ、扫码、归档或 AI 授权。

## 诊断补丁的实际验证

已接上固定 TraceEvent 3.2.8 的六类现成 typed FileIO 回调：72/74/76/77 只记录目标树数值计数，不保存目录/查询/通知/状态载荷；73 Flush、75 FSControl 保守作为潜在变更尝试，并在引用 pass 收集 FileKey。OperationEnd 不作为成功写入证据；79/84/86 继续未知。未加入原始字节解析或重用 Modern Provider 编号，也没有生成验收标记。

主流程重建 Debug 和 Release，均零警告、零错误；每个配置分别通过 328 项测试，失败零、跳过零。各项目数量为 Core 32、Search 16、Sources.Import 15、App 36、OneBotGateway 63、Mcp 56、SourceProbe 63、Platform.Windows 47。源码路径策略通过，所有新构建、测试与临时收据继续在 D 盘，收据在 finally 移除。新增十项合成测试不等于真实数据验收。

## 两份既有 ETL 的新回放

只读回放同一启动与登录后记录，未启动新记录、未接触这些事件提及的实际文件内容。两份 ETL 长度和修改时间未变。

| 项目 | 启动 2dd… | 登录后 522… |
| --- | ---: | ---: |
| 完成遍数 | 3/3 | 3/3 |
| 根 / 树进程实例 | 1 / 6 | 1 / 5，起始 rundown |
| FSControl / Flush | 267 / 0 | 10 / 0 |
| 目录枚举 / QueryInfo | 2554 / 5596 | 29 / 30 |
| OperationEnd / DirNotify | 33478 / 2 | 214 / 0 |
| 路径已映射潜在变更 | 864 | 34 |
| 其中 D / 非 D | 624 / 240 | 34 / 0 |
| 名称未解析 | 16 | 2 |
| 未处理目标树事件 | 810 | 0 |
| 全系统补充事件未归属 | 4780 | 148 |

丢事件、引用/进程/卷/输出上限、名称/线程淘汰、元数据转换失败和未知种类溢出均为零；这不代表所有事件成功归属或已完成路径验收。启动已识别的潜在变更总尝试为 880（旧 613 加 FSControl 267），其中 16 未能解析路径。登录后总尝试为 36（旧 26 加 FSControl 10），其中 2 未解析，不能把已映射的 34 当完整结果。

启动未处理目标树 opcode 为 79:7、84:787、86:16；80/83 在目标树为零。全系统未知事件启动 17636、登录后 1743。原始共同 ProviderGuid 全零、TaskGuid 仍为 Classic FileIo Guid、EventId 0，不推断新 opcode 的查询/写入含义。

启动非 D 路径从旧 23 条增为 38 条。新增 15 条合计 95 次，全部仅有 FSControl：qimei Configv2.ini/Global.db、WeType session_v2_update.ipc、AMD 两类缓存、QQ `Roaming\QQ\Local State` 和 `Documents\Tencent\QQ\UserDataInfo.ini`、两个 apppatch 系统 SDB 本体，以及 Conhost.exe/directml.dll/MSVCP140.dll/VCRUNTIME140_1.dll 本体。另有原清单的 D3DSCache 两文件及 qimei 精确位置增加 3 次 FSControl，总计新非 D 尝试 98。系统文件本体与此前批准的 WofCompressedData ADS 不等同。没有读取这些实际文件，不把 FSControl 当成功写入，也不把新增位置自动纳入旧批准。

## 后续停点

现有离线诊断已缩小缺口，但仍不能解决未解析名称、部分 Classic schema 以及启动到首次登录成功之间的记录空档。QQ 设置与祖先目录链已证实展示的两个位置在 D，不因这些诊断局限反复要求用户同一张截图。

建议改用微软官方 Process Monitor 做有明确时间/空间上限的专门文件操作诊断，而非继续扩展自写 ETW 解码器或放行未知。它不属于此前“仅 Windows 自带诊断”的具体授权，需先获用户同意其管理员权限、诊断驱动和工具系统设置；程序、配置和记录计划放 D，首次条款/提权提示交用户确认。当前没有下载、执行、接受条款、加载驱动或修改系统设置。

只读 inventory：PATH 未找到 Procmon 三种可执行文件，没有运行中的 Procmon 进程，也没有名称 PROCMON* 的已登记驱动；不将这些检查解释为全盘证明未安装。

获准后的具体配置须先核对官方签名/帮助及可用过滤、文件上限能力；不能先启动无限制全系统采集。仅以 QQ 受控进程树文件操作元数据核验路径/结果，不采集聊天正文、不绕过登录验证、不自动终止用户普通 QQ。未知位置继续不放行，验收标记保持不存在。

官方工具说明：<https://learn.microsoft.com/en-us/sysinternals/downloads/procmon>。
