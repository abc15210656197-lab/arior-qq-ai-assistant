param(
    [ValidatePattern('^[a-z0-9-]+$')][string]$SummaryName = 'blind-summary-reviewed',
    [ValidatePattern('^[a-z0-9-]+$')][string]$SnapshotName = 'real-input-after',
    [ValidatePattern('^[a-z0-9-]+$')][string]$ProofName = 'real-input-comparison-final'
)
$ErrorActionPreference = 'Stop'
$auditRoot = 'D:\QQ-AI-Assistant\Audit\20261111-universal-v2'
$beforePath = Join-Path $auditRoot 'real-input-before.json'
$afterPath = Join-Path $auditRoot ($SnapshotName + '.json')
$answerPath = Join-Path 'D:\QQ-AI-Assistant\Audit\20261111-coverage' ($SummaryName + '.json')
$before = @(Get-Content -LiteralPath $beforePath -Raw | ConvertFrom-Json)
$after = @(Get-Content -LiteralPath $afterPath -Raw | ConvertFrom-Json)
$turn = (Get-Content -LiteralPath $answerPath -Raw | ConvertFrom-Json).turn
$included = @('MessageId','CorrelationKey','IdentityKind','GroupId','GroupDisplayName','SenderId','SenderDisplayName','ServerTimestampUtc','Elements','Conversation')
$ignored = @('FirstObservedAtUtc','LastObservedAtUtc')
function Project-Record($record) {
    $projection = [ordered]@{}
    foreach ($field in $included) { $projection[$field] = $record.$field }
    return [pscustomobject]$projection
}
function Get-TextHash([string]$text) {
    return [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($text)))
}
$beforeMap = @{}
foreach ($record in $before) {
    if ($beforeMap.ContainsKey($record.MessageId)) { throw 'Duplicate before message identity.' }
    $beforeMap[$record.MessageId] = $record
}
$afterMap = @{}
foreach ($record in $after) {
    if ($afterMap.ContainsKey($record.MessageId)) { throw 'Duplicate after message identity.' }
    $afterMap[$record.MessageId] = $record
}
$added = @($afterMap.Keys | Where-Object { -not $beforeMap.ContainsKey($_) } | Sort-Object)
$removed = @($beforeMap.Keys | Where-Object { -not $afterMap.ContainsKey($_) } | Sort-Object)
$differences = @()
$observationChanges = 0
foreach ($id in @($beforeMap.Keys | Sort-Object)) {
    if (-not $afterMap.ContainsKey($id)) { continue }
    $changed = @()
    foreach ($field in $included) {
        $first = ConvertTo-Json -InputObject $beforeMap[$id].$field -Depth 50 -Compress
        $second = ConvertTo-Json -InputObject $afterMap[$id].$field -Depth 50 -Compress
        if ($first -cne $second) { $changed += $field }
    }
    if ($changed.Count) { $differences += [pscustomobject]@{messageId=$id; changedFields=$changed} }
    if (($beforeMap[$id].FirstObservedAtUtc -ne $afterMap[$id].FirstObservedAtUtc) -or ($beforeMap[$id].LastObservedAtUtc -ne $afterMap[$id].LastObservedAtUtc)) { $observationChanges++ }
}
$unknown = @(@($before + $after) | ForEach-Object { $_.PSObject.Properties.Name } | Where-Object { $_ -notin $included -and $_ -notin $ignored } | Sort-Object -Unique)
$missing = @(@($before + $after) | Where-Object { $record = $_; @($included | Where-Object { $_ -notin $record.PSObject.Properties.Name }).Count -gt 0 } | ForEach-Object MessageId)
$outside = @($after | Where-Object { $_.GroupId -notin $turn.scope.conversationIds -or [DateTimeOffset]$_.ServerTimestampUtc -lt [DateTimeOffset]$turn.scope.startUtcInclusive -or [DateTimeOffset]$_.ServerTimestampUtc -ge [DateTimeOffset]$turn.scope.endUtcExclusive } | ForEach-Object MessageId)
$beforeNormalized = ConvertTo-Json -InputObject @($before | Sort-Object MessageId | ForEach-Object { Project-Record $_ }) -Depth 50 -Compress
$afterNormalized = ConvertTo-Json -InputObject @($after | Sort-Object MessageId | ForEach-Object { Project-Record $_ }) -Depth 50 -Compress
$equal = $added.Count -eq 0 -and $removed.Count -eq 0 -and $differences.Count -eq 0 -and $unknown.Count -eq 0 -and $missing.Count -eq 0
$proof = [ordered]@{
    verifiedAt=(Get-Date).ToString('o'); beforePath=$beforePath; afterPath=$afterPath
    beforeCount=$before.Count; afterCount=$after.Count
    beforeSha256=(Get-FileHash -LiteralPath $beforePath -Algorithm SHA256).Hash
    afterSha256=(Get-FileHash -LiteralPath $afterPath -Algorithm SHA256).Hash
    beforeContentSha256=(Get-TextHash $beforeNormalized); afterContentSha256=(Get-TextHash $afterNormalized)
    includedFields=$included; ignoredFields=$ignored; nestedElementsAndConversationFullyCompared=$true
    addedMessageIds=$added; removedMessageIds=$removed; contentOrIdentityDifferences=$differences
    unknownFields=$unknown; missingFieldsMessageIds=$missing; ignoredObservationChangedRecords=$observationChanges
    contentAndIdentityEqual=$equal; messagesOutsideActualScope=$outside
    actualReviewedRunScopeVerified=($equal -and $outside.Count -eq 0 -and $before.Count -eq 312 -and $after.Count -eq 312)
    question=$turn.question; turnId=$turn.turnId; startedAtUtc=$turn.startedAtUtc; completedAtUtc=$turn.completedAtUtc
    scope=$turn.scope; modelRequests=$turn.modelRequests; tokenUsage=$turn.tokenUsage
    caveat='Input equality does not prove answer correctness. Question time advanced from Nov 11 to Nov 12; semantic grading distinguishes justified date-state changes.'
}
$proof | ConvertTo-Json -Depth 15 | Set-Content -LiteralPath (Join-Path $auditRoot ($ProofName + '.json')) -Encoding utf8
$proof | ConvertTo-Json -Depth 15
if (-not $proof.actualReviewedRunScopeVerified) { throw 'Actual input comparison did not pass; inspect proof rather than claiming identical input.' }
