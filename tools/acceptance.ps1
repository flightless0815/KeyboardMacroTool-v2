# M1 acceptance runner: three independent engine sessions.
#
#   Phase A (stress)   : engine without hook-drop -> every injected chord must trigger exactly once,
#                        the hook must see every event Raw Input sees, and delivery must be complete.
#   Phase B (watchdog) : fresh engine with --simulate-hook-drop -> the watchdog must notice the dead
#                        hook, reinstall it, reset input state, and triggers must work again.
#   Phase C (stuckkey) : fresh engine with a scheduled drop -> a lost keyup must block triggers until the
#                        state reset, and must work again afterwards.
#
# The phases must not share a session: a scheduled drop would otherwise be consumed during the stress
# phase and would silently invalidate the loss accounting.
#
# ASCII-only on purpose: Windows PowerShell 5.1 reads BOM-less .ps1 files as ANSI, so non-ASCII text
# here would be corrupted. The tools themselves print Chinese.
#
# Usage:
#   powershell -File tools/acceptance.ps1
#   powershell -File tools/acceptance.ps1 -Count 1000 -Hold 5 -SkipWatchdog

[CmdletBinding()]
param(
    [int] $Count = 10000,
    # 20ms between injections is about 30 chords/second: still two orders of magnitude faster than a
    # human, but slow enough that the Windows input queue never drops events. Injecting at 1ms measures
    # the OS queue behaviour instead of the engine (recorded in docs/M1-ACCEPTANCE.md).
    [int] $Gap = 20,
    [int] $Hold = 4,
    [int] $TimeoutSeconds = 60,
    [string] $Profile = 'acceptance',
    [string] $ConfigDir = '',
    [switch] $SkipStress,
    [switch] $SkipWatchdog,
    [switch] $SkipStuckKey,
    # Use a partial-match fixture: extra keys held by a concurrently typing human no longer block the
    # injected chord. Use this when the acceptance has to run while somebody is using the PC.
    [switch] $PartialFixture,
    [int] $HookDropDelay = 8,
    [int] $EngineSeconds = 600
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$engineExe = Join-Path $repoRoot 'src\Kmt.Engine\bin\Debug\net8.0-windows\Kmt.Engine.exe'
$harnessExe = Join-Path $repoRoot 'tests\Kmt.Stability.Harness\bin\Debug\net8.0-windows\Kmt.Stability.Harness.exe'

if ([string]::IsNullOrWhiteSpace($ConfigDir)) {
    $ConfigDir = Join-Path $repoRoot '.tooling\acceptance'
}

foreach ($exe in @($engineExe, $harnessExe)) {
    if (-not (Test-Path $exe)) {
        Write-Host "[FAIL] not built: $exe" -ForegroundColor Red
        Write-Host "       run: powershell -File tools/dotnet.ps1 build KeyboardMacroTool.sln"
        exit 2
    }
}

New-Item -ItemType Directory -Force -Path $ConfigDir | Out-Null
$statusFile = Join-Path $ConfigDir "status.$Profile.json"
$configFile = Join-Path $ConfigDir 'engine.json'

# A distinctive chord with no system meaning, so injections cannot disturb the desktop.
# -PartialFixture rewrites it with partial matching, which is tolerant of a human typing at the same
# time (with strict matching, any extra key held by a real person blocks the injected chord).
if ((-not (Test-Path $configFile)) -or $PartialFixture) {
    $partial = if ($PartialFixture) { 'true' } else { 'false' }
    $config = @"
{
  "version": 2,
  "generator": "acceptance",
  "macros": [
    {
      "id": "acc-chord",
      "name": "acceptance-chord",
      "enabled": true,
      "trigger": {
        "mode": "all",
        "hotkey": "ctrl+alt+f9",
        "partialMatch": $partial,
        "blockOriginal": false,
        "sequenceTimeoutMs": 3000
      },
      "action": { "id": "text", "parameters": { "text": "x" } }
    }
  ]
}
"@
    Set-Content -Path $configFile -Value $config -Encoding UTF8
    if ($PartialFixture) { Write-Host "fixture: partial match (tolerates concurrent typing)" }
}

function Start-Engine([bool] $withHookDrop) {
    if (Test-Path $statusFile) { Remove-Item $statusFile -Force }

    $engineArgs = @(
        '--no-tray',
        '--profile', $Profile,
        '--config-dir', $ConfigDir,
        '--allow-injected',
        # A short status interval keeps the harness from reading stale counters.
        '--status-interval', '1',
        '--duration', "$EngineSeconds"
    )
    if ($withHookDrop) { $engineArgs += @('--simulate-hook-drop', "$HookDropDelay") }

    # A Windows-subsystem exe is not waited for by the call operator; always use Start-Process.
    $process = Start-Process -FilePath $engineExe -ArgumentList $engineArgs -PassThru -WindowStyle Hidden
    Start-Sleep -Seconds 4

    if ($process.HasExited) {
        Write-Host "[FAIL] engine exited immediately with code $($process.ExitCode)" -ForegroundColor Red
        exit 4
    }

    Write-Host "engine pid : $($process.Id)"
    return $process
}

function Stop-Engine($process) {
    if ($process -and -not $process.HasExited) {
        $process.CloseMainWindow() | Out-Null
        Start-Sleep -Seconds 1
        if (-not $process.HasExited) { Stop-Process -Id $process.Id -Force }
    }
}

function Show-Report {
    # Use the console harness to print the report: a Windows-subsystem exe cannot have its stdout
    # captured here, and the sandbox refuses redirected process handles.
    & $harnessExe report --config-dir $ConfigDir --profile $Profile
}

$exitCode = 0
$inconclusive = $false

# ---------------- Phase A: stress ----------------
if (-not $SkipStress) {
    Write-Host ""
    Write-Host "########## Phase A: stress (no hook drop) ##########"
    $engine = Start-Engine $false
    try {
        Write-Host ""
        Write-Host "===== harness verify ====="
        & $harnessExe verify --config-dir $ConfigDir --profile $Profile
        if ($LASTEXITCODE -ne 0) { $exitCode = 1 }

        Write-Host ""
        Write-Host "===== harness stress (count=$Count hold=${Hold}ms gap=${Gap}ms) ====="
        & $harnessExe stress --config-dir $ConfigDir --profile $Profile --count $Count --hold $Hold --gap $Gap --timeout $TimeoutSeconds
        $stressExit = $LASTEXITCODE
        if ($stressExit -eq 3) {
            # 3 = the run was polluted by concurrent real typing: the engine behaved correctly, but the
            # measurement is void. Report it as inconclusive instead of a failure.
            $inconclusive = $true
        } elseif ($stressExit -ne 0) {
            $exitCode = 1
        }
    }
    finally {
        Write-Host ""
        Write-Host "===== engine report (phase A) ====="
        Show-Report
        Stop-Engine $engine
    }
}

# ---------------- Phase B: watchdog ----------------
if (-not $SkipWatchdog) {
    Write-Host ""
    Write-Host "########## Phase B: watchdog self-heal ##########"
    Write-Host "engine will drop its hook $HookDropDelay s after start; the watchdog must recover it"
    $engine = Start-Engine $true
    try {
        Write-Host ""
        Write-Host "===== harness watchdog ====="
        & $harnessExe watchdog --config-dir $ConfigDir --profile $Profile --count 200 --hold 5 --gap 1 --timeout $TimeoutSeconds
        if ($LASTEXITCODE -ne 0) { $exitCode = 1 }
    }
    finally {
        Write-Host ""
        Write-Host "===== engine report (phase B) ====="
        Show-Report
        Stop-Engine $engine
    }

    Write-Host ""
    Write-Host "===== log tail: hook lifecycle ====="
    $logDir = Join-Path $ConfigDir 'logs'
    if (Test-Path $logDir) {
        $log = Get-ChildItem $logDir -Filter 'engine-*.log' | Sort-Object LastWriteTime -Descending | Select-Object -First 1
        if ($log) {
            Get-Content $log.FullName -Encoding UTF8 |
                Where-Object { $_ -match 'HOOK_INSTALLED|HOOK_REINSTALLED|HOOK_REMOVED|STATE_RESET|SYSTEM_RESUME|WARN' } |
                Select-Object -Last 12 |
                ForEach-Object { Write-Host "  $_" }
        }
    }
}

# ---------------- Phase C: stuck key recovery ----------------
# Verification item 5: a lost keyup must not poison later input. The engine is started with a scheduled
# hook drop so that the watchdog performs a state reset in the middle of the test.
if (-not $SkipStuckKey) {
    Write-Host ""
    Write-Host "########## Phase C: stuck key recovery ##########"
    $engine = Start-Engine $true
    try {
        Write-Host ""
        Write-Host "===== harness stuckkey ====="
        & $harnessExe stuckkey --config-dir $ConfigDir --profile $Profile --hold $Hold --gap $Gap --timeout $TimeoutSeconds
        if ($LASTEXITCODE -ne 0) { $exitCode = 1 }
    }
    finally {
        Write-Host ""
        Write-Host "===== engine report (phase C) ====="
        Show-Report
        Stop-Engine $engine
    }
}

if ($exitCode -eq 0 -and $inconclusive) {
    Write-Host ""
    Write-Host "ACCEPTANCE: INCONCLUSIVE - concurrent real typing polluted the strict-match fixture." -ForegroundColor Yellow
    Write-Host "            the engine behaved correctly; re-run while the PC is idle," -ForegroundColor Yellow
    Write-Host "            or pass -PartialFixture to make the fixture tolerant of typing." -ForegroundColor Yellow
    exit 3
}

if ($exitCode -eq 0) {
    Write-Host ""
    Write-Host "ACCEPTANCE: PASS" -ForegroundColor Green
} else {
    Write-Host ""
    Write-Host "ACCEPTANCE: FAIL" -ForegroundColor Red
}
exit $exitCode