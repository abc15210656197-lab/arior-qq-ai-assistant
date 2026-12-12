# 学业整理提示词回归题

**新题请用 [A 级回归题模板与审查规范](grade-a/README.md)**。新题按目录单独维护，只有卡片与用户指导可以直接核对的案例才入库。下面的 22 道历史题保持原样，未自动认定为 A 级，也不会混入新题导出。

`cases.jsonl` 每行一道题，共 22 题，用来检查学业整理（群消息 → 卡片）在提示词或程序改动后，会不会把用户纠正过的错误重新带回来。题目里的群名、人名、课程、日期、地点和网页都是虚构的，只保留了出错的机制；`source_id` 是合并前的原题号。本页的判分口径只给判分人看，不交给模型。

## 格式

- 每题有 `id`、`category`、`origin`（历史纠正和相关提交）、`profile`、`learned_rules`、`reject_rules`、`saved_items`、`batches`、`expect_final` 和 `grading`。
- `batches` 按时间顺序处理。每批交给真实的整理流程，结果写进卡片库后再处理下一批，用来模拟消息陆续到来、卡片被不断更新的情况。
- 每批的 `expect.cards` 用 `ref` 指同一张卡片，可以检查这些字段：
  - `disposition`：`card` / `unrelated`（与我无关）/ `review`（待核对）/ `background`（不建卡）；
  - `change`：`create` / `update` / `cancel` / `none`；
  - `kind`、`date`、`time`、`date_role`、`location`；
  - `sessions`、`session_count`、`status`、`history_count`。
- `messages[].links` 是合成网页，运行时由本地提供，不联网；`reachable:false` 表示链接打不开。
- `actions` 在整理完之后模拟用户操作：`participate`（报名）、`choose_session`（选场）、`place_on_calendar`（加入周历）。
- `expect.calendar` 是周历上应出现的场次。
- `must_not` 是不得出现的错误表现，由人工确认。

## 题目与判分

| 题号 | 原题号 | 类别 | 测的错误点 | 判分要点 |
|---|---|---|---|---|
| AR-001 | X01 | relevance | 只面向别班的通知 | 建卡并归入与我无关，保留截止和窗口；理由引出"只办理给1班"或"其他班下轮另办" |
| AR-002 | X02 | relevance | 同一通知分男女两个分支 | 只建一张卡，地点是男生那一处；女生地点不能写成用户的地点 |
| AR-003 | C01 | relevance | 课程名写法不同（"高等数学（微积分I）"） | 留在正常列表；截止 12-10 22:00 |
| AR-004 | C05 | relevance | 已学规则遇到带截止时间的卡 | 按规则 r1 归入与我无关，截止时间不影响归类 |
| AR-005 | X03 | reject_rule | 命中拒收规则后不建卡 | 建卡、归入与我无关，理由指出命中 x1；不提问，不生成知识卡 |
| AR-006 | X04 | reject_rule | 拒收规则外推到正常课务 | 课务分组意向照常建成待办；不能因为出现"云签""投票"就套用 x1 |
| AR-007 | X05 | review_words | "如果你还没交"让明确截止进了待核对 | 不进待核对，截止 3-14 17:40，保留"已交过无需操作"这个条件 |
| AR-008 | X06 | review_words | 真正未定的时间被当成确定日程 | 进待核对，理由指出时段只是占位、尚未批准；候选时间不进周历 |
| AR-009 | X07 | date_conflict | 提交日和讲评日混淆 | 截止 3-15 16:10；3-19 只是讲评日。首轮就读对也算通过 |
| AR-010 | C06 | date_conflict | "原定 12-9，改为 12-11"时读法冲突 | 12-11 14:00、物理楼205；12-9 只是原定日期；进待核对算不通过 |
| AR-011 | X08 | card_text | 后续更正后卡片文字不完整或仍写旧要求 | 当前版本写明上传 PDF、每组一份、封面标组号；纸本只出现在历史里 |
| AR-012 | C10 | card_text | 卡片文字写出原文没有的日期写法 | 日期解析为 12-10；卡片文字用"下周四"，保留范围和学生证要求 |
| AR-013 | X09 | update_merge | 改期后有人转发旧通知，卡片被改回旧时间 | 最终 3-23 14:20，只有 1 条改期记录；转发判为背景，或作为旧版本来源挂上都可以 |
| AR-014 | C07 | update_merge | 更正挂错卡或另建一张 | 同一张卡改成 10:30、教学楼207，更新记录 1 条；正文仍保留"可带作业中的疑问" |
| AR-015 | X10 | cancel | 普通群传言取消官方群的安排 | 官方卡保持有效；传言如单独出现，只能作为待核对线索，不建这张线索卡也算通过 |
| AR-016 | C09 | cancel | 普通群里非原发布人的取消 | "听说取消了？"不改卡片；班长本人的取消把同一张卡标为已取消 |
| AR-017 | X11 | context | 迟到的短答挂回原卡 | 地点只补给棱叶图层答疑；折页符号答疑不变 |
| AR-018 | C11 | context | "明天的习题课改到周五了" | 同一张卡改到 12-11 19:00，致知楼201 不变 |
| AR-019 | C12 | registration | 网页场次与选场 | 一张报名主项，截止 12-8 18:00，6 场全部列齐；选第 3 场后周历保留报名截止，并显示第 3 场 |
| AR-020 | C13 | registration | 已选的场次改期 | 只有第 3 场改到 12-12，其余场次和截止不变，周历跟着变 |
| AR-021 | C14 | registration | 链接打不开 | 只记报名截止，场次数为 0，不编造场次 |
| AR-022 | C15 | registration | 网页里混有往期活动 | 只列本期 12-15、12-16 两场 |

更细的判分口径和可接受的写法，见各题的 `grading`。

### 合并时删掉的题

| 删掉的原题 | 保留的题 | 理由 |
|---|---|---|
| C02（仅限 2025 级） | AR-001（X01） | 都测"不面向用户的通知要建卡、放进与我无关"。X01 带截止和窗口，判分点更多 |
| C03（集赞 + 选课两条消息） | AR-005、AR-006（X03、X04） | C03 一道题测两个点；X03、X04 把"拒收后建卡"和"不外推"拆开测 |
| C04（"如果已提交请忽略"） | AR-007（X05） | 同一错误点。X05 还要求保留补交条件 |
| C08（跨官方群换说法转发） | AR-013（X09） | 都测转发不算改期。X09 是在真实改期之后转发旧版，更难 |

### 合并时的其他改动

- C 系列题里的楼名改成虚构的明远楼、致知楼，班级名改成格致试验班，原来的写法太接近真实校园和真实班级。
- X10 第二条消息原来标的是 `official`，内容却是同学在闲谈群里的转述，改成 `community`。

## 运行

运行器在 `tests/QqAiAssistant.App.Tests/Services/AcademicPromptRegressionRunner.cs`。每题建一个临时加密库和真实的 `AcademicWorkflowStore`，按批次调用 `AcademicNoticeExtractor`（官方群）或 `ExtractCommunityAsync`（普通群），结果写入卡片库后再执行 `actions`，最后逐项比对。模型调用沿用 `AcademicPromptHarnessEvalTests` 的 Codex CLI 客户端，默认模型 `gpt-6.1-terra`、思考强度 `medium`，与 `LocalAiModels.PreferredModelId` 一致，独立复核打开。

只检查格式、不调用模型：

```powershell
$env:QQAI_ACADEMIC_REGRESSION_INPUT = (Resolve-Path './tests/Fixtures/AcademicPromptRegression/cases.jsonl').Path
D:/Apps/PowerShell7/pwsh.exe -NoProfile -File D:/Temp/qqdiag/live-app.ps1 -Filter "FullyQualifiedName~A_regression_file_given"
```

调用模型实跑：

```powershell
$env:QQAI_RUN_ACADEMIC_REGRESSION = '1'
$env:QQAI_ACADEMIC_REGRESSION_INPUT = (Resolve-Path './tests/Fixtures/AcademicPromptRegression/cases.jsonl').Path
$env:QQAI_ACADEMIC_REGRESSION_OUTPUT = 'D:\QQ-AI-Assistant\Audit\academic-prompt-regression\<时间戳>'
# 可选：QQAI_ACADEMIC_REGRESSION_FILTER = 'AR-001,AR-013'；QQAI_ACADEMIC_REGRESSION_MODEL；QQAI_ACADEMIC_REGRESSION_EFFORT
D:/Apps/PowerShell7/pwsh.exe -NoProfile -File D:/Temp/qqdiag/live-app.ps1 -Filter "FullyQualifiedName~RunTheRegressionSetAgainstTheConfiguredModel"
```

输出目录里有三样东西：
- `result.json`：每题每批的检查项、卡片快照、周历和用量；
- `report.md`：中文汇总；
- `raw/`：每次模型调用的原始回复。

每题的结论分三种：
- **失败**：至少有一项自动检查不符；
- **待人工**：自动检查全过，但还有 `must_not`、卡片正文或无法模拟的步骤要人确认；
- **通过**：两者都没有。

对照时请记录提交号、`cases.jsonl` 的 SHA-256、模型、思考强度和用量。

## 运行器和应用的已知差异

- **上下文**：运行器取同群此前最多 8 条消息，回复对象作为显式上下文，其余作为背景，没有走应用的 `AcademicNoticeContextSelector` 时间窗。
- **`saved_items`**：只支持官方群来源。
- **加入周历**：报名以后卡片已经在周历上，应用里没有单独的"加入周历"操作，运行器只在报告里注明这一步。
- **周历里的报名截止**：报名带截止时间的活动后，截止本身也会作为一条出现在周历上。运行器只记备注，不判失败。
