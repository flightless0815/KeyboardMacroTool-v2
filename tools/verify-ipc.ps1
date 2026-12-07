# End-to-end verification of the M2a named-pipe IPC (docs/M2-IPC.md section 10).
#
# The test instance runs with --no-hook, so it installs NO keyboard hook and uses its own profile and
# pipe name. That is what makes it safe to run while the soak instance keeps accumulating evidence:
# a second keyboard hook would make the soak's hook miss events (measured earlier).
# The script therefore also prints the soak's counters before/after as evidence that nothing moved.
#
# Exit codes: 0 = PASS, 1 = FAIL, 2 = not built, 3 = INCONCLUSIVE (the running context blocks
# named-pipe clients, e.g. a sandboxed/restricted token - rerun in a normal terminal), 4 = engine died.
#
# ASCII-only on purpose (Windows PowerShell 5.1 reads BOM-less .ps1 as ANSI).

[CmdletBinding()]
param(
    [string] $Profile = 'ipc-test',
    [int] $TimeoutSeconds = 15,
    [switch] $KeepEngine
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$engineExe = Join-Path $repoRoot 'src\Kmt.Engine\bin\Debug\net8.0-windows\Kmt.Engine.exe'
$harnessExe = Join-Path $repoRoot 'tests\Kmt.Stability.Harness\bin\Debug\net8.0-windows\Kmt.Stability.Harness.exe'
$configDir = Join-Path $repoRoot ('.tooling\' + $Profile)
$fixture = Join-Path $repoRoot '.tooling\acceptance\engine.json'
$soakStatusPath = 'C:\ProgramData\KeyboardMacroTool\soak\status.soak.json'

foreach ($path in @($engineExe, $harnessExe, $fixture)) {
    if (-not (Test-Path $path)) {
        Write-Host "[FAIL] missing: $path" -ForegroundColor Red
        Write-Host "       run: powershell -File tools/dotnet.ps1 build KeyboardMacroTool.sln"
        exit 2
    }
}

function Read-SoakCounters {
    if (-not (Test-Path $soakStatusPath)) { return $null }
    try {
        $counters = Get-Content $soakStatusPath -Raw -Encoding UTF8 | ConvertFrom-Json

        # A STALE status file is not a running soak instance: comparing its counters before/after would
        # always show "0 delta" and print a reassuring PASS that means nothing. Say so instead.
        $age = ((Get-Date) - [datetime]$counters.writtenAt).TotalSeconds
        if ($age -gt 180) {
            Write-Host ("soak before         : (status file is {0:N0}s old - no soak instance running; interference check skipped)" -f $age) -ForegroundColor Yellow
            return $null
        }

        return $counters
    } catch { return $null }
}

if (Test-Path $configDir) { Remove-Item $configDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $configDir | Out-Null
Copy-Item $fixture (Join-Path $configDir 'engine.json') -Force

Write-Host "ipc-test config dir : $configDir"
Write-Host "profile             : $Profile  (pipe: kmt-engine-$Profile)"

$soakBefore = Read-SoakCounters
if ($soakBefore) {
    Write-Host ("soak before         : hookInstalls/reinstalls {0}/{1}, keyEvents {2}, uptime {3:F0}s" -f `
        $soakBefore.hookInstalls, $soakBefore.hookReinstalls, $soakBefore.keyEvents, $soakBefore.uptimeSeconds)
}
else {
    Write-Host "soak before         : (no soak instance running - interference check will be skipped)"
}

$engineArgs = @(
    '--no-tray',
    '--no-hook',
    '--profile', $Profile,
    '--config-dir', $configDir,
    '--status-interval', '1',
    '--heartbeat', '0'
)

$process = Start-Process -FilePath $engineExe -ArgumentList $engineArgs -PassThru -WindowStyle Hidden
Start-Sleep -Seconds 3

if ($process.HasExited) {
    Write-Host "[FAIL] engine exited immediately with code $($process.ExitCode)" -ForegroundColor Red
    exit 4
}

Write-Host "engine pid          : $($process.Id)  (--no-hook: no keyboard hook installed)"
Write-Host ""
Write-Host "the 'protocol' case also covers the M3a messages: GetActions/Actions (action catalog),"
Write-Host "TryRunAction/TryRunResult (one-shot try-run) and BeginHotkeyRecording/CancelHotkeyRecording"
Write-Host "plus the hotkey_recorded event - all of them asserted to really reach the engine."
Write-Host ""

$harnessExit = 0
try {
    & $harnessExe ipc --config-dir $configDir --profile $Profile --timeout $TimeoutSeconds
    $harnessExit = $LASTEXITCODE
}
finally {
    if ($harnessExit -ne 0 -and -not $process.HasExited -and -not $KeepEngine) {
        Write-Host ""
        Write-Host "engine still running after a non-zero result; stopping it" -ForegroundColor Yellow
        Stop-Process -Id $process.Id -Force
    }
}

$soakAfter = Read-SoakCounters
$soakDisturbed = $false
if ($soakBefore -and $soakAfter) {
    $installDelta = $soakAfter.hookInstalls - $soakBefore.hookInstalls
    $reinstallDelta = $soakAfter.hookReinstalls - $soakBefore.hookReinstalls

    Write-Host ""
    Write-Host "===== soak interference check ====="
    Write-Host ("soak after          : hookInstalls/reinstalls {0}/{1}, keyEvents {2}, uptime {3:F0}s" -f `
        $soakAfter.hookInstalls, $soakAfter.hookReinstalls, $soakAfter.keyEvents, $soakAfter.uptimeSeconds)
    Write-Host ("delta               : hookInstalls {0}, hookReinstalls {1}  (both must be 0)" -f $installDelta, $reinstallDelta)

    if ($installDelta -ne 0 -or $reinstallDelta -ne 0) {
        Write-Host "[FAIL] the IPC test disturbed the soak instance (hook installs moved)" -ForegroundColor Red
        $soakDisturbed = $true
    }
    else {
        Write-Host "[PASS] the soak instance was not disturbed (no hook installs, no reinstalls)" -ForegroundColor Green
    }
}
elseif ($soakBefore) {
    Write-Host "[WARN] soak status disappeared during the run - cannot compare counters" -ForegroundColor Yellow
}

Write-Host ""

# M3a: the status FILE must carry the action/plugin counts too. The IPC cases prove the engine answers
# GetActions; this proves the same catalog is visible to whoever reads a soak report (no IPC involved).
$statusPath = Join-Path $configDir "status.$Profile.json"
if (Test-Path $statusPath) {
    $status = Get-Content $statusPath -Raw -Encoding UTF8 | ConvertFrom-Json
    Write-Host "===== status file: action catalog fields ====="
    Write-Host ("actionCount {0} / pluginCount {1} / pluginFailureCount {2} / pluginsDirectory {3}" -f `
        $status.actionCount, $status.pluginCount, $status.pluginFailureCount, $status.pluginsDirectory)
    if ($null -eq $status.actionCount -or $null -eq $status.pluginCount) {
        Write-Host "[FAIL] the status file has no action/plugin counts" -ForegroundColor Red
        Write-Host "IPC VERIFY: FAIL" -ForegroundColor Red
        exit 1
    }
    Write-Host "[PASS] the status file carries the action catalog fields" -ForegroundColor Green
    Write-Host ""
}

# Exit code 3 from the harness means "inconclusive": the cases were blocked by the running context
# (a restricted token cannot connect to a named pipe), not by the code under test.
if ($harnessExit -eq 3) {
    Write-Host "IPC VERIFY: INCONCLUSIVE (environment blocks named-pipe clients - rerun in a normal terminal)" -ForegroundColor Yellow
    exit 3
}

if ($harnessExit -ne 0 -or $soakDisturbed) {
    Write-Host "IPC VERIFY: FAIL" -ForegroundColor Red
    exit 1
}

Write-Host "IPC VERIFY: PASS" -ForegroundColor Green
exit 0
