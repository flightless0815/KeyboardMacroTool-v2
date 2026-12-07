# Live demo of the M3a action plugins: engine (with the plugins loaded) + the config UI, on a COPY of
# the real configuration.
#
# Why a copy: M3a turns the config into v4 and lets the plugins merge their old parameters (for
# example open_app's escaped-JSON "launches" becomes one target per line). Doing that to the real
# config during a demo would rewrite live data; the copy gets migrated instead and the real files stay
# exactly as they are.
#
# Why it must be run by the user and not by an agent sandbox: the config UI is a named-pipe CLIENT,
# and the sandbox denies opening named pipes. Run this from a normal PowerShell window.
#
# ASCII-only on purpose (Windows PowerShell 5.1 reads BOM-less .ps1 as ANSI).
#
# Usage:
#   powershell -File tools/demo-plugins.ps1                 # fresh copy, engine + UI
#   powershell -File tools/demo-plugins.ps1 -KeepConfig     # reuse the copy from last time
#   powershell -File tools/demo-plugins.ps1 -NoUi           # engine only (plugin/loading evidence)
#   powershell -File tools/demo-plugins.ps1 -NoUi -AutoStopSeconds 10   # non-interactive smoke run
#   powershell -File tools/demo-plugins.ps1 -TraceKeys 60   # log the first 60 raw key events
#       (use this to see exactly what a key reports: "[KEY_TRACE] down=True raw vk=0x86 scan=0x.. flags=0x..")
#       press the Copilot key once while it runs, then read the log line: it shows vk/scan/flags and the
#       mapped key name -- that is the ground truth for "which key is the Copilot key".
#   powershell -File tools/demo-plugins.ps1 -AllowSwallow:$false   # do not let macros eat the key

[CmdletBinding()]
param(
    [string] $Profile = 'm3a-demo',
    [switch] $KeepConfig,
    [switch] $NoUi,
    [bool] $AllowSwallow = $true,
    [int] $WaitSeconds = 20,
    [int] $AutoStopSeconds = 0,
    [int] $TraceKeys = 0
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot

$engineExe = Join-Path $repoRoot 'src\Kmt.Engine\bin\Debug\net8.0-windows\Kmt.Engine.exe'
$appExe    = Join-Path $repoRoot 'src\Kmt.App\bin\Debug\net8.0-windows\Kmt.App.exe'
$plugins   = Join-Path $repoRoot 'src\Kmt.Engine\bin\Debug\net8.0-windows\plugins'
$configDir = Join-Path $repoRoot ".tooling\$Profile"
$realDir   = Join-Path $env:ProgramData 'KeyboardMacroTool'

foreach ($required in @($engineExe, $plugins)) {
    if (-not (Test-Path $required)) {
        Write-Host "[FAIL] missing: $required" -ForegroundColor Red
        Write-Host "       build first:  powershell -File tools/run-tests.ps1   (or: tools/plugins.ps1)"
        exit 2
    }
}

if (-not $NoUi -and -not (Test-Path $appExe)) {
    Write-Host "[FAIL] missing: $appExe" -ForegroundColor Red
    exit 2
}

# One keyboard hook at a time: a second instance would observe a polluted event stream (see
# docs/M1-ACCEPTANCE.md), so refuse to start while any engine is already running.
$running = @(Get-Process -Name Kmt.Engine -ErrorAction SilentlyContinue)
if ($running.Count -gt 0) {
    Write-Host "[FAIL] an engine is already running (pid $($running.Id -join ', ')) - stop it first." -ForegroundColor Red
    Write-Host "       only one keyboard hook at a time: a second one misses events."
    exit 3
}

if (-not $KeepConfig) {
    if (-not (Test-Path $realDir)) {
        Write-Host "[FAIL] real config not found: $realDir" -ForegroundColor Red
        exit 2
    }

    if (Test-Path $configDir) { Remove-Item $configDir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $configDir | Out-Null

    Get-ChildItem $realDir -File -Filter *.json |
        Where-Object { $_.Name -notlike 'status.*' -and $_.Name -notlike 'session-*' } |
        Copy-Item -Destination $configDir -Force

    Write-Host "copied the real config (read-only source, never touched): $realDir"
}

if (-not (Test-Path $configDir)) {
    Write-Host "[FAIL] no config copy at $configDir - run once without -KeepConfig" -ForegroundColor Red
    exit 2
}

$engine = $null
$ui = $null

try {
    $arguments = @('--no-tray', '--profile', $Profile, '--config-dir', $configDir,
                   '--status-interval', '2', '--heartbeat', '0')
    if ($AllowSwallow) { $arguments += '--allow-swallow' }
    if ($TraceKeys -gt 0) { $arguments += @('--trace-keys', "$TraceKeys") }

    Write-Host ""
    Write-Host "starting the engine (plugins from $plugins)..." -ForegroundColor Cyan
    $engine = Start-Process -FilePath $engineExe -PassThru -ArgumentList $arguments

    # Wait for the engine to finish loading plugins and start listening, instead of sleeping blindly.
    $logFile = $null
    $deadline = (Get-Date).AddSeconds($WaitSeconds)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 500
        $latest = Get-ChildItem (Join-Path $configDir 'logs') -Filter 'engine-*.log' -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTime | Select-Object -Last 1
        if ($null -eq $latest) { continue }

        $logFile = $latest
        $text = Get-Content $latest.FullName -Raw
        if ($text -match 'IPC_LISTEN') { break }
    }

    if ($null -eq $logFile) {
        Write-Host "[FAIL] the engine produced no log in $configDir\logs" -ForegroundColor Red
        exit 4
    }

    Write-Host ""
    Write-Host "===== what the engine did with the plugins =====" -ForegroundColor Cyan
    Select-String -Path $logFile.FullName -Pattern 'PLUGIN|PLUGINS_LOADED|PARAMS_NORMALIZED|CONFIG_MIGRATED|ENGINE_READY|IPC_LISTEN' |
        ForEach-Object { Write-Host ("  " + $_.Line) }

    if ($TraceKeys -gt 0) {
        Write-Host ""
        Write-Host "key tracing is ON for the first $TraceKeys events - press the keys you want to inspect" -ForegroundColor Yellow
        Write-Host "(the log will show 'KEY_TRACE ... raw vk=0x.. scan=0x.. flags=0x.. -> mapped name')"
    }

    # Print hotkey -> action, so it is obvious what to press.
    $presetFile = Get-ChildItem (Join-Path $configDir 'presets') -Filter '*.json' -ErrorAction SilentlyContinue |
        Select-Object -First 1
    if ($null -ne $presetFile) {
        Write-Host ""
        Write-Host "===== macros in this copy (press these to see actions run) =====" -ForegroundColor Cyan
        # Read as UTF-8 explicitly: Windows PowerShell 5.1's Get-Content defaults to ANSI, which turns
        # every Chinese macro name and path into mojibake on screen (the file itself is fine).
        $document = [System.IO.File]::ReadAllText($presetFile.FullName, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
        foreach ($app in $document.apps) {
            foreach ($macro in $app.macros) {
                $target = ($macro.action.parameters | Get-Member -MemberType NoteProperty |
                           ForEach-Object { "$($_.Name)=$($macro.action.parameters.$($_.Name))" }) -join ' '
                Write-Host ("  {0,-28} {1,-9} {2}" -f $macro.trigger.hotkey, $macro.action.id, $macro.name)
                Write-Host ("      {0}" -f $target.Replace("`n", " | "))
            }
        }
    }

    Write-Host ""
    Write-Host "log        : $($logFile.FullName)"
    Write-Host "status     : $(Join-Path $configDir "status.$Profile.json")"
    Write-Host "config copy: $configDir   (the real config under ProgramData is NOT used)"

    if ($NoUi) {
        Write-Host ""
        Write-Host "engine is running (pid $($engine.Id)). Press Enter to stop it." -ForegroundColor Yellow
    } else {
        Write-Host ""
        Write-Host "starting the config UI..." -ForegroundColor Cyan
        $ui = Start-Process -FilePath $appExe -PassThru -ArgumentList @(
            '--profile', $Profile, '--engine', $engineExe, '--config-dir', $configDir)

        Write-Host ""
        Write-Host "Press Enter here to stop the UI and the engine." -ForegroundColor Yellow
        Write-Host "note: the right-hand pane is now rendered from the action catalog (M3a step 6) -"
        Write-Host "      each action shows the fields its plugin declares, and actions whose plugin is"
        Write-Host "      missing are shown read-only with their parameters preserved."
    }

    if ($AutoStopSeconds -gt 0) {
        Write-Host ""
        Write-Host "auto-stopping in $AutoStopSeconds seconds (-AutoStopSeconds)..." -ForegroundColor Yellow
        Start-Sleep -Seconds $AutoStopSeconds
    }
    else {
        Read-Host | Out-Null
    }
}
finally {
    foreach ($process in @($ui, $engine)) {
        if ($null -ne $process -and -not $process.HasExited) {
            Write-Host "stopping $($process.ProcessName) (pid $($process.Id))..."
            Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
        }
    }

    Write-Host "done."
}

exit 0
