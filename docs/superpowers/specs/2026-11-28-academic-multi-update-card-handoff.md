# 学业卡片多次更新改版：交接（第 3–6 步）

日期：2026-11-28
交出：Claude Code（OrangePike）
设计依据：`2026-11-28-academic-multi-update-card-design.md`（规则 1–9、程序与模型分工、分层文字、迁移）；示意页 `docs/superpowers/mockups/2026-11-28-academic-multi-update-card.html`。

## 已完成

| 提交 | 内容 |
|---|---|
| 221d586 | 设计文档与示意页 |
| ece7d3e | 第 1 步：卡片标题只留事项名；详情常规字重、按实际宽度超过两行才出“展开全文”；按北京时间的状态行（`AcademicCardStatus`）；截止后左侧日期跟活动、提问改“报名已截止，你报上了吗？/报上了/没报”，活动结束后不再提问；场次按时段合并（`AcademicSessionOverview`），超过两场折叠 |
| c28bb56 | 第 2 步：更新记录改为时间线（`AcademicCardUpdateHistory.xaml`、`AcademicDrawer.Timeline.cs`、`AcademicVersionChanges.cs`）；版本比较得出改期/改地点/新增或取消场次/取消/补充；最新节点不重画卡片；无字段变化且无摘要的更新合并为“重复通知”；列表不再单列旧版本，更新过的卡片按最近更新排序；“看到第几版”：`AcademicItem.UpdatesSeenAtUtc`，关闭更新记录、点已读或回答参加时记录（`MarkUpdatesSeenAsync`），只给之后才处理的更新标“新”；旧卡片统一金色 |

用户在实现过程中确认过的细节：时间线最新在上；节点 = 当时改了什么 + 当时的整张卡片（同一个框）；“你上次看到这里”用金棕色，不用蓝色；旧卡片用金色，不用银灰；依据全部做弹出，不做下拉；下拉只给更新记录；重复通知合并一行；依据入口按每条信息一个。

## 剩余步骤

### 第 3 步：依据弹出、“⋯”菜单、查看整件事
- 去掉卡片左下角“依据”下拉（`ChecklistItemTemplate` 里的 `EvidenceExpander` 与 `AcademicCardExpandPill`）。改为每条信息后一个淡色出处编号（这件事的消息按发布时间编号，与时间线一致），点开弹出该消息的原话和“打开 QQ 原消息”；改过的信息同时写原值及出处。可复用 `AcademicCardUpdateHistory.xaml.cs` 里的 Popup 写法（`Original_OnClick`）。
- 信息到出处的对应：截止/时间 → `Value.ScheduleEvidence`；地点 → `LocationEvidence`；场次 → 各 `session.Evidence`；标题 → `SubjectEvidence`；其余 → `Value.Evidence`。版本对应用 `AcademicCardUpdates.VersionsFor`。
- 原“依据”抽屉里的“编辑、重新核对、删除事项”移到卡片右上角“⋯”弹出菜单；抽屉里的其余内容（ScheduleNotices、关联证据）挪到弹出或查看整件事页。
- 查看整件事（`AcademicEventThreadPage`）：顶部进度线标出“现在”在哪一步（报名开放 → 截止 → 公布 → 活动），下面是当前卡片（更新记录默认展开）、关联卡片、关联问题；不再把每个旧版本画成完整卡片（时间线里已有）。
- 测试 `AcademicDrawerThreadViewTests` 里关于页面旧版本 `HistoryEntries` 与 `EvidenceExpander` 的断言需随新设计改。

### 第 4 步：一字不差的转发由程序处理
- 整理前（`AcademicNoticeExtractor` 的批处理入口），把每条通知的文字与这件事已有来源消息的文字逐字比较。只忽略首尾空白与换行符写法；带图片或文件的，文件指纹也须相同，比不了就不算。
- 命中时不调用模型、不改任何字段：把新消息作为来源记到那张卡，写一条标记为“重复”的更新记录（需新增标记字段，时间线据此并入“重复通知”一行，并写明“与 ③ 一字不差”），并把这条消息记为已处理。
- 旧消息原样再转发也只记重复，卡片以后来的更改为准。
- 现在时间线的“重复通知”是按“字段无变化且无摘要”判断的；第 4 步加的显式标记应优先。

### 第 5 步：模型按情况模板分层写
- 整理提示词（`AcademicExtractionPrompt`）常驻情况模板（报名·多场次、讲座/单场、作业、考试、普通通知、后续更新），输出新增字段：`headline`（≤16 字）、`key_points`（≤3 条，每条 ≤24 字）、`key_dates`（标签、日期、原话）、更新时 `change`（≤24 字）。结构化输出 schema 同步。
- 程序验收：字数、条数；文字里出现的日期必须能在原文逐字找到；不合格回退显示详情原文。每次更新重写整套分层文字，不追加。
- 界面：有 `key_points` 时以“怎么参加”要点取代详情段；`key_dates` 进状态行（如“入选公布 11-27”）；`change` 作为时间线里纯文字补充的一句话。

### 第 6 步：已有卡片迁移
- 程序：为已有卡片的来源消息计算文字指纹（从本机归档读原文，读不到记为无法核对）；已有更新里与更早来源一字不差的改记为重复。
- 模型：后台为每张未结束的卡补写一次分层文字和各次更新的一句话；手动卡和用户改过的字段不覆盖；进度在学业页显示，失败可重试。

## 注意
- 所有工作树共用 `D:\QQ-AI-Assistant\Build\` 输出，不要并行构建；构建与测试按 AGENTS.md 用 PowerShell 7 + `eng\` 脚本。
- App 测试目前有 7 个在本改版之前就失败的用例（FrozenBackdrop、KeyboardFocus 的 Expander 样式数、AcademicExtractionRepair 文案、AcademicScheduleProjection 的四个 ActualWeekTemplate），与本改版无关。
- 可视核对：设 `QQAI_CARD_PREVIEW=1` 运行 `MultiUpdateRegistrationCardPreview`，会把合成卡片渲染到 `D:\Temp\qqdiag\captures\`（不读任何归档或用户数据）。
- 规则：一次更新字段未变但模型写了摘要，算“补充”并显示摘要，不算重复——有些新信息只在摘要里。
