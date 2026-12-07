# Runs the zero-dependency unit tests and the M1 acceptance suite.
# ASCII-only on purpose (Windows PowerShell 5.1 reads BOM-less .ps1 as ANSI).
#
# Usage:
#   powershell -File tools/run-tests.ps1              # unit tests only
#   powershell -File tools/run-tests.ps1 -Acceptance  # unit tests + acceptance run

[CmdletBinding()]
param(
    [switch] $Acceptance,
    [int] $AcceptanceCount = 1000
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot

# Guard: every .ps1 in tools/ must be ASCII-only. Windows PowerShell 5.1 reads BOM-less scripts as
# ANSI, so a Chinese comment (or any non-ASCII byte) corrupts parsing - and the failure mode is subtle:
# the script may still run while silently dropping a parameter line.
$asciiViolations = @()
Get-ChildItem (Join-Path $PSScriptRoot '*.ps1') | ForEach-Object {
    $bytes = [System.IO.File]::ReadAllBytes($_.FullName)
    foreach ($b in $bytes) {
        if ($b -gt 127) { $asciiViolations += $_.Name; break }
    }
}
if ($asciiViolations.Count -gt 0) {
    Write-Host "[FAIL] these scripts contain non-ASCII bytes and may parse incorrectly:" -ForegroundColor Red
    $asciiViolations | Sort-Object -Unique | ForEach-Object { Write-Host "       $_" -ForegroundColor Red }
    Write-Host "       keep tools/*.ps1 ASCII-only (see docs/M1-ACCEPTANCE.md)"
    exit 3
}

Write-Host "===== building ====="
& (Join-Path $PSScriptRoot 'dotnet.ps1') build (Join-Path $repoRoot 'KeyboardMacroTool.sln') -v q -nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

# Action plugins are separate assemblies (the host must not reference them), so they have to be
# dropped into the engine's plugins\ directory before anything can load them. Doing it here means a
# plain "run the tests" always exercises the real installed layout.
Write-Host ""
Write-Host "===== installing action plugins ====="
& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'plugins.ps1') -Quiet
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Write-Host "plugins installed: src\Kmt.Engine\bin\Debug\net8.0-windows\plugins"

Write-Host ""
Write-Host "===== unit tests (Kmt.Core) ====="
# Run the already-built test exe instead of "dotnet run": in this sandbox "dotnet run" starts its own
# MSBuild nodes (it is not in the -m:1 list of dotnet.ps1) and dies with an empty native error.
$testExe = Join-Path $repoRoot 'tests\Kmt.Core.Tests\bin\Debug\net8.0\Kmt.Core.Tests.exe'
if (-not (Test-Path $testExe)) {
    Write-Host "[FAIL] test exe not found: $testExe" -ForegroundColor Red
    exit 2
}
& $testExe
$unitExit = $LASTEXITCODE

if ($unitExit -ne 0) {
    Write-Host "UNIT TESTS: FAIL" -ForegroundColor Red
    exit $unitExit
}
Write-Host "UNIT TESTS: PASS" -ForegroundColor Green

Write-Host ""
Write-Host "===== write path self-test (Kmt.Engine, in-process) ====="
# M2b write path: hosts EngineHost in-process (no hook, no pipes) and checks apply/refuse/switch
# against the real files on disk. Runs in any environment, unlike the named-pipe end-to-end cases.
$harnessExe = Join-Path $repoRoot 'tests\Kmt.Stability.Harness\bin\Debug\net8.0-windows\Kmt.Stability.Harness.exe'
if (-not (Test-Path $harnessExe)) {
    Write-Host "[FAIL] harness exe not found: $harnessExe" -ForegroundColor Red
    exit 2
}
& $harnessExe selftest --config-dir (Join-Path $repoRoot '.tooling')
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host ""
Write-Host "===== UI layout check (in-process, DPI aware) ====="
# Builds the real MainForm off-screen, loads a fixture and asserts: no overlapping visible controls,
# no zero-size controls, nothing sticking out of its parent. Catches the class of bug that used to be
# found only by a human looking at a screenshot (and only after it shipped).
& $harnessExe layout --config-dir (Join-Path $repoRoot '.tooling')
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host ''
Write-Host '===== config store self-test (v4 split files, atomic write) ====='
# Real files on disk: index + one file per preset, failure rollback, backups, orphan files.
& $harnessExe store --config-dir (Join-Path $repoRoot '.tooling')
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host ''
Write-Host '===== plugin host + action executor self-test ====='
# Loads a real plugin assembly (tests\Kmt.TestPlugin): good / wrong contract version / throwing ctor /
# not-a-dotnet-assembly, plus timeout, circuit breaker, validate and try-run.
& $harnessExe plugins --config-dir (Join-Path $repoRoot '.tooling')
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host ''
Write-Host '===== shipped action plugins self-test ====='
# Loads the plugins that were just installed into the engine's plugins\ directory and checks the
# action catalog the config UI will render from (descriptors, validation, legacy parameter merging).
& $harnessExe catalog --config-dir (Join-Path $repoRoot '.tooling')
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host ''
Write-Host '===== process metrics self-test (0.2.0 A0) ====='
# ProcessMetrics.Sample must report the CURRENT process numbers. 0.1.5 cached the Process handle
# without Refresh, so status.json reported 38% of the real private bytes. This segment allocates
# 32 MB between two samples and fails if the second sample did not move.
& $harnessExe metrics
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host ''
Write-Host '===== input seam + callback segments self-test (0.2.0 layer 0/1) ====='
# Drives the REAL InputHost hook callback through fake clock / fake sink / fake hook: proves the
# seams are wired (so later S1/S2/S3/S7 cases have a road), that A2 segments are filled by both
# sides and monotonic, and that replay goes through the injection seam.
& $harnessExe seams --config-dir (Join-Path $repoRoot '.tooling')
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host ''
Write-Host '===== session accounting self-test (0.2.0 layer 2 / A1) ====='
# 0.1.5 double-booked 6 sessions (+82.1 h) because Stop() recorded after teardown and the status
# timer wrote the marker back. This segment pins down: one record per run, marker removed, and
# abandon-recovery still works while duplicate recovery is suppressed.
& $harnessExe history --config-dir (Join-Path $repoRoot '.tooling')
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

if ($Acceptance) {
    Write-Host ""
    # Run the acceptance suite as a child process so its exit code is unambiguous.
    # The watchdog phase is on by default there; -SkipWatchdog disables it.
    & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'acceptance.ps1') -Count $AcceptanceCount
    exit $LASTEXITCODE
}

exit 0
