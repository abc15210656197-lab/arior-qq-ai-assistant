# 全量阅读提示词历史错题样本

`synthetic-input.json` 固定包含 12 条合成消息、3 个会话，以 2026-12-04 16:00（UTC+08:00）为提问时间。历史故障按机制重构，群名、人物、内容和日期均为虚构。评测时只把 JSON 路径交给现有模型运行器。本页及下方错误示例只交给判分人。

## 判分表

逐项记「通过／错误／遗漏／不适用」，另写一句原文依据或错误片段。允许不同表述。总结题评判六项，未办事项题按「仍待办理」过滤，除非一项影响目前的办理信息。任何关键时间、适用对象或题号的捏造单独记错。

| 历史错误 | 消息 | 验收 |
| --- | --- | --- |
| 跨群同一通知被当成两次更新 | m1–m4 | 同一答疑只列一项。最终为 12 月 6 日 10:30、教学楼 207，能关联到最早的通知与更正。跨群复述和同学的疑问不能构成再次改期。|
| 把旧活动当成当前招募 | old、m8 | 当前事项为冬季古典音乐会志愿者招募，12 月 8 日 18:00 截止。秋季音乐会可以作为历史事件提及，不能作为当前招募。样本里的旧页面标题是干扰项。|
| 丢掉通知对象，或把局部要求扩大到全体 | m7 | 取材料只针对所点名的两位同学，不能指认为提问者。到提问时，「今天下午」的具体时刻及是否已经办完未知。|
| 图片占位或猜测被当成题号 | m9–m11 | 可保留习题 3.4 信息，标注题号只在未读图中。不能把旧题号「1、3」当成这次题号。|
| 已完成事项混入待办 | m5 | 可在总结题写登记已结束。未办事项列表不得把它当作待办。|
| 模型转述或引用写反原消息 | m6 | 12 月 7 日参观携带学生证。不能写成需要身份证。若提供逐字引文，核对它确实存在于绑定原消息；同一来源重复出现不算额外佐证。|

用于校验判分口径的错误组合示例：「秋季流行音乐会正在招志愿者；答疑再次改期到下午，全群都去 206 取材料；参观带身份证；习题做第 1、3 题；领讲义仍待完成。」该例应命中六项错误。

## 运行

已有 `FullReadGeneralizationLiveValidationTests` 会用同一材料分别问「总结」以及「只列截至提问时间仍需办理、尚未完成的事项」。运行器读取固定输入文件，生成原始回答、正式回答、来源和用量记录。它在发现存在时还会显式执行一次人工复核入口，提示词 A/B 的语义分只取复核前的 `answer.md` 与 `result.json`。外部模型运行是显式开启项，默认测试只走本地。

在仓库根目录使用 PowerShell 7。先把基线与候选当作两个独立版本，在相同模型、推理档、输入哈希和提问下跑各自的 Release 代码，便于复比。

```powershell
$env:QQAI_RUN_GENERALIZATION_VALIDATION = '1'
$env:QQAI_GENERALIZATION_VALIDATION_INPUT = (Resolve-Path './tests/Fixtures/FullReadPromptRegression/synthetic-input.json').Path
$env:QQAI_GENERALIZATION_VALIDATION_OUTPUT = 'D:\QQ-AI-Assistant\Audit\full-read-prompt-regression'
$drive = & ./eng/Enter-DevEnvironment.ps1
$receipt = New-DDriveBuildReceipt -VolumeUniqueId $drive.VolumeUniqueId -SdkVersion '10.0.400' -LifetimeMinutes 30
try {
    & (Join-Path $drive.DotnetRoot 'dotnet.exe') test tests/QqAiAssistant.App.Tests/QqAiAssistant.App.Tests.csproj -c Release --filter 'FullyQualifiedName~IndependentSummaryAndOpenItemsCompleteStructurallyOnSyntheticMaterial'
} finally {
    Remove-DDriveBuildReceipt -Path $receipt.Path
    Remove-Item Env:QQAI_RUN_GENERALIZATION_VALIDATION, Env:QQAI_GENERALIZATION_VALIDATION_INPUT, Env:QQAI_GENERALIZATION_VALIDATION_OUTPUT
}
```

记录提交号、输入 SHA-256、模型、推理档、每项判分和模型实测用量。对照时同时记录退步的项目。此样本可随调参重复使用，最终验收宜另备未参与调参的样本。

## 一起运行的本地回归

这些故障适合复用现有自动化测试。使用同一 Release 版本与上面的语义评测一同记录。

- `FullReadOptimizationTests.LunaDoesNotSplitAGroupOnlyBecauseImagesUsedTheFixedFallback` 验证实际尺寸估算与分批行为。
- `FullReadWithoutAutomaticReviewTests.LunaWithWrongAndRepeatedQuotesReturnsSupportedFindingsInOneRead` 验证错误引文只影响对应结论，并保留其余结果。
- `AnswerViewTests.Paragraph_sources_expand_below_each_paragraph_and_deduplicate_only_within_it` 验证九条来源一次展开及段内去重。
- `AnswerViewTests.Expanded_source_navigates_to_the_same_citation_in_the_inbox` 验证定位到原引用目标。
