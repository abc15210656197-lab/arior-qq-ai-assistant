#requires -version 5.1
[CmdletBinding()]
param()

# Synthetic metadata helpers only: never invoke the recorder's top-level code.
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$ProgressPreference='SilentlyContinue'
if ($PSVersionTable.PSEdition -cne 'Desktop' -or $PSVersionTable.PSVersion.Major -ne 5) {
    throw 'Run this isolated helper test with Windows PowerShell 5.1.'
}
$testParent='D:\QQ-AI-Assistant\Temp\diagnostic-script-tests'
$session=Join-Path $testParent ([Guid]::NewGuid().ToString('N'))
$userSid=[Security.Principal.WindowsIdentity]::GetCurrent().User
$metadataNames=@('collector-started.json','collector-control.json','collector-ready.json','collector-stopping.json','collector-report.json')
$caseCount=0
$passed=$false

function Assert-Test([bool]$Condition,[string]$Message) {
    if (-not $Condition) { throw $Message }
}
function Assert-NoPending {
    Assert-Test (@(Get-ChildItem -LiteralPath $session -Filter 'metadata-*.tmp' -File -Force).Count -eq 0) 'Pending metadata remained.'
}
function Assert-ExpectedFailure([scriptblock]$Action,[string]$ExpectedMessage) {
    $actual=$null
    try { & $Action } catch { $actual=$_.Exception.Message }
    Assert-Test ($actual -ceq $ExpectedMessage) 'The expected fail-closed rejection did not occur.'
}

try {
    for ($directory=[IO.DirectoryInfo]::new($testParent);$null -ne $directory;$directory=$directory.Parent) {
        Assert-Test ($directory.Exists -and -not ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)) 'Test ancestors invalid.'
    }
    $rootAcl=Get-Acl -LiteralPath $testParent
    Assert-Test ($rootAcl.GetOwner([Security.Principal.SecurityIdentifier]).Equals($userSid)) 'Restricted test root owner changed.'
    $allowedSids=@($userSid.Value,'S-1-5-18','S-1-5-32-544')
    foreach ($rule in $rootAcl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])) {
        if ($rule.AccessControlType -eq [Security.AccessControl.AccessControlType]::Allow) {
            Assert-Test ($rule.IdentityReference.Value -cin $allowedSids) 'Test root grants unexpected access.'
        }
    }
    Assert-Test (-not (Test-Path -LiteralPath $session)) 'Test directory must be fresh.'
    $null=New-Item -ItemType Directory -Path $session
    $sessionAcl=Get-Acl -LiteralPath $session
    Assert-Test (-not $sessionAcl.AreAccessRulesProtected -and $sessionAcl.GetOwner([Security.Principal.SecurityIdentifier]).Equals($userSid)) 'Test directory did not inherit its restricted root.'
    foreach ($rule in $sessionAcl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])) {
        Assert-Test $rule.IsInherited 'Test directory has an unexpected explicit access rule.'
        if ($rule.AccessControlType -eq [Security.AccessControl.AccessControlType]::Allow) {
            Assert-Test ($rule.IdentityReference.Value -cin $allowedSids) 'Test directory grants unexpected access.'
        }
    }

    $recorder=Join-Path $PSScriptRoot 'Record-ProcmonLoginPathTrace.ps1'
    $tokens=$null; $errors=$null
    $ast=[Management.Automation.Language.Parser]::ParseFile($recorder,[ref]$tokens,[ref]$errors)
    Assert-Test (@($errors).Count -eq 0) 'Recorder could not be parsed.'
    $assignments=@($ast.FindAll({param($node)
        $node -is [Management.Automation.Language.AssignmentStatementAst] -and
        $node.Left -is [Management.Automation.Language.VariableExpressionAst] -and
        $node.Left.VariablePath.UserPath -ceq 'helperSource'
    },$true))
    Assert-Test ($assignments.Count -eq 1) 'Expected one literal helperSource assignment.'
    $literals=@($assignments[0].Right.FindAll({param($node)
        $node -is [Management.Automation.Language.StringConstantExpressionAst]
    },$true))
    Assert-Test ($literals.Count -eq 1) 'helperSource must be a single string literal.'
    $helperTokens=$null; $helperErrors=$null
    $helperAst=[Management.Automation.Language.Parser]::ParseInput($literals[0].Value,[ref]$helperTokens,[ref]$helperErrors)
    Assert-Test (@($helperErrors).Count -eq 0 -and $null -eq $helperAst.BeginBlock -and $null -eq $helperAst.ProcessBlock) 'Helper source parse failed.'
    $expectedFunctions=@('Assert-SessionFile','Assert-OwnedFile','Set-OwnedFile','Write-Metadata','Get-SessionSnapshot','Get-ProcmonInstances','Test-ExactProcess')
    Assert-Test (@($helperAst.EndBlock.Statements).Count -eq $expectedFunctions.Count) 'Unexpected helper statements.'
    foreach ($statement in $helperAst.EndBlock.Statements) {
        Assert-Test ($statement -is [Management.Automation.Language.FunctionDefinitionAst] -and $statement.Name -cin $expectedFunctions) 'Helper source contains executable top-level code.'
    }
    . ([ScriptBlock]::Create($literals[0].Value))

    $script:OriginalOwnerAssertion=(Get-Command Assert-OwnedFile -CommandType Function).ScriptBlock
    $script:InspectPending=$true
    $script:InjectOwnerFailure=$false
    $script:PendingSeen=0
    $script:PendingAccess=$null
    $script:ExpectedFinal=Join-Path $session 'collector-started.json'
    $value=[ordered]@{SyntheticOnly=$true;Token=[Guid]::NewGuid().ToString('N');Case='metadata-atomic-publication'}
    $script:ExpectedJson=$value | ConvertTo-Json -Depth 8
    function Assert-OwnedFile([string]$Path) {
        & $script:OriginalOwnerAssertion $Path
        if ([IO.Path]::GetFileName($Path) -cmatch '^metadata-[a-f0-9]{32}\.tmp$') {
            if ($script:InjectOwnerFailure) { throw 'Injected owner assertion failure.' }
            if ($script:InspectPending) {
                Assert-Test (-not [IO.File]::Exists($script:ExpectedFinal)) 'Final metadata appeared before validation.'
                Assert-Test ([IO.File]::ReadAllText($Path,[Text.Encoding]::UTF8) -ceq $script:ExpectedJson) 'Pending metadata was incomplete.'
                $script:PendingAccess=(Get-Acl -LiteralPath $Path).GetSecurityDescriptorSddlForm([Security.AccessControl.AccessControlSections]::Access)
                $script:PendingSeen++
            }
        }
    }

    # Observe the complete, closed pending file before the atomic publication.
    Write-Metadata 'collector-started.json' $value
    Assert-Test ($script:PendingSeen -eq 1 -and [IO.File]::Exists($script:ExpectedFinal)) 'Atomic publication was not observed.'
    Assert-Test ([IO.File]::ReadAllText($script:ExpectedFinal,[Text.Encoding]::UTF8) -ceq $script:ExpectedJson) 'Published JSON differs.'
    $published=Get-Content -LiteralPath $script:ExpectedFinal -Raw | ConvertFrom-Json
    Assert-Test ($published.SyntheticOnly -eq $true -and $published.Token -ceq $value.Token) 'Published JSON could not be read back.'
    Assert-NoPending
    $caseCount++

    $publishedAcl=Get-Acl -LiteralPath $script:ExpectedFinal
    Assert-Test ($publishedAcl.GetOwner([Security.Principal.SecurityIdentifier]).Equals($userSid)) 'Published owner differs.'
    Assert-Test ($publishedAcl.GetSecurityDescriptorSddlForm([Security.AccessControl.AccessControlSections]::Access) -ceq $script:PendingAccess) 'Atomic publication changed the DACL.'
    $caseCount++

    $script:InspectPending=$false
    $beforeHash=(Get-FileHash -LiteralPath $script:ExpectedFinal -Algorithm SHA256).Hash
    Assert-ExpectedFailure { Write-Metadata 'collector-started.json' @{SyntheticOnly=$true;Replacement=$true} } 'Metadata already exists.'
    Assert-Test ((Get-FileHash -LiteralPath $script:ExpectedFinal -Algorithm SHA256).Hash -ceq $beforeHash) 'Existing metadata was modified.'
    Assert-NoPending
    $caseCount++

    Assert-ExpectedFailure { Write-Metadata 'unapproved.json' @{SyntheticOnly=$true} } 'Invalid Procmon metadata target.'
    Assert-Test (-not [IO.File]::Exists((Join-Path $session 'unapproved.json'))) 'Unknown metadata was published.'
    Assert-NoPending
    $caseCount++

    $script:InjectOwnerFailure=$true
    try {
        Assert-ExpectedFailure { Write-Metadata 'collector-control.json' @{SyntheticOnly=$true;InjectedFailure=$true} } 'Injected owner assertion failure.'
    } finally { $script:InjectOwnerFailure=$false }
    Assert-Test (-not [IO.File]::Exists((Join-Path $session 'collector-control.json'))) 'Failed owner validation published a final file.'
    Assert-NoPending
    Assert-Test (@(Get-ChildItem -LiteralPath $session -Force).Count -eq 1) 'Failure left unexpected test output.'
    $caseCount++
    $passed=$true
} catch {
    $passed=$false
}
[pscustomobject]@{Passed=$passed;CaseCount=$caseCount;SyntheticOnly=$true;TestDirectory=$session} | ConvertTo-Json -Compress
if (-not $passed) { exit 1 }
