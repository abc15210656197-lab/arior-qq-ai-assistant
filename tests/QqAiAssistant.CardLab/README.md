# Arior 卡片时间轴测试

独立的 WPF 测试窗口使用主程序的卡片模板、时间判断、场次分组和更新记录。拖动滑块、左右方向键、上一站、下一站和自动播放共用一条北京时间轴。点卡片上的“依据”只显示当前已收到的消息和图片。窗口不会连接正式客户端、读写 QQ 存档或提交报名决定。

## 本机原消息回放

在测试程序的目录放置 `CardLab.local` 后，窗口会显示“本机原消息 / 仅改日期”。此文件使用 Windows DPAPI 的当前用户范围加密，只在本机当前账户下读取。文件存在但无法解密或解析时会报错。严禁将原消息、图片、含原文的 HTML 或导出的测试输入加入仓库。HTML 和导出的 JSON 是明文，只在本机私下使用。

本机题库共 49 道题，使用 72 个时间点。默认打开“核心回归”。选“待确认正例”可查看用户认可的例子。编号沿用原来截图，合并或移出主集后不补号。

| 范围 | 整理评分 | 界面检查 | 合计 |
| --- | ---: | ---: | ---: |
| 核心回归 | 20 | 2 | 22 |
| 待确认正例 | 19 | 8 | 27 |

- 消息分批到达。每题按同一偏移平移发送日期、正文日期和星期，保留时分秒、其余原文、链接和原图。历史截图和图片内的日期保持原样。按回放时刻核对截止前一秒、截止整秒、后一秒和跨午夜变化。
- A-0043 检查主卡和可展开的更新记录。A-0044 在“只看工作坊”下可直接比较原卡与挂起卡。在其他视图中也可点“我要报名”或“报上了”展开下方的挂起卡。六个场次逐个加入、移出模拟周历，首日同一时刻的四场各自独立。时间倒退至操作之前会清掉相应的选择。勾选“预览「活动已结束」”仅在全部场次都明确结束后收起提问。
- A-0045 检查同一份作业的通知、题目和提交说明能否汇成一张卡。A-0046 检查多次转发是否形成一项作业，同时保留独立考试日程。HTML 的历史对照图来自原存档的离线回放。时间轴用平移日期后的输入和预设结构化卡片展示客户端行为。
- 整理模型评测单独进行。HTML 中“导出此刻输入”只包含当前范围的整理题和当时可见的消息、图片。“导出评审标准”供评审使用。共享同一消息的多种界面表现只评一次。不要给整理模型提供历史原卡、评审标准或未来消息。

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

去掉 `--verify` 可使用交互窗口。自动验证在屏幕外运行，结果写入 `D:\QQ-AI-Assistant\Build\test-results\CardLab`。合成模式写入截图、`frames.json` 和 `verified.txt`。本机原消息模式写入加密的 `frames.local`、`workshop.local` 和只含计数的 `verified-local.txt`。若测试目录另有加密的 `items.local`，也会按客户端模板生成加密的 `references.local`。以进程退出码和本次生成的报告为准。
