Set-StrictMode -Version Latest

function Get-NapCatLoginStagePatchSpec {
    [pscustomobject]@{
        PatchVersion = 'qqai-login-stages/v2'
        UpstreamVersion = '4.18.38'
        ArchiveBytes = 35884742L
        ArchiveSha256 = '735F2E633247DF3FFD6E8EE8B84D7039C315B2655F5807E5F0029F93D2C30016'
        SourceBytes = 3130951L
        SourceSha256 = 'F80E4BE3E8640369D23846CF3E8BCFD2A5B6DC5920F50D7AD733D7CCA18179E6'
        EffectiveBytes = 3132536L
        EffectiveSha256 = '14BCBF0B362BB3DA2FF791CFC30AC52E1AC985872D521A62D3A641D3E1F097A3'
        FileCount = 685
    }
}

function Get-NapCatLoginStagePatchRules {
    $bootstrap = @'
const __qqaiStageNamesV1 = new Set(["ShellStarting", "NativeBindingsReady", "LoginWaiting", "LoginConfirmed", "LoginAlreadyActive", "NtSessionStarting", "NtSessionReady", "CoreStarting", "CoreReady", "AdaptersStarting", "AdaptersReady", "AdaptersFailed", "StartupFailed"]);
let __qqaiStageSequenceV1 = 0;
let __qqaiStageOutputEnabledV1 = true;
let __qqaiStageOutputArmedV1 = false;
function __qqaiStageV1(stage) {
  try {
    const nonce = process.env.QQAI_LOGIN_STAGE_NONCE;
    if (!__qqaiStageOutputEnabledV1 || !__qqaiStageNamesV1.has(stage) || !/^[a-f0-9]{32}$/.test(nonce || "") || __qqaiStageSequenceV1 >= 256) return;
    if (!__qqaiStageOutputArmedV1) {
      process.stdout.on("error", () => { __qqaiStageOutputEnabledV1 = false; });
      __qqaiStageOutputArmedV1 = true;
    }
    process.stdout.write("__QQAI_LOGIN_STAGE_V1__:" + nonce + ":" + (++__qqaiStageSequenceV1) + ":" + stage + "\n");
  } catch { __qqaiStageOutputEnabledV1 = false; }
}
async function NL() {
  __qqaiStageV1("ShellStarting");
  console.log("NapCat Shell App Loading...");
'@
    $adapterOld = @'
    await n.initAdapters().catch((i) => this.context.logger.logError("初始化协议适配器失败", i));
'@
    $adapterNew = @'
    __qqaiStageV1("AdaptersStarting");
    let __qqaiAdapterReadyV1 = true;
    await n.initAdapters().catch((i) => {
      __qqaiAdapterReadyV1 = false;
      __qqaiStageV1("AdaptersFailed");
      return this.context.logger.logError("初始化协议适配器失败", i);
    });
    if (__qqaiAdapterReadyV1) __qqaiStageV1("AdaptersReady");
'@
    @(
        [pscustomobject]@{Name='bootstrap'; Old="async function NL() {`n  console.log(`"NapCat Shell App Loading...`"`);"; New=$bootstrap.Replace("`r`n","`n")},
        [pscustomobject]@{Name='native-bindings'; Old='await Ni.init(t.binaryPath, e), process.env.NAPCAT_DISABLE_PIPE'; New='await Ni.init(t.binaryPath, e), __qqaiStageV1("NativeBindingsReady"), process.env.NAPCAT_DISABLE_PIPE'},
        [pscustomobject]@{Name='login-await'; Old='  const S = await KAe(l, e, t, x, g);'; New="  __qqaiStageV1(`"LoginWaiting`"`);`n  const S = await KAe(l, e, t, x, g);`n  __qqaiStageV1(`"LoginConfirmed`"`);"},
        [pscustomobject]@{Name='login-already-active'; Old="  return c.onUserLoggedIn = (u) => {`n    const l ="; New="  return c.onUserLoggedIn = (u) => {`n    __qqaiStageV1(`"LoginAlreadyActive`"`);`n    const l ="},
        [pscustomobject]@{Name='login-confirmed-callback'; Old="  }, c.onQRCodeLoginSucceed = async (u) => {`n    o.isLogined"; New="  }, c.onQRCodeLoginSucceed = async (u) => {`n    __qqaiStageV1(`"LoginConfirmed`"`);`n    o.isLogined"},
        [pscustomobject]@{Name='nt-session'; Old='  await YAe(d, U, f);'; New="  __qqaiStageV1(`"NtSessionStarting`"`);`n  await YAe(d, U, f);`n  __qqaiStageV1(`"NtSessionReady`"`);"},
        [pscustomobject]@{Name='core'; Old='    await this.core.initCore();'; New="    __qqaiStageV1(`"CoreStarting`"`);`n    await this.core.initCore();`n    __qqaiStageV1(`"CoreReady`"`);"},
        [pscustomobject]@{Name='adapters'; Old=$adapterOld.Replace("`r`n","`n"); New=$adapterNew.Replace("`r`n","`n")},
        [pscustomobject]@{Name='startup-failed'; Old="p2e().catch((t) => {`n  en.logError"; New="p2e().catch((t) => {`n  __qqaiStageV1(`"StartupFailed`"`);`n  en.logError"}
    )
}

function Invoke-NapCatLoginStageLiteralPatch {
    param([Parameter(Mandatory)][string]$Source, [Parameter(Mandatory)][object[]]$Rules)
    $result = $Source
    foreach ($rule in $Rules) {
        if ([string]::IsNullOrEmpty($rule.Old) -or [string]::IsNullOrEmpty($rule.New)) { throw 'Empty patch anchor.' }
        $first = $result.IndexOf([string]$rule.Old, [StringComparison]::Ordinal)
        if ($first -lt 0 -or $result.IndexOf([string]$rule.Old, $first + $rule.Old.Length, [StringComparison]::Ordinal) -ge 0) {
            throw "Expected exactly one pinned patch anchor: $($rule.Name)"
        }
        $result = $result.Substring(0,$first) + $rule.New + $result.Substring($first + $rule.Old.Length)
    }
    $result
}

function ConvertTo-NapCatLoginStageSource {
    param([Parameter(Mandatory)][byte[]]$SourceBytes)
    $spec = Get-NapCatLoginStagePatchSpec
    $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($SourceBytes))
    if ($SourceBytes.Length -ne $spec.SourceBytes -or $hash -cne $spec.SourceSha256) { throw 'The source is not the fixed upstream NapCat module.' }
    $encoding = [Text.UTF8Encoding]::new($false,$true)
    $source = $encoding.GetString($SourceBytes)
    if ($source.Contains('__qqaiStageV1') -or $source.Contains("`r")) { throw 'Unexpected upstream source shape.' }
    $patched = Invoke-NapCatLoginStageLiteralPatch -Source $source -Rules @(Get-NapCatLoginStagePatchRules)
    $bytes = $encoding.GetBytes($patched)
    $postHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))
    if ($bytes.Length -ne $spec.EffectiveBytes -or $postHash -cne $spec.EffectiveSha256) { throw 'The derived module does not match the reviewed patch digest.' }
    ,$bytes
}

Export-ModuleMember -Function Get-NapCatLoginStagePatchSpec,Get-NapCatLoginStagePatchRules,Invoke-NapCatLoginStageLiteralPatch,ConvertTo-NapCatLoginStageSource
