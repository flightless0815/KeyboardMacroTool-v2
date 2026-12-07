# Verifies that a soak session is not lost when the machine shuts down or the engine is killed.
#
# Background (2026-09-15 15:00): the machine shut down; WM_QUERYENDSESSION and WM_ENDSESSION were only
# 10 ms apart, so the tray-mode teardown (input thread -> thread pool -> Control.BeginInvoke -> UI
# thread) never ran. No Stop(), no ENGINE_STOP line, and the 1.5 h session never reached
# soak-history.jsonl. Two guards are verified here:
#   1) graceful shutdown: the engine writes the record on the shutdown path itself (--simulate-shutdown
#      drives exactly the same code path as a real shutdown);
#   2) hard kill (power loss / task manager): the session marker carries the last status snapshot, and
#      the next start backfills a record from it.
#
# Script is ASCII-only on purpose: Windows PowerShell 5.1 reads a BOM-less .ps1 as ANSI.

[CmdletBinding()]
param(
    [int] $StatusInterval = 2,
    [int] $ShutdownAfter = 6
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$engineExe = Join-Path $repoRoot 'src\Kmt.Engine\bin\Debug\net8.0-windows\Kmt.Engine.exe'
$fixture = Join-Path $repoRoot '.tooling\acceptance\engine.json'
$dir = Join-Path $repoRoot '.tooling\session-record'

foreach ($path in @($engineExe, $fixture)) {
    if (-not (Test-Path $path)) { Write-Host "[FAIL] missing: $path" -ForegroundColor Red; exit 2 }
}

$failures = 0

function Reset-Case {
    if (Test-Path $dir) { Remove-Item $dir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    Copy-Item $fixture (Join-Path $dir 'engine.json') -Force
}

function Start-Engine([string] $profile, [string[]] $extra) {
    # --no-hook: this check is about the session record (shutdown / hard kill / backfill), which has
    # nothing to do with the keyboard hook - and a second hook would make a running soak instance miss
    # events. So the check never installs one.
    # $args is a PowerShell automatic variable: never use it for arguments.
    $engineArgs = @('--no-tray', '--no-hook', '--profile', $profile, '--config-dir', $dir, '--status-interval', "$StatusInterval") + $extra
    return Start-Process -FilePath $engineExe -ArgumentList $engineArgs -PassThru -WindowStyle Hidden
}

function Get-HistoryLines {
    $path = Join-Path $dir 'soak-history.jsonl'
    if (-not (Test-Path $path)) { return @() }
    return @(Get-Content $path -Encoding UTF8 | Where-Object { $_.Trim().Length -gt 0 })
}

function Get-LogText {
    $logDir = Join-Path $dir 'logs'
    if (-not (Test-Path $logDir)) { return '' }
    return (Get-ChildItem $logDir -Filter '*.log' | ForEach-Object { Get-Content $_.FullName -Encoding UTF8 }) -join "`n"
}

function Assert-True([bool] $condition, [string] $what) {
    if ($condition) {
        Write-Host "  [OK]   $what" -ForegroundColor Green
    }
    else {
        Write-Host "  [FAIL] $what" -ForegroundColor Red
        $script:failures++
    }
}

# ---------------- Case 1: graceful shutdown writes the record ----------------
Write-Host ''
Write-Host '########## Case 1: simulated system shutdown ##########'
Reset-Case

$process = Start-Engine 'rec-graceful' @('--simulate-shutdown', "$ShutdownAfter")
$exited = $process.WaitForExit(($ShutdownAfter + 25) * 1000)
if (-not $exited) {
    Write-Host "  engine did not exit after the simulated shutdown; killing it" -ForegroundColor Yellow
    Stop-Process -Id $process.Id -Force
    Start-Sleep -Seconds 1
}

$lines = Get-HistoryLines
$log = Get-LogText
$marker = Join-Path $dir 'session-current.rec-graceful.json'

Assert-True ($exited) 'engine exited on its own after the simulated shutdown request'
Assert-True ($log -match 'ENGINE_STOP') 'log contains ENGINE_STOP (the stop path really ran)'
Assert-True ($lines.Count -ge 1) "history has $($lines.Count) record(s) after shutdown"
Assert-True (($lines -join "`n") -match '\u6A21\u62DF') 'the record says it ended because of the (simulated) shutdown'
Assert-True (-not (Test-Path $marker)) 'session marker was cleared (session ended cleanly)'

# ---------------- Case 2: hard kill, then backfill on the next start ----------------
Write-Host ''
Write-Host '########## Case 2: hard kill + backfill from the last snapshot ##########'
Reset-Case

$process = Start-Engine 'rec-killed' @()
Start-Sleep -Seconds ($StatusInterval * 3 + 4)
Stop-Process -Id $process.Id -Force
Start-Sleep -Seconds 1

$marker = Join-Path $dir 'session-current.rec-killed.json'
$markerText = if (Test-Path $marker) { Get-Content $marker -Raw -Encoding UTF8 } else { '' }

Assert-True ($markerText.Length -gt 0) 'session marker survived the hard kill'
Assert-True ($markerText -match '"uptimeSeconds"\s*:\s*[1-9]') 'the surviving marker carries a progress snapshot'

$process2 = Start-Engine 'rec-killed' @()
Start-Sleep -Seconds 4
Stop-Process -Id $process2.Id -Force
Start-Sleep -Seconds 1

$lines = Get-HistoryLines
Assert-True (($lines -join "`n") -match '\u8865\u8BB0') 'the next start backfilled the killed session from its snapshot'
Assert-True ($lines.Count -ge 1) "history has $($lines.Count) record(s) after the backfill"

Write-Host ''
Write-Host '===== history ====='
$lines | ForEach-Object { Write-Host "  $_" }

Write-Host ''
if ($failures -eq 0) {
    Write-Host 'SESSION RECORD: PASS' -ForegroundColor Green
    exit 0
}

Write-Host "SESSION RECORD: FAIL ($failures assertion(s))" -ForegroundColor Red
exit 1
