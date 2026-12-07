# Installs / removes a per-user autostart entry for the engine, so a multi-day soak accumulates
# evidence on its own while the PC is used normally.
#
# What it writes (only this, and only for the current user):
#   HKCU\Software\Microsoft\Windows\CurrentVersion\Run  ->  KmtEngineSoak = "<dist>\Kmt.Engine.exe" --profile soak ...
#
# It points at the PUBLISHED copy under dist\ (not the development build), so the soak keeps running
# the same frozen binary while the sources keep changing.
#
# ASCII-only on purpose: Windows PowerShell 5.1 reads BOM-less .ps1 files as ANSI.
#
# Usage:
#   powershell -File tools\autostart.ps1 -Status                 # show current state
#   powershell -File tools\autostart.ps1 -Install                # tray mode (recommended)
#   powershell -File tools\autostart.ps1 -Install -NoTray        # no icon at all
#   powershell -File tools\autostart.ps1 -Remove                 # remove the entry

[CmdletBinding()]
param(
    [switch] $Install,
    [switch] $Remove,
    [switch] $Status,
    [switch] $NoTray,
    [string] $Profile = 'soak',
    # Point the autostarted engine at a specific config directory. Left empty, the soak config
    # (ProgramData\KeyboardMacroTool\soak) is used when it exists, otherwise the default directory.
    [string] $ConfigDir = '',
    [int] $StatusIntervalSeconds = 60,
    [int] $HeartbeatSeconds = 300
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$engineExe = Join-Path $repoRoot 'dist\Kmt.Engine.exe'
$harnessExe = Join-Path $repoRoot 'tests\Kmt.Stability.Harness\bin\Debug\net8.0-windows\Kmt.Stability.Harness.exe'

$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$valueName = 'KmtEngineSoak'

function Show-Status {
    # Resolve the config dir exactly like -Install does, so the report reads the directory the
    # autostart entry actually points at.
    $soakConfig = Join-Path (Join-Path $env:ProgramData 'KeyboardMacroTool') 'soak'
    $effectiveConfig = $ConfigDir
    if ([string]::IsNullOrWhiteSpace($effectiveConfig) -and (Test-Path (Join-Path $soakConfig 'engine.json'))) {
        $effectiveConfig = $soakConfig
    }

    try {
        $current = (Get-ItemProperty -Path $runKey -Name $valueName -ErrorAction SilentlyContinue).$valueName
    } catch {
        $current = $null
    }

    if ($null -eq $current) {
        Write-Host "autostart: NOT installed"
    } else {
        Write-Host "autostart: $current"
    }

    $running = Get-Process Kmt.Engine -ErrorAction SilentlyContinue
    if ($running) {
        Write-Host "engine running: pid $($running.Id -join ', ')"
    } else {
        Write-Host "engine running: no"
    }

    Write-Host ""
    Write-Host "report (from $(if ([string]::IsNullOrWhiteSpace($effectiveConfig)) { 'the default config dir' } else { $effectiveConfig })):"
    if (Test-Path $harnessExe) {
        # Must read the SAME config dir the autostart entry uses; otherwise this shows a stale status
        # file from a different directory and looks like nothing changed.
        if ([string]::IsNullOrWhiteSpace($effectiveConfig)) {
            & $harnessExe report --profile $Profile
        } else {
            & $harnessExe report --profile $Profile --config-dir $effectiveConfig
        }
    } else {
        Write-Host "  (harness not built yet)"
    }
}

if ($Remove) {
    if ((Get-ItemProperty -Path $runKey -Name $valueName -ErrorAction SilentlyContinue)) {
        Remove-ItemProperty -Path $runKey -Name $valueName
        Write-Host "removed autostart entry '$valueName'"
    } else {
        Write-Host "autostart entry '$valueName' was not present"
    }
    Write-Host "note: a running engine is not stopped by this; stop it from the tray menu or Task Manager."
    exit 0
}

if ($Install) {
    if (-not (Test-Path $engineExe)) {
        Write-Host "[FAIL] published engine not found: $engineExe" -ForegroundColor Red
        Write-Host "       run: powershell -File tools/dotnet.ps1 publish src\Kmt.Engine\Kmt.Engine.csproj -c Release -o dist"
        exit 2
    }

    $arguments = "--profile $Profile --status-interval $StatusIntervalSeconds --heartbeat $HeartbeatSeconds"
    if ($NoTray) { $arguments += ' --no-tray' }

    $soakConfig = Join-Path (Join-Path $env:ProgramData 'KeyboardMacroTool') 'soak'
    $effectiveConfig = $ConfigDir
    if ([string]::IsNullOrWhiteSpace($effectiveConfig) -and (Test-Path (Join-Path $soakConfig 'engine.json'))) {
        $effectiveConfig = $soakConfig
    }
    if (-not [string]::IsNullOrWhiteSpace($effectiveConfig)) {
        $arguments += ' --config-dir "' + $effectiveConfig + '"'
    }

    $command = '"' + $engineExe + '" ' + $arguments

    New-Item -Path $runKey -Force | Out-Null
    Set-ItemProperty -Path $runKey -Name $valueName -Value $command

    Write-Host "installed autostart entry '$valueName':"
    Write-Host "  $command"
    Write-Host ""
    Write-Host "config dir: $(if ([string]::IsNullOrWhiteSpace($effectiveConfig)) { 'default (ProgramData\KeyboardMacroTool)' } else { $effectiveConfig })"
    if ([string]::IsNullOrWhiteSpace($effectiveConfig)) {
        Write-Host "  tip: run tools\soak-config.ps1 first to get a config with typing-exercise macros,"
        Write-Host "       then re-run this installer so the soak actually sees trigger traffic."
    }
    Write-Host ""
    Write-Host "mode: $(if ($NoTray) { 'no tray icon (stops only via Task Manager - a kill is recorded as an unclean session)' } else { 'tray icon (recommended: visible liveness, clean exit from the tray menu)' })"
    Write-Host ""
    Write-Host "It starts at your next logon. To start it right now:"
    Write-Host "  Start-Process '$engineExe' -ArgumentList '$arguments'"
    Write-Host ""
    Write-Host "Check the accumulated evidence any time with:"
    Write-Host "  powershell -File tools\autostart.ps1 -Status"
    Write-Host "Remove it any time with:"
    Write-Host "  powershell -File tools\autostart.ps1 -Remove"
    exit 0
}

Show-Status
exit 0
