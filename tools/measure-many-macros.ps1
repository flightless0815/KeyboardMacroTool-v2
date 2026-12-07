# Measures trigger latency against a configurable number of macros.
#
# Answers the question "will hundreds of macros make it lag?" by injecting a fixed number of chords
# and reporting the callback latency histogram, for whatever macro count you ask for.
#
# It builds its own config: the real macros (optional) plus N sequence macros that share one held
# prefix - that is the shape that actually costs time per keystroke, because pressing a shared
# modifier makes the engine scan every one of them.
#
# ASCII-only on purpose: Windows PowerShell 5.1 reads BOM-less .ps1 files as ANSI.
#
# Usage:
#   powershell -File tools\measure-many-macros.ps1 -PrefixMacros 6
#   powershell -File tools\measure-many-macros.ps1 -PrefixMacros 100
#   powershell -File tools\measure-many-macros.ps1 -PrefixMacros 500 -Count 2000
#   powershell -File tools\measure-many-macros.ps1 -IncludeRealConfig      # also load the real macros

[CmdletBinding()]
param(
    [int] $PrefixMacros = 100,
    [int] $Count = 1000,
    [int] $Gap = 20,
    [int] $Hold = 4,
    [string] $WorkDir = '',
    # The chord to inject. Default ctrl+alt+f9 is unrelated to the generated macros; pass one of the
    # shared-prefix hotkeys (win+Lshift+copilot+a+a) to measure the expensive path: pressing a shared
    # modifier then forces the engine to scan every macro that shares that prefix.
    [string] $Hotkey = 'ctrl+alt+f9',
    [switch] $IncludeRealConfig,
    [switch] $KeepConfig
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$engineExe = Join-Path $repoRoot 'src\Kmt.Engine\bin\Debug\net8.0-windows\Kmt.Engine.exe'
$harnessExe = Join-Path $repoRoot 'tests\Kmt.Stability.Harness\bin\Debug\net8.0-windows\Kmt.Stability.Harness.exe'

if ([string]::IsNullOrWhiteSpace($WorkDir)) { $WorkDir = Join-Path $repoRoot '.tooling\measure' }

foreach ($exe in @($engineExe, $harnessExe)) {
    if (-not (Test-Path $exe)) {
        Write-Host "[FAIL] not built: $exe" -ForegroundColor Red
        Write-Host "       run: powershell -File tools/dotnet.ps1 build KeyboardMacroTool.sln"
        exit 2
    }
}

# ---------------------------------------------------------------- build the fixture config
$fixtureDir = Join-Path $WorkDir "macros-$PrefixMacros"
if (Test-Path $fixtureDir) { Remove-Item $fixtureDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $fixtureDir | Out-Null

$soakConfig = Join-Path $PSScriptRoot 'soak-config.ps1'
if ($IncludeRealConfig) {
    & (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe') -NoProfile -ExecutionPolicy Bypass -File $soakConfig -Target $fixtureDir -NoLetterMacros -PrefixMacros $PrefixMacros | Out-Null
} else {
    # An empty base config in its own directory: soak-config.ps1 copies the source onto the target,
    # and copying a file onto itself fails.
    $emptyDir = Join-Path $WorkDir 'empty'
    if (Test-Path $emptyDir) { Remove-Item $emptyDir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $emptyDir | Out-Null
    $empty = [pscustomobject]@{ version = 2; generator = 'measure'; macros = @() }
    ($empty | ConvertTo-Json -Depth 6) | Set-Content (Join-Path $emptyDir 'engine.json') -Encoding UTF8

    & (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe') -NoProfile -ExecutionPolicy Bypass -File $soakConfig -SourceDir $emptyDir -Target $fixtureDir -NoLetterMacros -PrefixMacros $PrefixMacros | Out-Null
}

# add the chord we actually inject
$doc = Get-Content (Join-Path $fixtureDir 'engine.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$doc.macros += [pscustomobject]@{
    id      = 'measure-chord'
    name    = 'measure-chord'
    enabled = $true
    trigger = [pscustomobject]@{
        mode = 'all'; hotkey = 'ctrl+alt+f9'; partialMatch = $false
        blockOriginal = $false; sequenceTimeoutMs = 3000
    }
    action  = [pscustomobject]@{ id = 'text'; parameters = [pscustomobject]@{ text = '' } }
}
($doc | ConvertTo-Json -Depth 8) | Set-Content (Join-Path $fixtureDir 'engine.json') -Encoding UTF8

$statusFile = Join-Path $fixtureDir 'status.measure.json'
if (Test-Path $statusFile) { Remove-Item $statusFile -Force }

# ---------------------------------------------------------------- run
$args = @('--no-tray', '--profile', 'measure', '--config-dir', $fixtureDir,
          '--allow-injected', '--status-interval', '1', '--duration', '600')
# A Windows-subsystem exe is not waited for by the call operator.
$engine = Start-Process -FilePath $engineExe -ArgumentList $args -PassThru -WindowStyle Hidden
Start-Sleep -Seconds 4

if ($engine.HasExited) {
    Write-Host "[FAIL] engine exited immediately with code $($engine.ExitCode)" -ForegroundColor Red
    exit 4
}

$status = Get-Content $statusFile -Raw -Encoding UTF8 | ConvertFrom-Json
Write-Host "macros in config : $($status.macroCount)"
Write-Host "macros compiled  : $($status.compiledMacroCount)"
Write-Host ""

$exit = 0
try {
    & $harnessExe stress --config-dir $fixtureDir --profile measure --count $Count --gap $Gap --hold $Hold --hotkey $Hotkey --timeout 60
    $exit = $LASTEXITCODE
}
finally {
    if (-not $engine.HasExited) {
        $engine.CloseMainWindow() | Out-Null
        Start-Sleep -Seconds 1
        if (-not $engine.HasExited) { Stop-Process -Id $engine.Id -Force }
    }
    if (-not $KeepConfig) { } # keep the fixture for inspection; it is small
}

Write-Host ""
Write-Host "summary: $($status.macroCount) macros, $Count injections, harness exit $exit"
exit $exit
