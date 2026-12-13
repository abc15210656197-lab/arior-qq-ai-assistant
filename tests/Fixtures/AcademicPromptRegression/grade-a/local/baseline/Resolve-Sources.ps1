# In-memory projection of the signed-in user's local audit. No cache or API.
param([Parameter(Mandatory)][string]$GradeRoot,[Parameter(Mandatory)][string]$Pending,
      [Parameter(Mandatory)][string]$Pairs)
$ErrorActionPreference='Stop'
$ProgressPreference='SilentlyContinue'
$enc=[Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding=$enc
function Read-Snapshot([string]$Path){
    $bytes=[Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($Path),$enc.GetBytes('Arior.CardLab.DateOnly.v1'),'CurrentUser')
    return ($enc.GetString($bytes)|ConvertFrom-Json -AsHashtable -DateKind String -Depth 100)
}
function Get-Digest([string]$Text){[Convert]::ToHexStringLower([Security.Cryptography.SHA256]::HashData($enc.GetBytes($Text)))}
$index=(Get-Content -LiteralPath "$GradeRoot/review-20261212/card-index.json" -Raw -Encoding utf8|ConvertFrom-Json -AsHashtable -DateKind String).cases
$lab=Read-Snapshot "$GradeRoot/时间轴测试/CardLab.local"
$review=Read-Snapshot "$Pending/review.local"
$session=Read-Snapshot "$Pending/source.local"
$archiveSources=@{}
foreach($item in (@($session.Source.Values)+@((Read-Snapshot "$Pending/extra.local").Source.Values))){
    $archiveSources[(Get-Digest $item.MessageId)]=$item
}
$pair=Read-Snapshot "$Pairs/pairs.local"
$word=Read-Snapshot "$Pairs/word.local"
$lookup=@{}
foreach($file in 'filemsg','raw','context'){
    foreach($v in (Read-Snapshot "$Pairs/$file.local").Values){
        $key=([DateTimeOffset]$v.ServerTimestampUtc).ToUnixTimeSeconds()
        $lookup[$key]=@($lookup[$key]) + @($v)
    }
}
$groups=@($session.Groups)+@($session.CGroups)
if(@($session.Groups|Where-Object {$_ -in $session.CGroups}).Count){throw 'Ambiguous channel configuration'}
$hashes=@{}
foreach($g in $groups){$hashes[(Get-Digest $g)]=$g}
$codes=@{}
$seen=@{}
$rows=foreach($case in ($lab.cases|Where-Object role -eq 'model')){
    $n=[int]$case.id.Substring(2)
    $i=0
    foreach($batch in $case.input.batches){
        foreach($m in $batch.messages){
            $aligned=[DateTimeOffset]$m.at
            $native=$null
            $proof=$null
            $sourceId=$null
            $found=$null
            if($n -lt 43){
                $item=($index|Where-Object id -eq $case.id).qq[$i]
                $sent=[DateTimeOffset]($item.time.Replace(' ','T')+'+08:00')
                $prefix=$item.group_key
                if($prefix -notmatch '^[a-f0-9]{7,64}$'){throw 'Bad source fingerprint'}
                $keys=@($hashes.Keys|Where-Object {$_.StartsWith($prefix)})
                if($keys.Count -ne 1){throw ('Unresolved channel '+$case.id)}
                $gid=$hashes[$keys[0]]
                $proof='unique-prefix'
                $sourceId=$item.message_sha256
            }elseif($n -le 46){
                $sent=$aligned.AddDays(-[int]$pair.audit.offsetDays)
                $choices=@($lookup[$sent.ToUnixTimeSeconds()]|Where-Object {$_ -and $_.GroupDisplayName -ceq $m.group -and $_.SenderDisplayName -ceq $m.sender} |Sort-Object MessageId -Unique)
                if($choices.Count -ne 1){throw ('Missing original '+$case.id)}
                $found=$choices[0]
                $gid=$found.GroupId
                $sourceId=Get-Digest $found.MessageId
                $proof='attachment-index'
            }else{
                $record=($review.audit.rows|Where-Object id -eq $case.id).messages[$i]
                $sent=[DateTimeOffset]$record.originalAt
                $gid=$hashes[$record.groupSha]
                $sourceId=$record.messageSha
                $found=$archiveSources[$sourceId]
                if(!$found -and $record.alignedTextSha -cne (Get-Digest $m.text)){throw ('Unverified input '+$case.id)}
                if(($gid -in $session.CGroups) -ne [bool]$record.community){throw 'Changed group kind'}
                $proof=if($found){'full-digest'}else{'archived-digest'}
            }
            $delta=($aligned-$sent).TotalDays
            if($delta -ne [int]$delta -or $sourceId.Length -ne 64 -or $gid -notin $groups){throw ('Invalid identity or shift '+$case.id)}
            if($found){
                if($found.GroupId -cne $gid -or ([DateTimeOffset]$found.ServerTimestampUtc).ToUnixTimeSeconds() -ne $sent.ToUnixTimeSeconds()){
                    throw ('Original group or clock mismatch '+$case.id)
                }
                $native=$found.Elements.Text -join ''
            }
            if($seen.ContainsKey($sourceId)){throw ('Duplicated model input '+$case.id)}
            $seen[$sourceId]=$true
            $verified=$false
            if($m.fileSha){
                $b=[Convert]::FromBase64String($word[$sourceId].b64)
                if([Convert]::ToHexStringLower([Security.Cryptography.SHA256]::HashData($b)) -cne $m.fileSha){throw 'Document digest mismatch'}
                $zip=[IO.Compression.ZipArchive]::new([IO.MemoryStream]::new($b),[IO.Compression.ZipArchiveMode]::Read)
                try{
                    $reader=[IO.StreamReader]::new($zip.GetEntry('word/document.xml').Open())
                    try{$xml=[xml]$reader.ReadToEnd()}finally{$reader.Dispose()}
                    $p=@($xml.DocumentElement.body.p|ForEach-Object {$_.InnerText}|Where-Object {$_})
                    if(!$p.Count -or ($p -join [char]10) -cne $m.attachment_description){throw 'Document text mismatch'}
                    $verified=$true
                }finally{$zip.Dispose()}
            }
            if(!$codes.ContainsKey($gid)){$codes[$gid]=[string](10001+$codes.Count)}
            $i++
            [ordered]@{id=$case.id;number=$i;at=$sent.ToString('o');shift=[int]$delta;group=$codes[$gid];
                channel=$(if($gid -in $session.CGroups){'community'}else{'official'});proof=$proof;source=$sourceId;
                alignedHash=(Get-Digest $m.text);native=$native;file=$verified}
        }
    }
}
$settings=$session.Settings
[Console]::Write(([ordered]@{rows=@($rows);settings=[ordered]@{
    quiet=$settings.OfficialGroupQuietWindowMinutes;settle=$settings.OfficialQuietSettleSeconds;maxAge=$settings.OfficialGroupMaxAgeMinutes
    community=$settings.CommunitySummaryIntervalMinutes;model=$settings.SummaryModelId;effort=$settings.SummaryReasoningEffort
}}|ConvertTo-Json -Depth 9 -Compress))
