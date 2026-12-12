# Arior 卡片时间轴测试

独立的 WPF 测试窗口使用主程序的卡片模板、时间判断、场次分组和更新记录。拖动滑块、左右方向键、上一站、下一站和自动播放共用一条北京时间轴。点卡片上的“依据”只显示当前已收到的消息和图片。窗口不会连接正式客户端、读写 QQ 存档或提交报名决定。

## 本机原消息回放

在测试程序的目录放置 `CardLab.local` 后，窗口会显示“本机原消息 / 仅改日期”。此文件使用 Windows DPAPI 的当前用户范围加密，只在本机当前账户下读取。文件存在但无法解密或解析时会报错。严禁将原消息、图片、含原文的 HTML 或导出的测试输入加入仓库。HTML 和导出的 JSON 是明文，只在本机私下使用。

- 当前 44 道 A 级题共用 43 个观察点。32 道可对应原消息，11 道只找到了同题讨论，1 道来自手动导入留存的依据。后两种在界面标明来源。手动卡以首次截图作为已存在的时间点。
- 每道题按同一偏移量平移消息日期、正文日期和对应星期。保留发送时分秒、其余原文、文中的钟点、链接和图片字节。原图、历史截图中的日期不变。
- 8 道有报名截止时间的题都在 2031 年 5 月 8 日截止。保留 08:00、12:00、16:00、17:00、21:00 五个原始钟点。每个钟点均能查看前一秒、截止整秒和后一秒。整秒仍可报名，后一秒改问是否报上。只有日期的公布节点过完当天才划线。
- A-0044 首日同时四场，次日上午和下午各一场。“原卡时刻”对应用户确认过的显示。最后一场在 5 月 11 日 15:00 结束。勾选“预览「活动已结束」”可对照结束样式。仅在所有场次有明确结束时间且均已结束时替换左栏、收起报名提问。测试不会推断用户已报名或参加。
- 输入按时间分批到达。界面用预先整理的结构化卡片调用客户端逻辑，没有运行整理模型。另做提示词评测时，只提供观察时间、当时可见的输入批次和其中引用的图片。评分重点、期望卡片和未来消息都应留在评审端。

## 仓库中的合成样例

程序目录没有 `CardLab.local` 时读取编译时嵌入的 `Timeline.json`，供不接触真实聊天的构建和测试使用。该版本有 44 道题和 21 个观察点，7 道报名题同时在 2031 年 5 月 8 日 20:30 截止。A-0010、A-0014 不生成个人事项。A-0004、A-0011 各有两条安排。A-0029 后补截止，A-0021、A-0028 没有截止时间。不要把合成样例的时刻当成本机原消息的时刻。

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

去掉 `--verify` 可使用交互窗口。自动验证在屏幕外运行，结果写入 `D:\QQ-AI-Assistant\Build\test-results\CardLab`。合成模式写入截图、`frames.json` 和 `verified.txt`。本机原消息模式仅写入加密的 `frames.local` 和包含计数的 `verified-local.txt`，不生成明文原消息截图。以进程退出码和本次生成的报告为准。
