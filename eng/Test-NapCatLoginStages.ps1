[CmdletBinding()]
param([string]$PinnedModulePath = 'D:\QQ-AI-Assistant\ThirdParty\NapCat\4.18.38\bundle\napcat.mjs')

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'NapCatLoginStagePatch.psm1') -Force
$script:checks = 0
function Assert-StageSynthetic([bool]$Value) {
    if (-not $Value) { throw 'Login stage synthetic assertion failed.' }
    $script:checks++
}
function Assert-StageSyntheticThrows([scriptblock]$Action) {
    $threw = $false
    try { & $Action | Out-Null } catch { $threw = $true }
    Assert-StageSynthetic $threw
}
$rule = [pscustomobject]@{Name='synthetic';Old='anchor';New='replacement'}
Assert-StageSynthetic ((Invoke-NapCatLoginStageLiteralPatch 'before-anchor-after' @($rule)) -ceq 'before-replacement-after')
Assert-StageSyntheticThrows { Invoke-NapCatLoginStageLiteralPatch 'missing' @($rule) }
Assert-StageSyntheticThrows { Invoke-NapCatLoginStageLiteralPatch 'anchor anchor' @($rule) }
Assert-StageSyntheticThrows { Invoke-NapCatLoginStageLiteralPatch 'x' @([pscustomobject]@{Name='empty';Old='';New='x'}) }
Assert-StageSyntheticThrows { ConvertTo-NapCatLoginStageSource ([byte[]]@(1,2,3)) }
$rules = @(Get-NapCatLoginStagePatchRules)
Assert-StageSynthetic ($rules.Count -eq 9)
$spec = Get-NapCatLoginStagePatchSpec
$source = [IO.File]::ReadAllBytes($PinnedModulePath)
$patched = ConvertTo-NapCatLoginStageSource $source
Assert-StageSynthetic ($patched.Length -eq $spec.EffectiveBytes)
Assert-StageSynthetic ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($patched)) -ceq $spec.EffectiveSha256)
$tampered = [byte[]]$source.Clone()
$tampered[0] = $tampered[0] -bxor 1
Assert-StageSyntheticThrows { ConvertTo-NapCatLoginStageSource $tampered }

# Extract inventory-only functions, never invoke or dot-source the preparation script.
$tokens = $null; $parseErrors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot 'Prepare-NapCatLoginStages.ps1'),[ref]$tokens,[ref]$parseErrors)
Assert-StageSynthetic (@($parseErrors).Count -eq 0)
$pureText = foreach ($name in @('Get-EntryMap','Assert-InventoryEqual','Assert-StageBatchVolume')) {
    $matches = @($ast.FindAll({param($item) $item -is [Management.Automation.Language.FunctionDefinitionAst] -and $item.Name -ceq $name},$false))
    Assert-StageSynthetic ($matches.Count -eq 1)
    $matches[0].Extent.Text
}
. ([scriptblock]::Create(($pureText -join "`n")))
$syntheticEntries = @(for ($index=0; $index -lt 685; $index++) {
    [pscustomobject]@{Path="synthetic\$index.dat";Bytes=1L;Sha256=('A'*64)}
})
Assert-InventoryEqual $syntheticEntries $syntheticEntries
Assert-StageSynthetic $true
Assert-StageSyntheticThrows { Get-EntryMap @([pscustomobject]@{Path='..\escape';Bytes=1L;Sha256=('A'*64)}) }
Assert-StageSyntheticThrows { Get-EntryMap @([pscustomobject]@{Path='D:\absolute';Bytes=1L;Sha256=('A'*64)}) }
Assert-StageSyntheticThrows { Get-EntryMap @([pscustomobject]@{Path='same';Bytes=1L;Sha256=('A'*64)},[pscustomobject]@{Path='SAME';Bytes=1L;Sha256=('A'*64)}) }
Assert-StageSyntheticThrows { Assert-InventoryEqual $syntheticEntries $syntheticEntries[0..683] }
$changedEntries = $syntheticEntries.Clone()
$changedEntries[684] = [pscustomobject]@{Path='synthetic\684.dat';Bytes=2L;Sha256=('A'*64)}
Assert-StageSyntheticThrows { Assert-InventoryEqual $syntheticEntries $changedEntries }
$script:volumeChecks = [Collections.Generic.List[int]]::new()
function Assert-StageVolume { $script:volumeChecks.Add($script:currentCount) }
for ($script:currentCount=0; $script:currentCount -le 685; $script:currentCount++) {
    Assert-StageBatchVolume $script:currentCount
}
$script:currentCount = 685
Assert-StageBatchVolume 685 -Final
Assert-StageSynthetic ($script:volumeChecks[0] -eq 0 -and $script:volumeChecks[$script:volumeChecks.Count-1] -eq 685)
for ($index=1; $index -lt $script:volumeChecks.Count; $index++) {
    Assert-StageSynthetic (($script:volumeChecks[$index] - $script:volumeChecks[$index-1]) -le 32)
}
Assert-StageSyntheticThrows { Assert-StageBatchVolume -1 }
$helper = $rules[0].New.Substring(0,$rules[0].New.IndexOf('async function NL()', [StringComparison]::Ordinal))
$helperJson = ConvertTo-Json -InputObject $helper -Compress
$adapterJson = ConvertTo-Json -InputObject ([string]$rules[7].New) -Compress
$javascript = @'
const assert = require('node:assert/strict');
const vm = require('node:vm');
const {EventEmitter} = require('node:events');
const helper = __HELPER__;
const adapter = __ADAPTER__;
const nonce = '0123456789abcdef0123456789abcdef';
function make(value, failWrite = false, asyncError = false) {
  const frames = [];
  const output = new EventEmitter();
  output.write = (frame) => {if(failWrite) throw Error('synthetic'); frames.push(frame); if(asyncError) queueMicrotask(()=>output.emit('error',Error('synthetic-async-error')));};
  const context = vm.createContext({process: {env: {QQAI_LOGIN_STAGE_NONCE: value}, stdout: output}, providerAlive: 0});
  vm.runInContext(helper, context);
  return {context, frames, output};
}
(async () => {
  const valid = make(nonce);
  vm.runInContext('__qqaiStageV1("ShellStarting"); __qqaiStageV1("unknown-sensitive-value"); __qqaiStageV1("LoginConfirmed");',valid.context);
  assert.deepEqual(valid.frames, [`__QQAI_LOGIN_STAGE_V1__:${nonce}:1:ShellStarting\n`,`__QQAI_LOGIN_STAGE_V1__:${nonce}:2:LoginConfirmed\n`]);
  assert.equal(valid.output.listenerCount('error'),1);
  const invalid = make('invalid-sensitive-value');
  vm.runInContext('__qqaiStageV1("ShellStarting")',invalid.context);
  assert.equal(invalid.frames.length,0);
  const missing = make(undefined);
  vm.runInContext('__qqaiStageV1("ShellStarting")',missing.context);
  assert.equal(missing.frames.length,0);
  const full = make(nonce);
  vm.runInContext('for(let n=0;n<300;n++) __qqaiStageV1("NativeBindingsReady");',full.context);
  assert.equal(full.frames.length,256);
  for (let n=0;n<full.frames.length;n++) {
    assert.ok(Buffer.byteLength(full.frames[n]) <= 160);
    assert.equal(full.frames[n],`__QQAI_LOGIN_STAGE_V1__:${nonce}:${n+1}:NativeBindingsReady\n`);
  }
  const broken = make(nonce,true);
  assert.doesNotThrow(() => vm.runInContext('__qqaiStageV1("ShellStarting")',broken.context));
  const asynchronous = make(nonce,false,true);
  vm.runInContext('__qqaiStageV1("ShellStarting"); providerAlive++;',asynchronous.context);
  await new Promise(resolve=>setImmediate(resolve));
  vm.runInContext('__qqaiStageV1("CoreReady"); providerAlive++;',asynchronous.context);
  assert.equal(asynchronous.context.providerAlive,2);
  assert.equal(asynchronous.frames.length,1);
  assert.equal(asynchronous.output.listenerCount('error'),1);
  const AsyncFunction=Object.getPrototypeOf(async function(){}).constructor;
  const run = new AsyncFunction('n','__qqaiStageV1',adapter);
  const successStages = [];
  const receiver = {context:{logger:{logError(){throw Error('unexpected');}}}};
  await run.call(receiver,{initAdapters:async()=>undefined},stage=>successStages.push(stage));
  assert.deepEqual(successStages,['AdaptersStarting','AdaptersReady']);
  const failureStages = [], logged = [];
  const secret = Error('synthetic-not-a-stage');
  await run.call({context:{logger:{logError(...args){logged.push(args);return 17;}}}}, {initAdapters:async()=>{throw secret;}},stage=>failureStages.push(stage));
  assert.deepEqual(failureStages,['AdaptersStarting','AdaptersFailed']);
  assert.equal(logged.length,1);
  assert.equal(logged[0][1],secret);
  assert.ok(!JSON.stringify(failureStages).includes(secret.message));
  process.stdout.write('Node synthetic stage checks passed.\n');
})().catch(()=>{process.exitCode=1;});
'@
$javascript = $javascript.Replace('__HELPER__',$helperJson).Replace('__ADAPTER__',$adapterJson)
$node = (Get-Command node -ErrorAction Stop).Source
$start = [Diagnostics.ProcessStartInfo]::new($node)
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.RedirectStandardOutput = $true
$start.RedirectStandardError = $true
$start.ArgumentList.Add('-e')
$start.ArgumentList.Add($javascript)
[void]$start.Environment.Remove('NODE_OPTIONS')
[void]$start.Environment.Remove('NODE_COMPILE_CACHE')
$process = [Diagnostics.Process]::new()
$process.StartInfo = $start
try {
    if (-not $process.Start()) { throw 'Node synthetic check did not start.' }
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    if (-not $process.WaitForExit(10000)) { $process.Kill(); throw 'Node synthetic check exceeded its local bound.' }
    if ($process.ExitCode -ne 0 -or $stdout.GetAwaiter().GetResult() -cne "Node synthetic stage checks passed.`n") { throw 'Node synthetic stage checks failed.' }
    [void]$stderr.GetAwaiter().GetResult()
} finally { $process.Dispose() }
Assert-StageSynthetic $true
[pscustomobject]@{Passed=$true;PowerShellChecks=$script:checks;NodeStageChecks=$true;QQStarted=$false;
    SourceModified=$false;MessagesRead=$false;PatchSha256=$spec.EffectiveSha256} | ConvertTo-Json -Compress
