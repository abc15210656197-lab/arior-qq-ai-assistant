[CmdletBinding()]
param()

# One-time recovery of the animation-only browser profile. Never touches QQ,
# authentication, the message archive, or another application's WebView2 data.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'DDrivePolicy.psm1') -Force
$runtimeRoot = 'D:\QQ-AI-Assistant'
$cachePath = 'D:\QQ-AI-Assistant\Temp\WebView2Splash'
Assert-DDriveRootAcl -Path $runtimeRoot
Assert-DDrivePathChain -Root $runtimeRoot -Candidate $cachePath
if (-not (Test-Path -LiteralPath $cachePath)) { return }

# Compile the shared boundary policy through its strictly validated D: bootstrap
# before acquiring the same exclusion lease as the application startup.
Assert-DDriveManagedChildAcl -Root $runtimeRoot -Path (Join-Path $runtimeRoot 'Temp')
$maintenanceLease = [Threading.Mutex]::new($false,
    [QqAiAssistant.SecurityPolicy.ManagedChildAclInspector]::RuntimeMutexName)
$ownsMaintenanceLease = $false
try {
try { $ownsMaintenanceLease = $maintenanceLease.WaitOne(0) }
catch [Threading.AbandonedMutexException] { $ownsMaintenanceLease = $true }
if (-not $ownsMaintenanceLease) { throw 'Close the assistant before repairing its splash cache.' }

function Assert-SplashIsStopped {
    $active = @(Get-CimInstance Win32_Process -Filter "Name='QqAiAssistant.App.exe' OR Name='msedgewebview2.exe'" |
        Where-Object { $_.Name -eq 'QqAiAssistant.App.exe' -or
            $_.CommandLine -like '*QQ-AI-Assistant*WebView2Splash*' })
    if ($active.Count -gt 0) { throw 'Close the assistant normally and wait for its splash browser to exit first.' }
}
Assert-SplashIsStopped
$resolvedCache = (Resolve-Path -LiteralPath $cachePath).ProviderPath.TrimEnd('\')
if ($resolvedCache -cne $cachePath) { throw 'Unexpected resolved splash cache target.' }
$entries = @(Get-Item -LiteralPath $cachePath -Force) +
    @(Get-ChildItem -LiteralPath $cachePath -Recurse -Force -ErrorAction Stop)
foreach ($entry in $entries) {
    if (($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw 'Refusing to back up or remove a redirected splash cache.'
    }
}

$backupDirectory = Join-Path $runtimeRoot 'Backups\Managed'
New-Item -ItemType Directory -Path $backupDirectory -Force | Out-Null
Assert-DDrivePathChain -Root $runtimeRoot -Candidate $backupDirectory
Assert-DDriveManagedChildAcl -Root $runtimeRoot -Path $backupDirectory
$backupPath = Join-Path $backupDirectory ("splash-cache-before-repair-{0}-{1}.zip" -f
    (Get-Date -Format 'yyyyMMdd-HHmmss'), [Guid]::NewGuid().ToString('N'))
[IO.Compression.ZipFile]::CreateFromDirectory($cachePath, $backupPath,
    [IO.Compression.CompressionLevel]::Optimal, $false)
Assert-DDriveManagedChildAcl -Root $runtimeRoot -Path $backupPath

# Verify every saved file against its original, including hidden browser files.
$files = @($entries | Where-Object { -not $_.PSIsContainer })
$archive = [IO.Compression.ZipFile]::OpenRead($backupPath)
try {
    $savedFiles = @($archive.Entries | Where-Object { -not $_.FullName.EndsWith('/') })
    if ($savedFiles.Count -ne $files.Count) { throw 'Splash backup file count mismatch.' }
    foreach ($file in $files) {
        $relative = [IO.Path]::GetRelativePath($cachePath, $file.FullName).Replace(
            [IO.Path]::DirectorySeparatorChar, [char]'/')
        $saved = $archive.GetEntry($relative)
        if ($null -eq $saved -or $saved.Length -ne $file.Length) { throw 'Splash backup size mismatch.' }
        $originalStream = [IO.File]::OpenRead($file.FullName)
        $savedStream = $saved.Open()
        try {
            $originalHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($originalStream))
            $savedHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($savedStream))
            if ($originalHash -cne $savedHash) { throw 'Splash backup content mismatch.' }
        }
        finally { $originalStream.Dispose(); $savedStream.Dispose() }
    }
}
finally { $archive.Dispose() }

Assert-SplashIsStopped
Assert-DDrivePathChain -Root $runtimeRoot -Candidate $cachePath
if ((Resolve-Path -LiteralPath $cachePath).ProviderPath.TrimEnd('\') -cne
    'D:\QQ-AI-Assistant\Temp\WebView2Splash') { throw 'Splash removal target changed.' }
if (@(Get-ChildItem -LiteralPath $cachePath -Recurse -Force |
    Where-Object { ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 }).Count) {
    throw 'Splash removal target now contains a reparse point.'
}
[IO.Directory]::Delete($cachePath, $true)
if (Test-Path -LiteralPath $cachePath) { throw 'Splash cache removal was not confirmed.' }
[pscustomobject]@{
    Removed = $cachePath
    RecoverableBackup = $backupPath
    VerifiedFiles = $files.Count
    BackupBytes = (Get-Item -LiteralPath $backupPath).Length
    BackupSha256 = (Get-FileHash -LiteralPath $backupPath -Algorithm SHA256).Hash
}
}
finally {
    if ($ownsMaintenanceLease) { $maintenanceLease.ReleaseMutex() }
    $maintenanceLease.Dispose()
}
