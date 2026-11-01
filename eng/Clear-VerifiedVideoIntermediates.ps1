[CmdletBinding()]
param([switch]$Execute)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# Exact user-approved old working directories only. Never derive targets from a glob.
$targets = @('D:\乐团宣传片\_work', 'D:\CodexProjects\2026-09-28\ba\work')
$finals = @('D:\乐团宣传片\南金陵艺术空间_v11_4K60.mp4',
    'D:\乐团宣传片\南金陵艺术空间_v8_4K60.mp4',
    'D:\CodexProjects\2026-09-28\ba\outputs\钢琴花园_郎朗爱之梦_去角标_1080p.mp4')
$reportRoot = 'D:\CodexArtifacts\VideoIntermediateCleanup-20261013'

function Assert-PlainPath([string]$Path) {
    $absolute = [IO.Path]::GetFullPath($Path)
    if (-not $absolute.StartsWith('D:\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Not a D-drive target.' }
    $cursor = $absolute
    while ($cursor) {
        if (Test-Path -LiteralPath $cursor) {
            if (((Get-Item -LiteralPath $cursor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw "Linked path refused: $cursor"
            }
        }
        $parent = [IO.Path]::GetDirectoryName($cursor)
        if ($parent -eq $cursor) { break }
        $cursor = $parent
    }
    return $absolute
}

$preserved = foreach ($final in $finals) {
    $absolute = Assert-PlainPath $final
    $file = Get-Item -LiteralPath $absolute
    if ($file.PSIsContainer -or $file.Length -le 0) { throw 'Final render missing or empty.' }
    [pscustomobject]@{Path=$absolute; Bytes=$file.Length; Sha256=(Get-FileHash -LiteralPath $absolute -Algorithm SHA256).Hash}
}
$files = [Collections.Generic.List[object]]::new()
$directories = [Collections.Generic.List[string]]::new()
foreach ($target in $targets) {
    $absoluteRoot = Assert-PlainPath $target
    if ($absoluteRoot -notin $targets -or -not (Test-Path -LiteralPath $absoluteRoot -PathType Container)) { throw 'Exact working directory unavailable.' }
    $pending = [Collections.Generic.Stack[string]]::new()
    $pending.Push($absoluteRoot)
    while ($pending.Count -gt 0) {
        $directory = $pending.Pop()
        [void](Assert-PlainPath $directory)
        $directories.Add($directory)
        foreach ($entry in Get-ChildItem -LiteralPath $directory -Force) {
            $path = Assert-PlainPath $entry.FullName
            if (-not $path.StartsWith($absoluteRoot + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Target escaped allowlist.' }
            if ($entry.PSIsContainer) { $pending.Push($path); continue }
            $stream = [IO.File]::Open($path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::None)
            try { $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) }
            finally { $stream.Dispose() }
            $files.Add([pscustomobject]@{Path=$path; Root=$absoluteRoot; Bytes=$entry.Length; Sha256=$hash})
        }
    }
}
$before = [IO.DriveInfo]::new('D:\').AvailableFreeSpace
$bytes = ($files | Measure-Object Bytes -Sum).Sum
if (-not $Execute) {
    [pscustomobject]@{Files=$files.Count; Bytes=$bytes; FreeBefore=$before; Preserved=$preserved; Targets=$targets} | ConvertTo-Json -Depth 5
    return
}
[void](Assert-PlainPath $reportRoot)
New-Item -ItemType Directory -Path $reportRoot -Force | Out-Null
$manifestPath = Join-Path $reportRoot ('manifest-' + [Guid]::NewGuid().ToString('N') + '.json')
$manifest = [ordered]@{CreatedUtc=[DateTimeOffset]::UtcNow.ToString('O'); UserConfirmedNoBackup=$true; Files=$files; PreservedFinals=$preserved; FreeBefore=$before}
$manifest | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $manifestPath -Encoding utf8
$readback = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
if ($readback.Files.Count -ne $files.Count -or ($readback.Files | Measure-Object Bytes -Sum).Sum -ne $bytes) { throw 'Manifest readback mismatch.' }
$deleted = 0
foreach ($file in $files) {
    $resolved = Assert-PlainPath $file.Path
    if (-not $resolved.StartsWith($file.Root + '\', [StringComparison]::OrdinalIgnoreCase) -or $file.Root -notin $targets) { throw 'Removal escaped exact allowlist.' }
    $current = Get-Item -LiteralPath $resolved -Force
    if ($current.PSIsContainer -or $current.Length -ne $file.Bytes) { throw 'Source changed after inventory.' }
    $stream = [IO.File]::Open($resolved, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::None)
    try { $currentHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) }
    finally { $stream.Dispose() }
    if ($currentHash -ne $file.Sha256) { throw 'Source content changed after inventory.' }
    Remove-Item -LiteralPath $resolved -Force
    if (Test-Path -LiteralPath $resolved) { throw 'File remained after removal.' }
    $deleted++
}
foreach ($directory in ($directories | Sort-Object Length -Descending)) {
    [void](Assert-PlainPath $directory)
    if (@(Get-ChildItem -LiteralPath $directory -Force).Count -ne 0) { throw 'Unexpected remaining item; no recursive deletion performed.' }
    Remove-Item -LiteralPath $directory -Force
}
foreach ($final in $preserved) {
    [void](Assert-PlainPath $final.Path)
    if ((Get-FileHash -LiteralPath $final.Path -Algorithm SHA256).Hash -ne $final.Sha256) { throw 'Preserved render changed.' }
}
$after = [IO.DriveInfo]::new('D:\').AvailableFreeSpace
$second = (Get-CimInstance Win32_LogicalDisk -Filter "DeviceID='D:'").FreeSpace
[pscustomobject]@{DeletedFiles=$deleted; DeletedBytes=$bytes; FreeBefore=$before; FreeAfter=$after; FreeSecondApi=$second; NetReleased=$after-$before; FinalHashesVerified=$preserved.Count; TargetsRemoved=@($targets | Where-Object { -not (Test-Path -LiteralPath $_) }).Count; Manifest=$manifestPath; Recoverable=$false} | ConvertTo-Json -Depth 4
