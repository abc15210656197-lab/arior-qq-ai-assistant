param([ValidateSet('latest','sample','scope')][string]$Mode = 'latest',
    [ValidatePattern('^[a-z0-9-]+$')][string]$SummaryName = 'blind-summary-original')
$ErrorActionPreference = 'Stop'
$release = (Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\outputs\notice-sync-schedule-final-install-20261111.json') -Raw | ConvertFrom-Json).LivePath
foreach ($assembly in @('QqAiAssistant.Core.dll','QqAiAssistant.Contracts.dll','QqAiAssistant.Platform.Windows.dll','System.Management.dll')) {
    [void][Reflection.Assembly]::LoadFrom((Join-Path $release $assembly))
}
$auditOutput = 'D:\QQ-AI-Assistant\Audit\20261111-coverage'
$runtime = [QqAiAssistant.Platform.Windows.Storage.WindowsStorageProbe]::Run()
$archive = [QqAiAssistant.Platform.Windows.Storage.ArchiveConflictDiagnostics]::Open($runtime, '3626486665')
try {
    $flags = [Reflection.BindingFlags]'Instance,NonPublic'
    $connection = $archive.GetType().GetField('_connection', $flags).GetValue($archive)
    $query = $connection.GetType().GetMethod('Query', $flags)
    if ($Mode -eq 'latest') {
        $rows = $query.Invoke($connection, @('SELECT t.payload FROM chat_turns t JOIN chat_sessions s ON s.session_id=t.session_id WHERE s.account_id=? ORDER BY s.updated_ticks DESC,t.sequence DESC LIMIT 1', [object[]]@('3626486665')))
        if ($rows.Count -ne 1) { throw 'No saved current summary.' }
        $turn = ($rows[0][0] | ConvertFrom-Json).turn
        if ($turn.question -ne '总结' -or [DateTimeOffset]::Parse($turn.startedAtUtc) -lt [DateTimeOffset]::Parse('2026-11-11T11:20:00Z')) { throw 'Latest saved turn does not match the current blind summary.' }
        $jsonPath = Join-Path $auditOutput ($SummaryName + '.json')
        if (Test-Path -LiteralPath $jsonPath) { throw 'Refusing to overwrite a frozen summary.' }
        $rows[0][0] | Set-Content -LiteralPath $jsonPath -Encoding utf8
        $turn.answer | Set-Content -LiteralPath (Join-Path $auditOutput ($SummaryName + '.md')) -Encoding utf8
        [pscustomobject]@{ TurnId=$turn.turnId; Question=$turn.question; Status=$turn.status; Sources=$turn.sources.Count; Started=$turn.startedAtUtc; Completed=$turn.completedAtUtc; Model=$turn.modelLabel; Requests=$turn.modelRequests; Tokens=$turn.tokenUsage; Scope=$turn.scope } | ConvertTo-Json -Depth 8
    } elseif ($Mode -eq 'scope') {
        $turn = (Get-Content -LiteralPath (Join-Path $auditOutput ($SummaryName + '.json')) -Raw | ConvertFrom-Json).turn
        $ids = [string[]]$turn.scope.conversationIds
        if ($ids.Count -ne 16 -or $turn.scope.accountId -ne '3626486665') { throw 'Unexpected audit scope.' }
        $from = [DateTimeOffset]::Parse($turn.scope.startUtcInclusive).UtcTicks
        $through = [DateTimeOffset]::Parse($turn.scope.endUtcExclusive).UtcTicks
        $placeholders = ($ids | ForEach-Object { '?' }) -join ','
        $arguments = [object[]]@($ids) + [object[]]@($from,$through)
        $sql = 'SELECT payload FROM messages WHERE group_id IN ('+$placeholders+') AND sent_ticks>=? AND sent_ticks<? ORDER BY group_id,sent_ticks,id'
        $rows = $query.Invoke($connection, @($sql, $arguments))
        $records = @($rows | ForEach-Object { $_[0] | ConvertFrom-Json })
        $inputPath = Join-Path $auditOutput 'input-original.json'
        if (Test-Path -LiteralPath $inputPath) { $inputPath = Join-Path $auditOutput 'input-current.json' }
        $records | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $inputPath -Encoding utf8
        [pscustomobject]@{Count=$records.Count;Path=$inputPath;Sha256=(Get-FileHash -LiteralPath $inputPath -Algorithm SHA256).Hash} | ConvertTo-Json -Compress
    } else {
        $from = [DateTimeOffset]::Parse('2026-11-04T16:00:00Z').UtcTicks
        $through = [DateTimeOffset]::Parse('2026-11-11T11:22:30Z').UtcTicks
        $rows = $query.Invoke($connection, @('SELECT payload FROM messages WHERE group_id IN (?,?,?) AND sent_ticks>=? AND sent_ticks<? ORDER BY group_id,sent_ticks,id', [object[]]@('1079933048','1125864693','2168071811',$from,$through)))
        $messages = @($rows | ForEach-Object { $_[0] | ConvertFrom-Json })
        $records = @($messages | ForEach-Object {
            [pscustomobject]@{ MessageId=$_.MessageId; GroupId=$_.GroupId; Group=$_.GroupDisplayName; Sender=$_.SenderDisplayName; Sent=$_.ServerTimestampUtc; Elements=@($_.Elements | ForEach-Object { [pscustomobject]@{Kind=$_.Kind; Text=$_.Text} }) }
        })
        $records | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $auditOutput 'archived-sample.json') -Encoding utf8
        $records | Group-Object Group | Select-Object Name,Count | ConvertTo-Json -Compress
    }
} finally { $archive.Dispose() }
