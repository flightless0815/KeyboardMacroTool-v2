# Verifies the config compatibility contract against real or synthetic data (docs/CONFIG-COMPAT.md).
#
# The contract has three promises this script checks on a real engine:
#   1. an OLD config (v1 macros.json) is migrated in memory, the result is written as the CURRENT shape
#      (v4: engine.json is an index + presets/<id>.json per preset), a snapshot of the old file is kept
#      under backups/, and the old file itself is NEVER modified;
#   2. a v3 document is upgraded structurally (version + shape only, macro fields untouched);
#   3. a CORRUPT config puts the engine into read-only mode: nothing written, nothing modified, and the
#      reason is reported (the old implementation silently replaced the config with an empty one and then
#      overwrote the user's file).
#
# ASCII-only on purpose: Windows PowerShell 5.1 reads BOM-less .ps1 files as ANSI.
#
# Usage:
#   powershell -File tools/verify-config-compat.ps1
#   powershell -File tools/verify-config-compat.ps1 -Source "$env:ProgramData\KeyboardMacroTool\macros.json"
#   powershell -File tools/verify-config-compat.ps1 -SkipRealConfig     # synthetic fixtures only

[CmdletBinding()]
param(
    [string] $Source = '',
    [string] $WorkRoot = '',
    [switch] $SkipRealConfig
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$engineExe = Join-Path $repoRoot 'src\Kmt.Engine\bin\Debug\net8.0-windows\Kmt.Engine.exe'
$harnessExe = Join-Path $repoRoot 'tests\Kmt.Stability.Harness\bin\Debug\net8.0-windows\Kmt.Stability.Harness.exe'

if ([string]::IsNullOrWhiteSpace($WorkRoot)) { $WorkRoot = Join-Path $repoRoot '.tooling\config-compat' }
if ([string]::IsNullOrWhiteSpace($Source)) { $Source = Join-Path $env:ProgramData 'KeyboardMacroTool\macros.json' }

foreach ($exe in @($engineExe, $harnessExe)) {
    if (-not (Test-Path $exe)) {
        Write-Host "[FAIL] not built: $exe" -ForegroundColor Red
        Write-Host "       run: powershell -File tools/dotnet.ps1 build KeyboardMacroTool.sln"
        exit 2
    }
}

$script:failures = 0

function Check([bool] $ok, [string] $what) {
    if ($ok) {
        Write-Host "  [PASS] $what"
    } else {
        Write-Host "  [FAIL] $what" -ForegroundColor Red
        $script:failures++
    }
}

function Run-Engine([string] $dir, [string] $profile, [int] $seconds) {
    $args = @('--no-tray', '--profile', $profile, '--config-dir', $dir,
              '--duration', "$seconds", '--heartbeat', '2', '--status-interval', '1')
    $process = Start-Process -FilePath $engineExe -ArgumentList $args -PassThru -WindowStyle Hidden
    if (-not $process.WaitForExit(($seconds + 30) * 1000)) {
        Stop-Process -Id $process.Id -Force
        throw "engine did not exit within $($seconds + 30)s"
    }
}

function Hash-Of([string] $path) { return (Get-FileHash $path -Algorithm SHA256).Hash }

function Read-Json([string] $path) { return (Get-Content $path -Raw -Encoding UTF8 | ConvertFrom-Json) }

# The v4 shape: engine.json is an INDEX (settings + presets[].file) and the macros live in the preset
# files. Asserting "version == 4" alone would pass even if the file still held the macros, so the index
# shape is checked explicitly - that is the whole point of the split (docs/CONFIG-COMPAT.md section 1).
function Get-PresetMacros([string] $dir) {
    $index = Read-Json (Join-Path $dir 'engine.json')
    $all = @()
    foreach ($preset in $index.presets) {
        $file = Join-Path $dir ($preset.file -replace '/', '\')
        if (-not (Test-Path $file)) { continue }
        $doc = Read-Json $file
        foreach ($app in $doc.apps) {
            foreach ($macro in $app.macros) { $all += $macro }
        }
    }
    return $all
}

# ---------------------------------------------------------------- case 1
Write-Host ""
Write-Host "########## case 1: v1 config -> migrate to v4 -> v1 untouched ##########"

if ((Test-Path $Source) -and -not $SkipRealConfig) {
    $case1 = Join-Path $WorkRoot 'real'
    if (Test-Path $case1) { Remove-Item $case1 -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $case1 | Out-Null
    Copy-Item $Source (Join-Path $case1 'macros.json')

    $sourceHash = Hash-Of (Join-Path $case1 'macros.json')
    $sourceSize = (Get-Item (Join-Path $case1 'macros.json')).Length
    Write-Host "  source: $Source"
    Write-Host "  copied: $sourceSize bytes, sha256 $($sourceHash.Substring(0,16))..."

    Run-Engine $case1 'realmigrate' 8

    $legacyAfter = Join-Path $case1 'macros.json'
    $engineConfig = Join-Path $case1 'engine.json'

    Check (Test-Path $engineConfig) 'engine.json was written'
    Check ((Hash-Of $legacyAfter) -eq $sourceHash) 'macros.json was NOT modified (hash unchanged)'
    if (Test-Path $engineConfig) {
        $index = Read-Json $engineConfig
        Write-Host "  engine.json version: $($index.version), presets: $($index.presets.Count)"
        Check ($index.version -eq 4) 'engine.json declares version 4 (current)'
        Check ($null -eq $index.macros) 'engine.json is an INDEX (no macros in it)'
        Check ($index.presets.Count -ge 1) 'the index lists at least one preset'
        Check (-not [string]::IsNullOrWhiteSpace($index.presets[0].file)) 'preset entries carry a file path'

        $macros = Get-PresetMacros $case1
        Write-Host "  migrated macros: $($macros.Count)"
        Check ($macros.Count -gt 0) 'at least one macro was migrated'
        $ids = $macros | ForEach-Object { $_.id }
        Check (($ids | Sort-Object -Unique).Count -eq $ids.Count) 'macro ids are unique'
        Check (Test-Path (Join-Path $case1 'presets')) 'presets\ directory exists'
    }

    $backups = Get-ChildItem (Join-Path $case1 'backups') -Filter 'macros-v1-*.json' -ErrorAction SilentlyContinue
    Check ($null -ne $backups -and $backups.Count -ge 1) 'a snapshot of the v1 file exists under backups/'

    Write-Host "  --- run again: must read engine.json and not migrate ---"
    Run-Engine $case1 'realmigrate2' 6
    $status2 = Read-Json (Join-Path $case1 'status.realmigrate2.json')
    Check ($status2.configSource -like '*engine.json') 'second run used engine.json'
    Check (-not $status2.configMigratedFromLegacy) 'second run did not migrate again'
    Check ((Hash-Of $legacyAfter) -eq $sourceHash) 'macros.json still untouched after the second run'
} else {
    Write-Host "  skipped (no real config at $Source, or -SkipRealConfig was given)"
}

# ---------------------------------------------------------------- case 2
Write-Host ""
Write-Host "########## case 2: v3 document -> structural upgrade, macros untouched ##########"

$case2 = Join-Path $WorkRoot 'v3'
if (Test-Path $case2) { Remove-Item $case2 -Recurse -Force }
New-Item -ItemType Directory -Force -Path $case2 | Out-Null

# A minimal v3 document: one preset, one default app set, two macros (one of them with parameters that
# only the plugin can interpret - the upgrade must NOT touch parameter values).
$v3 = @'
{
  "version": 3,
  "generator": "verify-config-compat",
  "presets": [
    { "id": "preset-default", "name": "compat", "apps": [
      { "id": "appset-default", "name": "default", "match": [], "isDefault": true, "macros": [
        { "id": "m1", "name": "typed text", "enabled": true,
          "trigger": { "mode": "all", "hotkey": "ctrl+alt+f10", "partialMatch": true },
          "action": { "id": "text", "parameters": { "text": "hello from v3" } } },
        { "id": "m2", "name": "legacy open_app", "enabled": true,
          "trigger": { "mode": "sequence", "hotkey": "ctrl+k+enter" },
          "action": { "id": "open_app", "parameters": { "path": "C:\\Windows\\notepad.exe", "args": "" } } }
      ] }
    ] }
  ],
  "settings": { "activePresetId": "preset-default" }
}
'@
Set-Content -Path (Join-Path $case2 'engine.json') -Value $v3 -Encoding UTF8
$v3Hash = Hash-Of (Join-Path $case2 'engine.json')

Run-Engine $case2 'v3upgrade' 6

$index2 = Read-Json (Join-Path $case2 'engine.json')
Check ($index2.version -eq 4) 'v3 was upgraded to version 4'
Check ($null -eq $index2.macros) 'the upgraded file is an index (macros moved to presets\)'
$macros2 = Get-PresetMacros $case2
Check ($macros2.Count -eq 2) "both macros survived the upgrade (found $($macros2.Count))"
$m1 = $macros2 | Where-Object { $_.id -eq 'm1' }
Check ($null -ne $m1 -and $m1.action.parameters.text -eq 'hello from v3') 'parameter values are untouched by the upgrade'
$backups2 = Get-ChildItem (Join-Path $case2 'backups') -Directory -ErrorAction SilentlyContinue
Check ($null -ne $backups2 -and $backups2.Count -ge 1) 'a pre-migration snapshot was kept under backups/'
Check ($null -eq $backups2 -or (Test-Path (Join-Path $backups2[0].FullName 'engine.json'))) 'the snapshot contains the pre-migration file'

Write-Host "  --- v3 file was rewritten in place (documented: the engine saves after upgrading) ---"
Write-Host "  original sha256: $($v3Hash.Substring(0,16))...; backups/ holds the pre-upgrade copy"

# ---------------------------------------------------------------- case 3
Write-Host ""
Write-Host "########## case 3: corrupt config -> read-only, nothing written ##########"

$case3 = Join-Path $WorkRoot 'corrupt'
if (Test-Path $case3) { Remove-Item $case3 -Recurse -Force }
New-Item -ItemType Directory -Force -Path $case3 | Out-Null
$corrupt = Join-Path $case3 'engine.json'
Set-Content -Path $corrupt -Value '{ "version": 4, "presets": [ { "id": "x", ' -Encoding UTF8 -NoNewline
$corruptHash = Hash-Of $corrupt

Run-Engine $case3 'corrupt' 6

$status = Read-Json (Join-Path $case3 'status.corrupt.json')
Write-Host "  configHealthy: $($status.configHealthy)"
Write-Host "  configError  : $($status.configError)"
Check (-not $status.configHealthy) 'engine reports the config as unhealthy'
Check (-not [string]::IsNullOrWhiteSpace($status.configError)) 'engine reports a config error message'
Check ((Hash-Of $corrupt) -eq $corruptHash) 'the corrupt config file was NOT overwritten'
Check (-not (Test-Path (Join-Path $case3 'backups'))) 'no backup was created (nothing was written)'

Write-Host ""
if ($script:failures -eq 0) {
    Write-Host "CONFIG-COMPAT: PASS" -ForegroundColor Green
    exit 0
}
Write-Host "CONFIG-COMPAT: FAIL ($script:failures check(s) failed)" -ForegroundColor Red
exit 1
