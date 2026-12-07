# Registers / removes / inspects a Task Scheduler entry that starts the engine with the HIGHEST
# privileges at logon.
#
# Why this exists: HKCU\...\Run cannot autostart an elevated program without a UAC prompt at every
# logon (or it is simply ignored). A scheduled task with -RunLevel Highest is the supported way to
# get "elevated, no prompt, starts at logon".
#
# Usage:
#   powershell -File tools/autostart-task.ps1 -Status
#   powershell -File tools/autostart-task.ps1 -Install -ExePath "D:\Tools\KeyboardMacroTool-0.1.5.1\Kmt.Engine.exe"
#   powershell -File tools/autostart-task.ps1 -Remove
#
# Notes:
#   - Registering with -RunLevel Highest needs an ELEVATED shell (the script says so and exits 3).
#   - Use either this task or the UI checkbox (HKCU\...\Run), not both. Both would fight over the
#     same single-instance mutex; the loser just exits, but the logs get noisy.
#   - Elevated mode also elevates the action plugins loaded from plugins\ - see
#     docs/ELEVATED-MODE.md before making it the permanent setup.
param(
    [switch]$Install,
    [switch]$Remove,
    [switch]$Status,
    [string]$TaskName = 'KMT Engine (elevated)',
    [string]$ExePath = '',
    [string]$EngineArguments = '--allow-swallow'
)

$ErrorActionPreference = 'Stop'

function Test-Elevated {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    return (New-Object Security.Principal.WindowsPrincipal($id)).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Resolve-EnginePath {
    param([string]$Given)

    if ($Given) {
        if (-not (Test-Path -LiteralPath $Given)) { throw "engine not found: $Given" }
        return (Resolve-Path -LiteralPath $Given).Path
    }

    # 1) a running engine tells us exactly which copy is in use
    $running = Get-Process Kmt.Engine -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($running -and $running.Path) { return $running.Path }

    # 2) the usual build/publish outputs next to this repo
    $repo = Split-Path -Parent $PSScriptRoot
    foreach ($candidate in @(
            (Join-Path $repo 'dist\pack-bin\Kmt.Engine.exe'),
            (Join-Path $repo 'src\Kmt.Engine\bin\Debug\net8.0-windows\Kmt.Engine.exe'))) {
        if (Test-Path -LiteralPath $candidate) { return (Resolve-Path -LiteralPath $candidate).Path }
    }

    return ''
}

function Show-Status {
    $task = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
    if (-not $task) {
        Write-Host "not installed: '$TaskName'"
        Write-Host '  install with:  powershell -File tools/autostart-task.ps1 -Install -ExePath <Kmt.Engine.exe>'
        return 0
    }

    $info = Get-ScheduledTaskInfo -TaskName $TaskName
    Write-Host "task            : $TaskName"
    Write-Host "state           : $($task.State)"
    Write-Host "run level       : $($task.Principal.RunLevel)  (Highest = elevated, no UAC prompt at logon)"
    foreach ($action in $task.Actions) {
        Write-Host "action          : $($action.Execute) $($action.Arguments)"
        Write-Host "working dir     : $($action.WorkingDirectory)"
    }
    Write-Host "last run        : $($info.LastRunTime)   result: $($info.LastTaskResult)"
    Write-Host "next run        : $($info.NextRunTime)"
    return 0
}

function Install-Task {
    if (-not (Test-Elevated)) {
        Write-Host '[FAIL] registering a task with RunLevel=Highest needs an elevated shell.' -ForegroundColor Red
        Write-Host '       Right-click PowerShell -> Run as administrator, then run -Install again.'
        return 3
    }

    $exe = Resolve-EnginePath -Given $ExePath
    if (-not $exe) {
        Write-Host '[FAIL] cannot find Kmt.Engine.exe: pass -ExePath explicitly.' -ForegroundColor Red
        return 2
    }

    $action = New-ScheduledTaskAction -Execute $exe -Argument $EngineArguments -WorkingDirectory (Split-Path -Parent $exe)
    $trigger = New-ScheduledTaskTrigger -AtLogOn
    $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
        -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)

    Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger -Settings $settings `
        -RunLevel Highest -Description 'KeyboardMacroTool engine, elevated (no UAC prompt at logon)' -Force | Out-Null

    Write-Host "[OK] installed: $TaskName" -ForegroundColor Green
    Write-Host "     engine    : $exe $EngineArguments"
    Write-Host '     note      : elevated mode also elevates plugins from plugins\ - see docs/ELEVATED-MODE.md'
    Write-Host '     the UI checkbox (HKCU\...\Run) should stay OFF while this task is installed'
    return 0
}

function Remove-Task {
    $task = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
    if (-not $task) {
        Write-Host "nothing to remove: '$TaskName' is not installed"
        return 0
    }

    Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false
    Write-Host "[OK] removed: $TaskName" -ForegroundColor Green
    return 0
}

if ($Install) { exit (Install-Task) }
if ($Remove) { exit (Remove-Task) }
exit (Show-Status)
