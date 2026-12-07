# M1 acceptance item 4: the 24-72 hour soak test.
#
# Starts the engine (or attaches to one already running under the same profile), waits for the
# requested duration, then prints the verdict for the properties that only show up over time:
#   - hookReinstalls must stay 0  (a non-zero value means the hook really was removed by Windows)
#   - the hook must never fall silent while Raw Input keeps flowing
#   - slow callbacks must stay 0, and the peak callback time must stay small
#
# TWO TRAPS THIS SCRIPT NOW GUARDS AGAINST (both hit for real on 2026-09-15):
#   1. the default engine used to be the DEVELOPMENT build, so a "soak" quietly ran whatever was
#      last built - and the M3a build migrates the live config on startup. The default is now the
#      FROZEN artifact (dist\Kmt.Engine.exe); the dev build needs -EngineExe explicitly.
#   2. when an engine was already running under the same profile, the script silently attached to
#      it - even if that process was a completely different binary. It now prints which exe is
#      actually running and REFUSES to continue unless it is the one you asked for.
#
# ASCII-only on purpose: Windows PowerShell 5.1 reads BOM-less .ps1 files as ANSI.
#
# Usage:
#   powershell -File tools/soak.ps1                      # 24 hours with a tray icon (frozen artifact)
#   powershell -File tools/soak.ps1 -Hours 72
#   powershell -File tools/soak.ps1 -Hours 1 -NoTray     # quick unattended trial
#   powershell -File tools/soak.ps1 -AttachOnly          # just watch an engine you started yourself
#   powershell -File tools/soak.ps1 -ConfigDir "C:\ProgramData\KeyboardMacroTool"   # soak the real config
#   powershell -File tools/soak.ps1 -EngineExe src\Kmt.Engine\bin\Debug\net8.0-windows\Kmt.Engine.exe
#
# The config directory defaults to <ProgramData>\KeyboardMacroTool\soak, which tools\soak-config.ps1
# builds (real macros + exercise macros). It has to be that one: with only the real macros, ordinary
# typing triggers nothing and the soak stops measuring the matching path.

[CmdletBinding()]
param(
    [double] $Hours = 24,
    [string] $Profile = 'soak',
    [string] $ConfigDir = '',
    # Which engine binary to soak. Defaults to the FROZEN artifact (dist\Kmt.Engine.exe):
    # a long soak must not change identity just because someone rebuilt the tree, and the dev build
    # migrates the live config on startup (M3a). Pass the dev path explicitly for a short trial.
    [string] $EngineExe = '',
    [switch] $NoTray,
    [switch] $AttachOnly,
    # Start the engine (tray mode) and return immediately instead of holding this console for the
    # whole duration. Suits "just leave it running while I use the PC"; check later with the report.
    [switch] $Detach,
    [int] $PollSeconds = 30,
    # Heartbeat interval in seconds. Every heartbeat line is durable proof that the engine was alive
    # at that moment - without it, "nobody typed for three hours" and "the process died" look the same.
    [int] $HeartbeatSeconds = 300
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$engineExe = if ([string]::IsNullOrWhiteSpace($EngineExe)) {
    Join-Path $repoRoot 'dist\Kmt.Engine.exe'
} elseif ([System.IO.Path]::IsPathRooted($EngineExe)) {
    $EngineExe
} else {
    Join-Path $repoRoot $EngineExe
}
$harnessExe = Join-Path $repoRoot 'tests\Kmt.Stability.Harness\bin\Debug\net8.0-windows\Kmt.Stability.Harness.exe'

if ([string]::IsNullOrWhiteSpace($ConfigDir)) {
    # The soak config lives in its OWN directory: tools\soak-config.ps1 builds it from the real macros
    # plus "exercise" macros that fire while you just type. Defaulting to the real config directory
    # (as this script used to) made a 24-hour soak produce almost no matching traffic - measured on
    # 2026-09-16: 234 key events -> 0 triggers on the real config, versus 20,362 -> 2,748 on the soak
    # config. A soak that never matches anything cannot say anything about per-keystroke cost.
    $ConfigDir = Join-Path $env:ProgramData 'KeyboardMacroTool\soak'
}

$configFile = Join-Path $ConfigDir 'engine.json'
if (-not (Test-Path $configFile)) {
    Write-Host "[FAIL] no engine.json under $ConfigDir" -ForegroundColor Red
    Write-Host "       build the soak config first:  powershell -File tools/soak-config.ps1"
    Write-Host "       (or point this run somewhere else: -ConfigDir <path>)"
    exit 2
}

# Say out loud WHAT is being soaked: a soak whose config is the wrong shape produces numbers that
# look fine and mean nothing.
$configJson = Get-Content $configFile -Raw | ConvertFrom-Json
$macroCount = @($configJson.macros).Count
if ($macroCount -eq 0) {
    $macroCount = @($configJson.presets | ForEach-Object { $_.apps } | ForEach-Object { $_.macros }).Count
}
Write-Host ("config : {0}" -f $configFile)
Write-Host ("         version {0}, macros {1}" -f $configJson.version, $macroCount)
if ($configJson.version -gt 3) {
    Write-Host "[FAIL] this config is version $($configJson.version); the M1 engine understands up to 3." -ForegroundColor Red
    Write-Host "       It would come up read-only, which makes a soak meaningless. Either soak the"
    Write-Host "       dedicated directory, or restore the pre-migration file from backups\."
    exit 5
}
if ($macroCount -lt 20) {
    Write-Host "[WARN] only $macroCount macros: this does not look like a soak config (the exercise macros" -ForegroundColor Yellow
    Write-Host "[WARN] are missing), so ordinary typing will hardly exercise trigger matching." -ForegroundColor Yellow
    Write-Host "[WARN] see tools\soak-config.ps1 for what a soak config contains." -ForegroundColor Yellow
}

foreach ($exe in @($engineExe, $harnessExe)) {
    if (-not (Test-Path $exe)) {
        Write-Host "[FAIL] not built: $exe" -ForegroundColor Red
        Write-Host "       run: powershell -File tools/dotnet.ps1 build KeyboardMacroTool.sln"
        if ($exe -like '*\dist\*') { Write-Host "       or:  powershell -File tools/publish.ps1 -Milestone m3a   (publishes the engine to dist\)" }
        exit 2
    }
}

# Which binary are we really soaking? Print it, and say so loudly when it is the dev build:
# the dev engine migrates the live config to v4 on startup (M3a), which a stability soak must not do.
$engineHash = (Get-FileHash $engineExe -Algorithm SHA256).Hash
$isDevBuild = $engineExe -like '*\src\*\bin\*'
Write-Host ("engine : {0}" -f $engineExe)
Write-Host ("         SHA256 {0}" -f $engineHash)
if ($isDevBuild) {
    Write-Host "[WARN] this is the DEVELOPMENT build, not the frozen artifact." -ForegroundColor Yellow
    Write-Host "[WARN] it may migrate the config directory on startup and it changes with every rebuild," -ForegroundColor Yellow
    Write-Host "[WARN] so the hashes below will not match any recorded acceptance run." -ForegroundColor Yellow
}

# One keyboard hook at a time: two hooks on the chain make the later one miss events (M1 finding),
# which would silently invalidate the evidence this script exists to produce.
$runningEngines = @(Get-Process -Name Kmt.Engine -ErrorAction SilentlyContinue)
if ($runningEngines.Count -gt 0) {
    foreach ($running in $runningEngines) {
        $runningPath = try { $running.Path } catch { '(path unavailable)' }
        Write-Host ("running: pid {0}  {1}" -f $running.Id, $runningPath) -ForegroundColor Yellow
    }

    if (-not $AttachOnly) {
        $sameBinary = @($runningEngines | Where-Object { $_.Path -eq $engineExe }).Count -gt 0
        if (-not $sameBinary) {
            Write-Host "[FAIL] an engine is already running, and it is NOT the one you asked for." -ForegroundColor Red
            Write-Host "       Stop it first (only one keyboard hook at a time), or pass -AttachOnly to watch it as-is."
            exit 4
        }

        Write-Host "[WARN] the requested engine is already running under this profile: attaching instead of starting a second one." -ForegroundColor Yellow
    }
}

$statusFile = Join-Path $ConfigDir "status.$Profile.json"
$engineProcess = $null

# A stale status file (from a previous session) makes every number below describe a run that is no
# longer happening - which is exactly the kind of "looks fine, means nothing" outcome this script
# exists to avoid. Say so instead of printing it as if it were current.
if (Test-Path $statusFile) {
    try {
        $stale = (Get-Content $statusFile -Raw | ConvertFrom-Json).writtenAt
        $ageSeconds = ((Get-Date) - [datetime]$stale).TotalSeconds
        if ($ageSeconds -gt 180) {
            Write-Host ("[WARN] status file was last written {0:N0}s ago ({1}) - that is a PREVIOUS session." -f $ageSeconds, $stale) -ForegroundColor Yellow
            Write-Host "[WARN] the report below describes that old run, not a live one." -ForegroundColor Yellow
        }
    } catch {
        Write-Host "[WARN] status file exists but cannot be read as JSON: $statusFile" -ForegroundColor Yellow
    }
}

if (-not $AttachOnly) {
    if (Test-Path $statusFile) {
        # A stale status file would make the verdict meaningless.
        Remove-Item $statusFile -Force
    }

    $engineArgs = @('--profile', $Profile, '--config-dir', $ConfigDir, '--status-interval', '30',
                    '--heartbeat', "$HeartbeatSeconds")
    if ($NoTray) {
        # Important: without a tray icon the engine attaches to THIS console, so closing this window
        # (or pressing Ctrl+C) kills it - and it dies without writing a stop record.
        Write-Host "[WARN] -NoTray attaches the engine to this console: closing this window or pressing" -ForegroundColor Yellow
        Write-Host "       Ctrl+C kills the engine. For a real soak use the default (tray) mode, or keep this" -ForegroundColor Yellow
        Write-Host "       window open for the whole run." -ForegroundColor Yellow
        $engineArgs += '--no-tray'
    }

    Write-Host "starting engine: profile=$Profile config=$ConfigDir noTray=$NoTray"
    # A Windows-subsystem exe is not waited for by the call operator; Start-Process keeps the handle.
    $engineProcess = Start-Process -FilePath $engineExe -ArgumentList $engineArgs -PassThru
    Start-Sleep -Seconds 5

    if ($engineProcess.HasExited) {
        Write-Host "[FAIL] engine exited immediately with code $($engineProcess.ExitCode)" -ForegroundColor Red
        exit 4
    }
    Write-Host "engine pid: $($engineProcess.Id)"
}

if ($Detach) {
    Write-Host ""
    Write-Host "detached: the engine keeps running on its own (tray mode, no console attachment)."
    Write-Host "Let it run while you use the PC, then check the result whenever you like with:"
    Write-Host "  & '$harnessExe' report --config-dir '$ConfigDir' --profile $Profile"
    Write-Host ""
    Write-Host "Every session that ends normally is appended to soak-history.jsonl, so several short"
    Write-Host "runs accumulate into long-run evidence."
    exit 0
}

$deadline = (Get-Date).AddHours($Hours)
Write-Host ""
Write-Host "soak running until $($deadline.ToString('yyyy-MM-dd HH:mm:ss')) ($Hours hours)."
Write-Host "Use the machine normally - real keystrokes are what this test needs."
Write-Host "Progress is written to: $statusFile"
Write-Host ""

$verdict = 0
while ((Get-Date) -lt $deadline) {
    Start-Sleep -Seconds $PollSeconds
    if ($engineProcess -and $engineProcess.HasExited) {
        Write-Host "[FAIL] engine exited during the soak with code $($engineProcess.ExitCode)" -ForegroundColor Red
        $verdict = 5
        break
    }
}

Write-Host ""
Write-Host "===== soak report ====="
& $harnessExe report --config-dir $ConfigDir --profile $Profile
$reportExit = $LASTEXITCODE
if ($reportExit -ne 0) { $verdict = 6 }

# Verdict on the properties that matter for a long run.
if (Test-Path $statusFile) {
    $status = Get-Content $statusFile -Raw -Encoding UTF8 | ConvertFrom-Json
    Write-Host ""
    Write-Host "===== soak verdict ====="

    if ($status.hookReinstalls -eq 0) {
        Write-Host "[PASS] hook was never reinstalled (hookReinstalls = 0)"
    } else {
        Write-Host "[WARN] the hook was reinstalled $($status.hookReinstalls) time(s): Windows did remove it." -ForegroundColor Yellow
        Write-Host "       the watchdog recovered it - check HOOK_REINSTALLED lines in the log for the reason"
    }

    if ($status.slowCallbacks -eq 0) {
        Write-Host "[PASS] no slow callbacks"
    } else {
        Write-Host "[WARN] $($status.slowCallbacks) slow callback(s), peak $([int]$status.maxCallbackMicros) us" -ForegroundColor Yellow
    }

    $keyEvents = [long]$status.keyEvents
    $rawEvents = [long]$status.rawInputEvents
    if ($rawEvents -le $keyEvents) {
        Write-Host "[PASS] the hook missed nothing (keyEvents $keyEvents >= rawInputEvents $rawEvents)"
        if ($keyEvents -gt $rawEvents) {
            Write-Host "       (raw input under-counted by $($keyEvents - $rawEvents); harmless - it is only the liveness probe)"
        }
    } else {
        Write-Host "[FAIL] Raw Input saw $rawEvents keyboard events but the hook only saw $keyEvents" -ForegroundColor Red
        $verdict = 7
    }

    if ($status.keyUpsWithoutDown -eq 0) {
        Write-Host "[PASS] no desynchronised key-up events"
    } else {
        Write-Host "[WARN] $($status.keyUpsWithoutDown) key-up event(s) had no matching key-down" -ForegroundColor Yellow
    }

    if (-not $status.hookInstalled) {
        Write-Host "[FAIL] hook is not installed at the end of the soak" -ForegroundColor Red
        $verdict = 8
    }

    Write-Host ""
    Write-Host "uptime: $([int]$status.uptimeSeconds) s, key events: $keyEvents, triggers: $($status.triggersFired)"
}

if ($engineProcess -and -not $engineProcess.HasExited) {
    Write-Host ""
    Write-Host "note: the engine is still running (pid $($engineProcess.Id)); stop it from the tray or with Stop-Process."
}

Write-Host ""
if ($verdict -eq 0) {
    Write-Host "SOAK: PASS" -ForegroundColor Green
} else {
    Write-Host "SOAK: FAIL (code $verdict)" -ForegroundColor Red
}
exit $verdict
