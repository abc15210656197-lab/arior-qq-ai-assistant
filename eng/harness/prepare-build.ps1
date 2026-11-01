param(
  [string]$Source = 'D:\QQAI-HarnessBuild\source-v1.19.4',
  [string]$Bun = 'D:\QQ-AI-Assistant\Toolchain\Bun\1.4.4\bun.exe',
  [string]$Output = 'D:\QQ-AI-Assistant\Toolchain\OpenCode\1.19.4-qqai.3\qqai-opencode.exe'
)
$ErrorActionPreference = 'Stop'
$buildRoot = [IO.Path]::GetFullPath('D:\QQAI-HarnessBuild').TrimEnd('\')
$sourcePath = [IO.Path]::GetFullPath($Source).TrimEnd('\')
if (-not $sourcePath.StartsWith($buildRoot + '\', [StringComparison]::OrdinalIgnoreCase)) {
  throw 'Source, node_modules, and Bun cache must be outside the managed runtime under D:\QQAI-HarnessBuild.'
}
$env:BUN_INSTALL_CACHE_DIR = Join-Path $buildRoot 'cache\bun'
$env:TEMP = Join-Path $buildRoot 'temp'
$env:TMP = $env:TEMP
New-Item -ItemType Directory -Force -Path $env:TEMP | Out-Null
if (-not (Test-Path -LiteralPath $sourcePath)) {
  git clone --filter=blob:none --no-checkout https://github.com/anomalyco/opencode.git $sourcePath
  if ($LASTEXITCODE -ne 0) { throw 'Clone failed' }
}
Push-Location -LiteralPath $sourcePath
try {
  git sparse-checkout init --cone
  git sparse-checkout set packages/core/src packages/llm/src packages/opencode/src packages/opencode/script packages/plugin/src packages/protocol/src packages/schema/src packages/script packages/sdk/js packages/server/src packages/tui packages/ui packages/codemode packages/effect-drizzle-sqlite packages/effect-sqlite-node packages/http-recorder patches
  git checkout 148842ef7cb1bc34192b3fff57d0f9721ab9c801
  if ($LASTEXITCODE -ne 0) { throw 'Pinned checkout failed' }
  $patch = Join-Path $PSScriptRoot 'qqai-private.patch'
  git apply --reverse --check $patch 2>$null
  if ($LASTEXITCODE -ne 0) {
    git apply --check $patch
    if ($LASTEXITCODE -ne 0) { throw 'Patch does not apply cleanly' }
    git apply $patch
    if ($LASTEXITCODE -ne 0) { throw 'Patch failed' }
  }
  & $Bun install --ignore-scripts --filter '@opencode-ai/core' --filter opencode --production
  if ($LASTEXITCODE -ne 0) { throw 'Dependency installation failed' }
  # Upstream lists core as a dev dependency although server imports it at runtime.
  $coreLink = Join-Path $sourcePath 'node_modules\@opencode-ai\core'
  if (-not (Test-Path -LiteralPath $coreLink)) {
    New-Item -ItemType Junction -Path $coreLink -Target (Join-Path $sourcePath 'packages\core') | Out-Null
  }
  & $Bun --no-env-file (Join-Path $PSScriptRoot 'build-headless.ts') $sourcePath $Output
  if ($LASTEXITCODE -ne 0) { throw 'Headless compilation failed' }
} finally {
  Pop-Location
}
