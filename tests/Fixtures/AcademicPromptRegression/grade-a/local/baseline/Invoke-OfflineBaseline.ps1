#requires -Version 7.5
[CmdletBinding()]
param(
    [string]$GradeRoot='D:\QQ-AI-Assistant\Audit\academic-prompt-regression\grade-a',
    [string]$Pending='D:\QQ-AI-Assistant\Temp\cardlab-pending-20261213',
    [string]$Pairs='D:\QQ-AI-Assistant\Temp\cardlab-pair-20261213',
    [string]$OutputDirectory
)
$ErrorActionPreference='Stop'
$ProgressPreference='SilentlyContinue'
$repo=(& git -C $PSScriptRoot rev-parse --show-toplevel).Trim()
if(!$repo -or !(Test-Path -LiteralPath "$repo/eng/Enter-DevEnvironment.ps1")){throw 'Missing project root'}
if(!$OutputDirectory){$OutputDirectory=Join-Path $GradeRoot ('离线基线-'+(Get-Date -Format yyyyMMdd-HHmmss))}
foreach($path in @($GradeRoot,$Pending,$Pairs,$OutputDirectory)){
    if(![IO.Path]::IsPathFullyQualified($path) -or ![IO.Path]::GetFullPath($path).StartsWith('D:\',[StringComparison]::OrdinalIgnoreCase)){
        throw 'An absolute D-drive path is required'
    }
}
if(Test-Path -LiteralPath $OutputDirectory){throw 'Choose a fresh output directory'}
$revision=(& git -C $repo rev-parse HEAD).Trim()
$pwsh=Join-Path $PSHOME pwsh.exe
$work=Join-Path 'D:\QQ-AI-Assistant\Temp' ('baseline-'+[guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($work)
$env:TEMP=$env:TMP=$work
$env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
$env:DOTNET_DISABLE_GUI_ERRORS='1'
$env:QQAI_RUN_ACADEMIC_REGRESSION='0'
$env:QQAI_RUN_ACADEMIC_PROMPT_EVAL='0'
$env:QQAI_ACADEMIC_REGRESSION_INPUT=''
$env:ARIOR_BASELINE_INPUTS=Join-Path $OutputDirectory 'inputs.local'
$env:ARIOR_BASELINE_REPORT=Join-Path $work 'run.json'
Push-Location -LiteralPath $repo
try{
    & node "$PSScriptRoot/prepare.mjs" "$GradeRoot/校准" $Pending $Pairs $OutputDirectory $pwsh $revision
    if($LASTEXITCODE){throw 'Input preparation failed'}
    $info=& ./eng/Enter-DevEnvironment.ps1
    Import-Module ./eng/DDrivePolicy.psm1 -Force
    $dotnet=Join-Path $info.DotnetRoot 'dotnet.exe'
    $receipt=New-DDriveBuildReceipt -VolumeUniqueId $info.VolumeUniqueId -SdkVersion '10.0.400' -LifetimeMinutes 30
    try{
        & $dotnet test 'tests/QqAiAssistant.App.Tests/QqAiAssistant.App.Tests.csproj' -m:1 --configuration Debug --no-restore --filter 'FullyQualifiedName~LocalPromptBaseline' --results-directory $info.TestResults
        if($LASTEXITCODE){throw 'Offline request capture failed'}
        & $dotnet build 'tests/QqAiAssistant.CardLab/QqAiAssistant.CardLab.csproj' -m:1 --configuration Release --no-restore
        if($LASTEXITCODE){throw 'CardLab build failed'}
    }finally{Remove-DDriveBuildReceipt -Path $receipt.Path}
    $stage=Join-Path $work 'native'
    [void][IO.Directory]::CreateDirectory($stage)
    $lab='D:\QQ-AI-Assistant\Build\bin\QqAiAssistant.CardLab\Release\net10.0-windows10.0.19041.0'
    Get-ChildItem -LiteralPath $lab | Where-Object { $_.Extension -ne '.local'} | Copy-Item -Destination $stage -Recurse
    Copy-Item -LiteralPath "$GradeRoot/时间轴测试/CardLab.local" -Destination $stage
    $app=Start-Process -FilePath $dotnet -WorkingDirectory $stage -PassThru -Wait -WindowStyle Hidden -ArgumentList @('QqAiAssistant.CardLab.dll','--offline-baseline')
    if($app.ExitCode -ne 0){throw 'CardLab reference capture failed'}
    & node "$PSScriptRoot/report.mjs" $OutputDirectory $GradeRoot $env:ARIOR_BASELINE_REPORT "$stage/baseline-frames.local"
    if($LASTEXITCODE){throw 'Offline record mismatch'}
    Write-Output (Join-Path $OutputDirectory '回放与基线.html')
}finally{Pop-Location}
