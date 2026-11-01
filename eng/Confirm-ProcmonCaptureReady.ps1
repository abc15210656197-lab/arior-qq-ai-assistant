[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$SessionDirectory,
    [Parameter(Mandatory)][ValidateRange(200,1000000)][int]$ObservedEventCount
)
# Operator attestation only: call AFTER a fresh sky/human observation of the
# matching collector window showing the synthetic control events and D backing.
# This helper does not independently inspect the UI or prove capture readiness.
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$root='D:\QQ-AI-Assistant'
$parent=Join-Path $root 'Temp\login-path-traces'
$session=[IO.Path]::GetFullPath($SessionDirectory).TrimEnd('\')
$sessionId=[IO.Path]::GetFileName($session)
if([IO.Path]::GetDirectoryName($session) -cne $parent -or $sessionId -cnotmatch '^[a-f0-9]{32}$') {throw 'Invalid collector session.'}
for($directory=[IO.DirectoryInfo]::new($session);$null -ne $directory;$directory=$directory.Parent) {
    if(-not $directory.Exists -or ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)){throw 'Invalid collector ancestor.'}
}
$sid=[Security.Principal.WindowsIdentity]::GetCurrent().User
if(-not (Get-Acl -LiteralPath $root).GetOwner([Security.Principal.SecurityIdentifier]).Equals($sid)){throw 'Collector owner mismatch.'}
foreach($stop in @('collector-stopping.json','collector-report.json','collector-stop.request','capture-confirm.request','collector-ready.json')) {
    if(Test-Path -LiteralPath (Join-Path $session $stop)){throw 'The collector is stopping, finished, or already confirmed.'}
}
function Read-OwnedReceipt([string]$Name) {
    $path=Join-Path $session $Name
    $item=Get-Item -LiteralPath $path -Force
    if($item.PSIsContainer -or $item.Length -gt 4096 -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        -not (Get-Acl -LiteralPath $path).GetOwner([Security.Principal.SecurityIdentifier]).Equals($sid)){throw 'Invalid collector receipt.'}
    Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
}
$started=Read-OwnedReceipt 'collector-started.json'
$control=Read-OwnedReceipt 'collector-control.json'
if($started.Provider -cne 'Procmon' -or $started.SessionId -cne $sessionId -or
    $started.PmcSha256 -cne 'A8E488BB97D52E5DEC7C9E369AB9A1238CA31208D7D1FCB22044C458D6940E57' -or
    $started.ToolSha256 -cne '28495E642B2A465474A4EDC58380EAF8B7EE580F3FBCB4141061DEADAFE9B885' -or
    $control.Provider -cne 'Procmon' -or $control.SessionId -cne $sessionId -or $control.ControlExitCode -ne 0 -or
    $control.ProcessId -ne $started.ProcessId -or $control.ProcessStartedTicks -ne $started.ProcessStartedTicks -or
    $control.PmcSha256 -cne $started.PmcSha256 -or $control.ExpectedReadFileEvents -ne 200) {
    throw 'Collector/control receipt identity invalid.'
}
$now=[DateTimeOffset]::UtcNow
# The observation is fresh now, even if a window-service retry took over 30s.
# Bind the control to this exact live collector and its fixed recording window;
# never extend that deadline or publish readiness with <30s left for QQ.
function Assert-ControlObservationWindow($Started,$Control,[DateTimeOffset]$Now) {
    $processStarted=[DateTimeOffset]$Started.ProcessStartedUtc
    $deadline=[DateTimeOffset]$Started.RecordingDeadlineUtc
    $controlExited=[DateTimeOffset]$Control.ControlProcessExitedUtc
    if($processStarted.UtcDateTime.Ticks -ne $Started.ProcessStartedTicks -or
        [Math]::Abs(($deadline-$processStarted).TotalSeconds-175) -gt 1 -or
        $controlExited -lt $processStarted -or $controlExited -gt $Now -or
        ($deadline-$Now).TotalSeconds -lt 30){throw 'Control observation is outside the live recording window.'}
}
Assert-ControlObservationWindow $started $control $now
$process=Get-Process -Id $started.ProcessId -ErrorAction Stop
try {
    if($process.HasExited -or $process.StartTime.ToUniversalTime().Ticks -ne $started.ProcessStartedTicks){throw 'Collector lifetime changed.'}
} finally {$process.Dispose()}
$value=[ordered]@{Provider='Procmon';SessionId=$sessionId;ProcessId=$started.ProcessId;
    ProcessStartedTicks=$started.ProcessStartedTicks;PmcSha256=$started.PmcSha256;
    ControlProcessId=$control.ControlProcessId;ObservedEventCount=$ObservedEventCount;
    ObservedUtc=$now.ToString('o');ObservationSource='controller-window-snapshot'}
$pending=Join-Path $session ('confirmation-'+[Guid]::NewGuid().ToString('N')+'.tmp')
$final=Join-Path $session 'capture-confirm.request'
$bytes=[Text.Encoding]::UTF8.GetBytes(($value|ConvertTo-Json))
$created=$false
try {
    $stream=[IO.File]::Open($pending,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
    $created=$true
    try{$stream.Write($bytes,0,$bytes.Length);$stream.Flush($true)}finally{$stream.Dispose()}
    if(-not (Get-Acl -LiteralPath $pending).GetOwner([Security.Principal.SecurityIdentifier]).Equals($sid)){throw 'Confirmation owner invalid.'}
    [IO.File]::Move($pending,$final)
    $created=$false
} finally {if($created -and [IO.File]::Exists($pending)){[IO.File]::Delete($pending)}}
'Collector control observation submitted; this is not QQ path acceptance.'
