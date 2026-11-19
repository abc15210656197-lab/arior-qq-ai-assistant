[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
[Console]::InputEncoding = New-Object Text.UTF8Encoding($false)
[Console]::OutputEncoding = New-Object Text.UTF8Encoding($false)
$OutputEncoding = New-Object Text.UTF8Encoding($false)

# This launcher follows the installed desktop shortcut. It never starts Arior,
# reads an archive, sends keyboard input, or chooses a release by modification time.
function Assert-PlainPath([string]$Path) {
    $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
    while ($null -ne $item) {
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'A reparse path is not allowed.' }
        if ($item -is [IO.FileInfo]) { $item = $item.Directory } else { $item = $item.Parent }
    }
}

function Get-PayloadSha256([string]$Path) {
    $stream = [IO.File]::OpenRead($Path)
    $sha256 = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha256.ComputeHash($stream)).Replace('-', '') }
    finally { $sha256.Dispose(); $stream.Dispose() }
}

try {
    $shortcutPath = Join-Path ([Environment]::GetFolderPath('DesktopDirectory')) 'Arior.lnk'
    Assert-PlainPath $shortcutPath
    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut($shortcutPath)
    $releasePath = [IO.Path]::GetDirectoryName([string]$shortcut.TargetPath)
    if ($releasePath -cnotmatch '\AD:\\QQ-AI-Assistant\\App\\release-[0-9]{8}-[0-9]{6}-[0-9a-f]{32}\z' -or
        [string]$shortcut.TargetPath -cne (Join-Path $releasePath 'QqAiAssistant.App.exe') -or
        [string]$shortcut.Arguments -cne '--live' -or [string]$shortcut.WorkingDirectory -cne $releasePath) {
        throw 'The Arior shortcut is not an installed versioned release.'
    }
    Assert-PlainPath $releasePath
    $manifestPath = Join-Path $releasePath '.qq-ai-live.json'
    Assert-PlainPath $manifestPath
    if ((Get-Item -LiteralPath $manifestPath).Length -gt 1MB) { throw 'The installation manifest is oversized.' }
    $manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($manifest.Schema -cne 'qq-ai-live/v1' -or $manifest.Configuration -cne 'Release' -or
        $manifest.FixturesIncluded -ne $false -or $manifest.LivePath -cne $releasePath -or $manifest.LaunchArguments -cne '--live') {
        throw 'The installation manifest does not match the shortcut.'
    }
    $volume = Get-CimInstance Win32_Volume -Filter "DriveLetter='D:'"
    if ($manifest.VolumeUniqueId -ine $volume.DeviceID) { throw 'The installed D volume identity has changed.' }
    foreach ($entry in $manifest.Files) {
        $relative = [string]$entry.Path
        if ([IO.Path]::IsPathRooted($relative) -or $relative -match '(^|[\\/])\.\.([\\/]|$)' -or $relative.Contains(':')) {
            throw 'The installation inventory contains an unsafe path.'
        }
        $file = Join-Path $releasePath $relative
        Assert-PlainPath $file
        if ((Get-Item -LiteralPath $file).Length -ne [long]$entry.Length -or
            (Get-PayloadSha256 $file) -ine [string]$entry.Sha256) {
            throw 'The installed payload differs from its manifest.'
        }
    }
    $dotnet = 'D:\QQ-AI-Assistant\Toolchain\dotnet\dotnet.exe'
    Assert-PlainPath $dotnet
    $env:DOTNET_ROOT = 'D:\QQ-AI-Assistant\Toolchain\dotnet'
    $env:DOTNET_CLI_HOME = 'D:\QQ-AI-Assistant\Toolchain\home'
    $env:DOTNET_NOLOGO = '1'
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:TEMP = 'D:\QQ-AI-Assistant\Temp\dev'
    $env:TMP = $env:TEMP
    & $dotnet (Join-Path $releasePath 'QqAiAssistant.Mcp.dll') --arior-control
    exit $LASTEXITCODE
}
catch {
    [Console]::Error.WriteLine('Arior control MCP could not start: ' + $_.Exception.Message)
    exit 1
}
