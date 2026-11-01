Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Pure receipt validation. No process startup, authentication, or message access.
function Get-ValidatedProcmonReadyFacts {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]$Ready,
        [Parameter(Mandatory)][string]$SessionId,
        [Parameter(Mandatory)][DateTimeOffset]$Now,
        [switch]$Ongoing
    )
    if ($SessionId -cnotmatch '^[a-f0-9]{32}$' -or
        $Ready.Provider -cne 'Procmon' -or
        ($Ready.SchemaVersion -isnot [int] -and $Ready.SchemaVersion -isnot [long]) -or $Ready.SchemaVersion -ne 1 -or
        $Ready.SessionId -cne $SessionId -or
        $Ready.CaptureConfirmed -isnot [bool] -or -not $Ready.CaptureConfirmed -or
        $Ready.PmcSha256 -cne 'A8E488BB97D52E5DEC7C9E369AB9A1238CA31208D7D1FCB22044C458D6940E57' -or
        $Ready.ToolSha256 -cne '28495E642B2A465474A4EDC58380EAF8B7EE580F3FBCB4141061DEADAFE9B885') {
        throw 'The Process Monitor receipt identity is invalid.'
    }
    foreach ($number in @($Ready.ProcessId,$Ready.ControlProcessId)) {
        if (($number -isnot [int] -and $number -isnot [long]) -or $number -lt 1 -or $number -gt [int]::MaxValue) {
            throw 'The Process Monitor receipt has an invalid process identity.'
        }
    }
    if ($Ready.ProcessStartedTicks -isnot [long] -or $Ready.ProcessStartedTicks -le 0) {
        throw 'The Process Monitor receipt has an invalid process lifetime.'
    }
    $started = [DateTimeOffset]$Ready.StartedAtUtc
    $processStarted = [DateTimeOffset]$Ready.ProcessStartedUtc
    $confirmed = [DateTimeOffset]$Ready.ReadyAtUtc
    $deadline = [DateTimeOffset]$Ready.RecordingDeadlineUtc
    $runtimeEnd = [DateTimeOffset]$Ready.RuntimeEndUtc
    $readyAge = ($Now - $confirmed).TotalSeconds
    if ($processStarted.UtcDateTime.Ticks -ne $Ready.ProcessStartedTicks -or
        [Math]::Abs(($started - $processStarted).TotalSeconds) -gt 2 -or
        $confirmed -lt $started -or $readyAge -lt 0 -or
        (-not $Ongoing -and $readyAge -gt 30) -or
        [Math]::Abs(($deadline - $processStarted).TotalSeconds - 175) -gt 1 -or
        [Math]::Abs(($runtimeEnd - $processStarted).TotalSeconds - 180) -gt 1 -or
        $Now -ge $deadline -or (-not $Ongoing -and ($deadline-$Now).TotalSeconds -lt 30)) {
        throw 'The Process Monitor receipt is stale or outside its recording window.'
    }
    [pscustomobject]@{
        ProcessId = [int]$Ready.ProcessId
        ProcessStartedTicks = [long]$Ready.ProcessStartedTicks
        RecordingDeadlineUtc = $deadline
        ReadyAtUtc = $confirmed
    }
}

Export-ModuleMember -Function Get-ValidatedProcmonReadyFacts
