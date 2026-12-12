#requires -Version 7.0
# Static, read-only check of literal ProjectReference entries. No MSBuild evaluation.
[CmdletBinding()]
param(
    [switch]$ShowGraph,
    [ValidateRange(0, [int]::MaxValue)][int]$TopFiles = 0
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

# Start with the solution, then follow local references. Ignore stray WPF temporary projects.
$pending = [Collections.Generic.Queue[string]]::new()
foreach ($line in [IO.File]::ReadLines((Join-Path $root 'QqAiAssistant.sln'))) {
    if ($line -match '^\s*Project\("[^"]+"\)\s*=\s*"[^"]*"\s*,\s*"([^"]+\.csproj)"') {
        $pending.Enqueue([IO.Path]::GetFullPath($Matches[1].Replace('\', '/'), $root))
    }
}
if (!$pending.Count) { throw 'No C# projects found in QqAiAssistant.sln.' }

$projects = @{}
while ($pending.Count) {
    $path = $pending.Dequeue()
    if ($projects.ContainsKey($path)) { continue }
    $relative = [IO.Path]::GetRelativePath($root, $path).Replace('\', '/')
    if ($relative.StartsWith('../') -or [IO.Path]::IsPathRooted($relative)) {
        throw "Project is outside the repository: $path"
    }

    $directory = [IO.Path]::GetDirectoryName($path)
    $xml = [Xml.Linq.XDocument]::Load($path)
    $project = [pscustomobject]@{
        Name = [IO.Path]::GetFileNameWithoutExtension($path) -replace '^QqAiAssistant\.', ''
        IsTest = $relative -like 'tests/*'
        Windows = $false
        References = [Collections.Generic.List[string]]::new()
    }
    foreach ($item in $xml.Root.Descendants()) {
        $name = $item.Name.LocalName
        if ($name -eq 'ProjectReference' -and $item.Attribute('Include')) {
            foreach ($include in $item.Attribute('Include').Value.Split(';')) {
                if ([string]::IsNullOrWhiteSpace($include)) { continue }
                $target = [IO.Path]::GetFullPath($include.Trim().Replace('\', '/'), $directory)
                if ($target -notin $project.References) {
                    $project.References.Add($target)
                    $pending.Enqueue($target)
                }
            }
        } elseif ($name -eq 'IsTestProject' -and $item.Value.Trim() -eq 'true') {
            $project.IsTest = $true
        } elseif (($name -in 'UseWPF', 'UseWindowsForms' -and $item.Value.Trim() -eq 'true') -or
                  ($name -in 'TargetFramework', 'TargetFrameworks' -and $item.Value -match '-windows')) {
            $project.Windows = $true
        }
    }
    $projects[$path] = $project
}

$visited = @{}
function Visit-Project([string]$Path, [string[]]$Ancestors = @()) {
    if ($visited[$Path]) { return }
    if ($Path -in $Ancestors) {
        $chain = ($Ancestors + $Path) | ForEach-Object { $projects[$_].Name }
        throw "Project reference cycle: $($chain -join ' -> ')"
    }
    foreach ($target in $projects[$Path].References) {
        Visit-Project $target ($Ancestors + $Path)
    }
    $visited[$Path] = $true
}
foreach ($path in $projects.Keys) { Visit-Project $path }

$edges = 0
foreach ($project in $projects.Values | Sort-Object Name) {
    $targets = @($project.References | ForEach-Object { $projects[$_] })
    $edges += $targets.Count
    if ($ShowGraph) {
        $names = if ($targets.Count) { ($targets | ForEach-Object Name) -join ', ' } else { '(none)' }
        "$($project.Name) -> $names"
    }
    if ($project.IsTest) { continue }
    $foundation = $project.Name -in 'Core', 'Contracts'
    if ($foundation -and $project.Windows) { throw "$($project.Name) must remain portable." }
    foreach ($target in $targets) {
        $edge = "$($project.Name) -> $($target.Name)"
        if ($target.IsTest) { throw "Production references tests: $edge" }
        if ($target.Name -in 'App', 'SourceProbe') { throw "Production references a host: $edge" }
        if (!$project.Windows -and $target.Windows) { throw "Portable project references Windows: $edge" }
        if ($foundation) { throw "Foundation must be free of project references: $edge" }
    }
}
"Architecture OK ($($projects.Count) projects, $edges direct references)."

# Optional review aid only. File size never affects the result.
if ($TopFiles) {
    Get-ChildItem -LiteralPath (Join-Path $root 'src'), (Join-Path $root 'tests') -Recurse -File |
        Where-Object { $_.Extension -in '.cs', '.xaml' -and $_.FullName -notmatch '[\\/](bin|obj)[\\/]' } |
        ForEach-Object {
            [pscustomobject]@{
                Lines = [Linq.Enumerable]::Count([IO.File]::ReadLines($_.FullName))
                File = [IO.Path]::GetRelativePath($root, $_.FullName)
            }
        } |
        Sort-Object @{ Expression = 'Lines'; Descending = $true }, File |
        Select-Object -First $TopFiles
}
