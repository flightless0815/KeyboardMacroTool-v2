# UI acceptance helper (M2b skeleton + M3a action pane): brings up an ISOLATED engine + config UI pair
# and walks the manual checklist.
#
# Why isolated: the checklist switches the ACTIVE preset and app sets, and clicks Save. Doing that
# against %ProgramData%\KeyboardMacroTool would rewrite the real configuration. This script therefore
# uses its own profile and its own config directory under .tooling\, and never touches the real one.
#
# It also prints the engine log lines that prove each step (FOREGROUND_CHANGED / APPSET_SWITCHED /
# CONFIG_APPLIED / PLUGIN), so the checklist result can be pasted into docs/M2B-ACCEPTANCE.md and
# docs/M3A-ACCEPTANCE.md as evidence.
#
# M3a additions to the checklist: the right-hand pane is rendered from the action catalog, required
# fields block saving, actions whose plugin is missing are shown read-only, "test action" runs a
# one-shot try-run, and the status bar carries the plugin/action counts plus "open plugins folder".
# The engine it starts is the DEV build, whose plugins\ folder is filled by tools\run-tests.ps1 (or
# tools\plugins.ps1). If that folder is empty you will see the "no action plugins" notice instead -
# which is itself a checklist item (checklist step 11).
#
# NOTE: the acceptance engine installs a real keyboard hook (that is the point - macros must really
# fire). Do not run it while a soak instance is running: two hooks on the chain make the soak
# miss events (measured earlier, see docs/M1-ACCEPTANCE.md). The script warns if it sees a live soak.
#
# ASCII-only on purpose (Windows PowerShell 5.1 reads BOM-less .ps1 as ANSI).
#
# Usage:
#   powershell -File tools/verify-ui.ps1              # start both, print checklist, wait for Enter
#   powershell -File tools/verify-ui.ps1 -Keep        # leave both running afterwards
#   powershell -File tools/verify-ui.ps1 -FromDist    # use dist\m3a instead of the dev build

[CmdletBinding()]
param(
    [string] $Profile = 'ui-acceptance',
    [switch] $Keep,
    [switch] $FromDist,
    [string] $ConfigDir = '',
    # Seconds to wait before cleaning up. 0 = wait for Enter (normal use). A positive value makes the
    # script non-interactive, which is what a smoke test of this script itself needs.
    [int] $WaitSeconds = 0
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot

if ($FromDist) {
    # The frozen milestone artifact (tools\publish.ps1 fills dist\<milestone>\ including plugins\).
    $engineExe = Join-Path $repoRoot 'dist\m3a\Kmt.Engine.exe'
    $appExe = Join-Path $repoRoot 'dist\m3a\Kmt.App.exe'
}
else {
    $engineExe = Join-Path $repoRoot 'src\Kmt.Engine\bin\Debug\net8.0-windows\Kmt.Engine.exe'
    $appExe = Join-Path $repoRoot 'src\Kmt.App\bin\Debug\net8.0-windows\Kmt.App.exe'
}

if ([string]::IsNullOrWhiteSpace($ConfigDir)) {
    $ConfigDir = Join-Path $repoRoot ('.tooling\' + $Profile)
}

foreach ($exe in @($engineExe, $appExe)) {
    if (-not (Test-Path $exe)) {
        Write-Host "[FAIL] not built: $exe" -ForegroundColor Red
        Write-Host "       run: powershell -File tools/dotnet.ps1 build KeyboardMacroTool.sln" -ForegroundColor Yellow
        Write-Host "       (or use -FromDist after running tools/publish.ps1)" -ForegroundColor Yellow
        exit 2
    }
}

# Guard: a running soak plus this hook would pollute the soak evidence.
$soakStatus = 'C:\ProgramData\KeyboardMacroTool\soak\status.soak.json'
if (Test-Path $soakStatus) {
    $age = (Get-Date) - (Get-Item $soakStatus).LastWriteTime
    if ($age.TotalMinutes -lt 3) {
        Write-Host "[WARN] a soak instance looks alive (status written $([int]$age.TotalSeconds)s ago)." -ForegroundColor Yellow
        Write-Host "       This script starts an engine WITH a keyboard hook; two hooks make the soak miss" -ForegroundColor Yellow
        Write-Host "       events. Stop the soak first, or accept that this run pollutes its evidence." -ForegroundColor Yellow
        Write-Host ""
    }
}

if (Test-Path $ConfigDir) { Remove-Item $ConfigDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $ConfigDir | Out-Null

# Fixture: two presets, each with a default app set plus one app-specific set. Names are ASCII so this
# script stays ASCII-only; the UI is perfectly happy to display them.
$fixture = @'
{
  "version": 3,
  "generator": "verify-ui",
  "presets": [
    {
      "id": "preset-a",
      "name": "Preset A (daily)",
      "apps": [
        { "id": "appset-a-default", "name": "Default", "isDefault": true, "match": [], "macros": [
          { "id": "m-a1", "name": "A default macro", "enabled": true, "group": "typing",
            "trigger": { "mode": "all", "hotkey": "ctrl+alt+f11", "partialMatch": true },
            "action": { "id": "text", "parameters": { "text": "hello from preset A" } } }
        ] },
        { "id": "appset-a-sw", "name": "CAD", "isDefault": false, "match": ["CADAPP"], "macros": [
          { "id": "m-a2", "name": "A CAD macro", "enabled": true, "group": "sw",
            "trigger": { "mode": "all", "hotkey": "ctrl+alt+f10", "partialMatch": true },
            "action": { "id": "text", "parameters": { "text": "cad" } } }
        ] },
        { "id": "appset-a-eda", "name": "EDA", "isDefault": false, "match": ["eda-pro"], "macros": [
          { "id": "m-a3", "name": "A EDA macro", "enabled": true, "group": "eda",
            "trigger": { "mode": "all", "hotkey": "ctrl+alt+f9", "partialMatch": true },
            "action": { "id": "text", "parameters": { "text": "eda" } } }
        ] }
      ]
    },
    {
      "id": "preset-b",
      "name": "Preset B (game)",
      "apps": [
        { "id": "appset-b-default", "name": "Default", "isDefault": true, "match": [], "macros": [
          { "id": "m-b1", "name": "B default macro", "enabled": true,
            "trigger": { "mode": "all", "hotkey": "ctrl+alt+f8", "partialMatch": true },
            "action": { "id": "text", "parameters": { "text": "b" } } }
        ] }
      ]
    }
  ],
  "settings": { "activePresetId": "preset-a", "foregroundPollMs": 300, "logRetainDays": 7, "logTriggers": true }
}
'@

Set-Content -Path (Join-Path $ConfigDir 'engine.json') -Value $fixture -Encoding UTF8

Write-Host "config dir : $ConfigDir"
Write-Host "profile    : $Profile   (pipe: kmt-engine-$Profile)"
Write-Host "engine     : $engineExe"
Write-Host "app        : $appExe"
Write-Host ""

$engine = Start-Process -FilePath $engineExe -ArgumentList @('--profile', $Profile, '--config-dir', $ConfigDir, '--status-interval', '1', '--heartbeat', '0', '--no-tray') -PassThru -WindowStyle Hidden
Start-Sleep -Seconds 3

if ($engine.HasExited) {
    Write-Host "[FAIL] engine exited immediately with code $($engine.ExitCode)" -ForegroundColor Red
    exit 4
}

Write-Host "engine pid : $($engine.Id)"
Write-Host ""

$app = Start-Process -FilePath $appExe -ArgumentList @('--profile', $Profile, '--config-dir', $ConfigDir, '--engine', $engineExe) -PassThru
Start-Sleep -Seconds 5

if ($app.HasExited) {
    Write-Host "[FAIL] the config UI exited immediately with code $($app.ExitCode)" -ForegroundColor Red
    if (-not $engine.HasExited) { Stop-Process -Id $engine.Id -Force }
    exit 5
}

Write-Host "app pid    : $($app.Id)  (the config window should be on screen now)" -ForegroundColor Green
Write-Host ""
Write-Host "===================== manual checklist ====================="
Write-Host " 1. UI shows three panes: presets/app sets on the left, macro list in the"
Write-Host "    middle, editor on the right."
Write-Host " 2. Switch the top combo to 'Preset B (game)': the status bar and the tray"
Write-Host "    menu checkmark follow within a second."
Write-Host " 3. In the top 'app set' combo pick 'CAD', then 'Auto':"
Write-Host "    the status line shows (manual lock) then (auto)."
Write-Host " 4. Alt-Tab to CAD, then to EDA Pro, then to another window:"
Write-Host "    'foreground' and the current app set in the status line follow."
Write-Host " 5. New macro / change its hotkey with 'Record hotkey' / change its action:"
Write-Host "    the top line shows 'unsaved N items'; Ctrl+S clears it."
Write-Host " 6. After saving: engine.json changed, revision +1, and the engine log has"
Write-Host "    a CONFIG_APPLIED line (this script prints it at the end)."
Write-Host " 7. Set a group on a macro, enable/disable the whole group, search by name"
Write-Host "    and by content, toggle 'current app set only'."
Write-Host " 8. In the status pane, expand 'recent events': foreground_changed /"
Write-Host "    preset_changed / config_applied should show up as you click around."
Write-Host " 9. In 'advanced / diagnostics', toggle 'log every trigger' and save:"
Write-Host "    no restart message. Toggle 'verbose log': the save answer lists it as"
Write-Host "    'takes effect after the engine restarts'."
Write-Host "10. M3a - action pane (rendered from the plugin's own description):"
Write-Host "    a) pick the 'text' macro: exactly one multiline field, labelled with its"
Write-Host "       field key; pick 'open_app': one multiline field whose hint explains"
Write-Host "       'path|args', one target per line; pick 'key_map': a hotkey field WITH"
Write-Host "       a 'record hotkey' button."
Write-Host "    b) clear a REQUIRED field (e.g. the text of the 'text' macro) and press"
Write-Host "       Ctrl+S: saving must be REFUSED, the offending field gets focus, and"
Write-Host "       the status line says why. Put the text back and save succeeds."
Write-Host "    c) press 'test action' on a macro whose action allows it: the status line"
Write-Host "       reports the try-run result (nothing is written to the config)."
Write-Host "11. M3a - missing plugin path (only if you want to check it): rename"
Write-Host "    plugins\ next to the engine, restart the engine, reopen the UI: you get"
Write-Host "    ONE notice ('no action plugins - parameters are read-only for now,"
Write-Host "    everything else works'), the action combos show '(not in catalog: ...)'"
Write-Host "    and saving keeps those parameters untouched."
Write-Host "12. M3a - status bar shows the catalog: 'actions N / plugins M' plus an"
Write-Host "    'open plugins folder' button (the path comes from the engine)."
Write-Host "13. Close the UI window: the tray icon stays, macros keep working."
Write-Host "14. In the tray menu use 'Macro config' -> another preset: the UI (if you"
Write-Host "    reopen it) and the tray both agree on what is active."
Write-Host ""
Write-Host "Real-keyboard items (hotkey recording + leader hold) are NOT part of this"
Write-Host "checklist - they live in docs/HOTKEY-INPUT.md section 3 and tools/demo-plugins.ps1."
Write-Host "============================================================"
Write-Host ""

if ($WaitSeconds -gt 0) {
    Write-Host "non-interactive: waiting $WaitSeconds seconds, then stopping both processes"
    Start-Sleep -Seconds $WaitSeconds
}
else {
    # Tolerate a non-interactive host (redirected stdin / no console): the cleanup below still runs,
    # instead of aborting and leaving an engine plus a UI behind.
    try { Read-Host "Press Enter here when you are done (this stops both processes)" }
    catch { Write-Host "(no interactive console: waiting 30 seconds instead)"; Start-Sleep -Seconds 30 }
}

$logFile = Get-ChildItem (Join-Path $ConfigDir 'logs') -Filter 'engine-*.log' -ErrorAction SilentlyContinue |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1

if (-not $app.HasExited -and -not $Keep) { Stop-Process -Id $app.Id -Force }
if (-not $engine.HasExited -and -not $Keep) { Stop-Process -Id $engine.Id -Force }

Write-Host ""
Write-Host "===== evidence from the engine log ====="
if ($logFile) {
    $stream = New-Object System.IO.FileStream($logFile.FullName, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
    $reader = New-Object System.IO.StreamReader($stream, [System.Text.Encoding]::UTF8)
    $text = $reader.ReadToEnd()
    $reader.Close()
    $stream.Close()

    $lines = $text -split "`r?`n" | Where-Object {
        $_ -match 'FOREGROUND_CHANGED|APPSET_SWITCHED|PRESET_CHANGED|CONFIG_APPLIED|ENGINE_READY|SETTINGS_APPLIED'
    }

    if ($lines) { $lines | Select-Object -Last 40 | ForEach-Object { Write-Host "  $_" } }
    else { Write-Host "  (no matching lines yet - did you switch windows / switch presets / save?)" -ForegroundColor Yellow }
}
else {
    Write-Host "  (no engine log found in $ConfigDir\logs)" -ForegroundColor Yellow
}

Write-Host ""
Write-Host "Paste the checklist result and this log excerpt into docs\M3A-ACCEPTANCE.md section 3.2."
exit 0
