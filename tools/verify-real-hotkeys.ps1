# Verifies that EVERY enabled macro in a config actually fires when its hotkey is injected.
#
# This is the end-to-end check that matters most for a rewrite: "do my real hotkeys work now?"
# It drives sequence-style hotkeys the way they are really used (hold the modifiers, then type the
# step keys) and all-pressed hotkeys as simultaneous chords.
#
# ASCII-only on purpose: Windows PowerShell 5.1 reads BOM-less .ps1 files as ANSI.
#
# Usage:
#   powershell -File tools/verify-real-hotkeys.ps1 -ConfigDir .tooling\config-compat\real
#   powershell -File tools/verify-real-hotkeys.ps1 -ConfigDir "$env:ProgramData\KeyboardMacroTool" -Count 20

[CmdletBinding()]
param(
    [string] $ConfigDir = '',
    [int] $Count = 10,
    [int] $Gap = 20,
    [int] $Hold = 4,
    [string] $Profile = 'hotkeys',
    [int] $EngineSeconds = 300,
    [int] $TraceKeys = 0
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$engineExe = Join-Path $repoRoot 'src\Kmt.Engine\bin\Debug\net8.0-windows\Kmt.Engine.exe'
$harnessExe = Join-Path $repoRoot 'tests\Kmt.Stability.Harness\bin\Debug\net8.0-windows\Kmt.Stability.Harness.exe'

if ([string]::IsNullOrWhiteSpace($ConfigDir)) {
    $ConfigDir = Join-Path $repoRoot '.tooling\config-compat\real'
}

foreach ($exe in @($engineExe, $harnessExe)) {
    if (-not (Test-Path $exe)) {
        Write-Host "[FAIL] not built: $exe" -ForegroundColor Red
        Write-Host "       run: powershell -File tools/dotnet.ps1 build KeyboardMacroTool.sln"
        exit 2
    }
}

# The engine reads engine.json, or migrates macros.json on the fly; read whichever exists.
$configFile = Join-Path $ConfigDir 'engine.json'
if (-not (Test-Path $configFile)) {
    $legacy = Join-Path $ConfigDir 'macros.json'
    if (-not (Test-Path $legacy)) {
        Write-Host "[FAIL] no engine.json or macros.json under $ConfigDir" -ForegroundColor Red
        exit 2
    }
    Write-Host "note: only macros.json found; the engine will migrate it in memory (v1 file stays untouched)"
    Write-Host "      run tools/verify-config-compat.ps1 first if you want a migrated engine.json on disk"
    exit 2
}

$config = Get-Content $configFile -Raw -Encoding UTF8 | ConvertFrom-Json
$macros = @($config.macros | Where-Object { $_.enabled })
Write-Host "config: $configFile"
Write-Host "enabled macros: $($macros.Count)"
Write-Host ""

$statusFile = Join-Path $ConfigDir "status.$Profile.json"
if (Test-Path $statusFile) { Remove-Item $statusFile -Force }

$engineArgs = @('--no-tray', '--profile', $Profile, '--config-dir', $ConfigDir,
                '--allow-injected', '--status-interval', '1', '--duration', "$EngineSeconds")
if ($TraceKeys -gt 0) { $engineArgs += @('--log-keys', "$TraceKeys") }
# A Windows-subsystem exe is not waited for by the call operator; Start-Process keeps the handle.
$engine = Start-Process -FilePath $engineExe -ArgumentList $engineArgs -PassThru -WindowStyle Hidden
Start-Sleep -Seconds 4

if ($engine.HasExited) {
    Write-Host "[FAIL] engine exited immediately with code $($engine.ExitCode)" -ForegroundColor Red
    exit 4
}

$failures = 0
try {
    foreach ($macro in $macros) {
        $hotkey = $macro.trigger.hotkey
        $mode = $macro.trigger.mode
        Write-Host "----- $($macro.id)  $($macro.name)  [$mode]  $hotkey"

        # Print the harness output verbatim: this script must stay ASCII-only, so it cannot match on
        # the harness's Chinese output. Reformat only the ASCII part we care about.
        $output = & $harnessExe stress --config-dir $ConfigDir --profile $Profile --count $Count --gap $Gap --hold $Hold --hotkey $hotkey --relaxed --timeout 30
        $exit = $LASTEXITCODE
        $output | ForEach-Object { Write-Host "  $_" }
        Write-Host "  harness exit: $exit"
        if ($exit -ne 0) { $failures++ }
    }
}
finally {
    Write-Host ""
    Write-Host "===== final report ====="
    & $harnessExe report --config-dir $ConfigDir --profile $Profile

    if ($TraceKeys -gt 0) {
        Write-Host ""
        Write-Host "===== raw key codes seen by the hook (KEY_TRACE) ====="
        $logDir = Join-Path $ConfigDir 'logs'
        $log = Get-ChildItem $logDir -Filter 'engine-*.log' -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTime -Descending | Select-Object -First 1
        if ($log) {
            Get-Content $log.FullName -Encoding UTF8 | Where-Object { $_ -match 'KEY_TRACE' } |
                Select-Object -Last 80 | ForEach-Object { Write-Host "  $_" }
        }
    }

    if (-not $engine.HasExited) {
        $engine.CloseMainWindow() | Out-Null
        Start-Sleep -Seconds 1
        if (-not $engine.HasExited) { Stop-Process -Id $engine.Id -Force }
    }
}

Write-Host ""
if ($failures -eq 0) {
    Write-Host "REAL-HOTKEYS: PASS ($($macros.Count) macro(s) fired as configured)" -ForegroundColor Green
    exit 0
}
Write-Host "REAL-HOTKEYS: FAIL ($failures of $($macros.Count) macro(s) did not fire)" -ForegroundColor Red
exit 1
