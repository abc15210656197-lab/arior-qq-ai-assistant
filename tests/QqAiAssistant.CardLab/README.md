# Arior 卡片时间轴测试

这是独立的 WPF 测试窗口，使用主程序的卡片模板、时间判断、场次分组和更新记录。它只读取编译时嵌入的合成数据。拖动滑块、左右方向键、上一站、下一站和自动播放均操作同一只北京时间时钟。点卡片上的“依据”只显示当前已到达的合成消息。

## 数据

`Timeline.json` 的 `phases` 给出 21 个按时间排序的观察点，滑块按节点等距排列。每条 `cases[].input` 单独用于整理测试，其他字段用于生成预期的结构化卡片。给整理模型的输入只能包含观察时间和截至该时刻已到达的输入批次。不要把预期卡片和未来消息传给模型。

- 44 道 A 级题使用同一条时间轴。A-0010、A-0014 不生成个人事项。A-0004、A-0011 各有两条安排。
- 7 道题在 2031 年 5 月 5 日 09:00 发出首条报名通知，5 月 8 日 20:30 截止。A-0029 先收到活动通知，后补截止。A-0021、A-0028 未给报名截止时间，作为对照。
- 报名截止整秒仍可报名，下一秒切换到询问是否报上。只给日期的结果节点过了当天才划线。已知起止时间时，开场一刻进入进行中，到结束一刻退出。
- A-0044 首日上午同时四场，次日上午和下午各一场。只有首日晚间的显示有用户确认的原卡。其余节点根据时间规则验证。
- 默认显示客户端的现有行为。勾选“预览「活动已结束」”仅在所有场次有明确结束时间且均已结束时替换左栏、收起报名提问。未明确结束、仍有后续场次、结束时间存在争议时均不套用该预览。测试不设置报名成功，也不推断用户参加过。

测试按合成输入的时间构造分阶段卡片，使用真实的客户端渲染逻辑。它没有运行整理模型，不能据此推断提示词的抽取准确率。

## 本地验证

按仓库约定用 PowerShell 7 进入 D 盘开发环境。单独还原并构建此测试项目，每次 SDK 调用都需新回执。测试程序没有加入正式客户端的启动流程。

```powershell
$envInfo = & .\eng\Enter-DevEnvironment.ps1
Import-Module .\eng\DDrivePolicy.psm1 -Force
$dotnet = Join-Path $envInfo.DotnetRoot 'dotnet.exe'
$project = '.\tests\QqAiAssistant.CardLab\QqAiAssistant.CardLab.csproj'
foreach ($step in 'restore','build') {
    $receipt = New-DDriveBuildReceipt -VolumeUniqueId $envInfo.VolumeUniqueId -SdkVersion '10.0.400' -LifetimeMinutes 30
    try {
        if ($step -eq 'restore') { & $dotnet restore $project --locked-mode }
        else { & $dotnet build $project --no-restore --configuration Release }
        if ($LASTEXITCODE) { throw "CardLab $step failed" }
    } finally {
        Remove-DDriveBuildReceipt -Path $receipt.Path
    }
}
$lab = 'D:\QQ-AI-Assistant\Build\bin\QqAiAssistant.CardLab\Release\net10.0-windows10.0.19041.0\QqAiAssistant.CardLab.dll'
& $dotnet $lab --verify
if ($LASTEXITCODE) { throw 'CardLab verification failed' }
```

去掉 `--verify` 可使用交互窗口。自动验证在屏幕外运行，截图、状态快照和检查报告写到 `D:\QQ-AI-Assistant\Build\test-results\CardLab`。运行结果以进程退出码为准。
