# Regression check for the watchdog false positive (see docs/M1-ACCEPTANCE.md, the liveness section).
#
# Symptom reported by the user: the engine reinstalled its keyboard hook twice within a couple of
# minutes while the machine was mostly idle. Root cause: the old liveness rule only asked "is the
# last Raw Input newer than the last hook event by more than the silence threshold?". WM_INPUT can be
# processed before the hook callback for the SAME keystroke, so the first key after an idle gap always
# looked like a dead hook. The soak log shows the six reinstalls reported "hook silent"
# 15554/68695/26176/8626/48004/24468 ms - far beyond the 5 s threshold, while the check runs on every
# Raw Input event, so a genuinely dead hook would have been caught within 5 s of the first key and
# never after 68 s.
#
# Fix: require at least 3 Raw Input events since the last hook event (one keystroke is not evidence)
# and only judge while the Raw Input channel itself is fresh.
#
# Modes:
#   -Manual : the harness idles, then waits for YOU to press a real key. This is the only mode that
#             can reproduce the race, because injected input runs the hook callback synchronously on
#             the injecting thread, so Raw Input always lands after the hook.
#   default : injected F24. Cannot reproduce the race; used only to confirm no false reinstall.
#
# Expected A/B result in -Manual mode:
#   dist (pre-fix)      -> the false reinstall reproduces (harness exit code 1)
#   Debug build (fixed) -> no reinstall, and the "races ignored" counter grows (harness exit code 0)
#
# Script is ASCII-only on purpose: Windows PowerShell 5.1 reads a BOM-less .ps1 as ANSI.

[CmdletBinding()]
param(
    [switch] $Manual,
    [int] $Rounds = 5,
    [int] $Idle = 7,
    # How long the harness waits for a real key press in -Manual mode.
    [int] $TimeoutSeconds = 60,
    # Pre-fix engine used as the "old build" case. Built on demand from $PreFixRev when missing,
    # because dist\ is republished with the fix and can no longer serve as the pre-fix binary.
    [string] $OldEngine = '',
    [string] $PreFixRev = '7f6ecea^'
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$harnessExe = Join-Path $repoRoot 'tests\Kmt.Stability.Harness\bin\Debug\net8.0-windows\Kmt.Stability.Harness.exe'
$engineNew = Join-Path $repoRoot 'src\Kmt.Engine\bin\Debug\net8.0-windows\Kmt.Engine.exe'
$fixture = Join-Path $repoRoot '.tooling\acceptance\engine.json'
if ([string]::IsNullOrWhiteSpace($OldEngine)) { $OldEngine = Join-Path $repoRoot '.tooling\pre-fix\Kmt.Engine.exe' }

foreach ($path in @($harnessExe, $engineNew, $fixture)) {
    if (-not (Test-Path $path)) {
        Write-Host "[FAIL] missing: $path" -ForegroundColor Red
        exit 2
    }
}

function Build-PreFixEngine {
    # The frozen dist copy was overwritten by the fix, so the "old build" case is rebuilt from git.
    # A separate worktree keeps the fix from being reverted in the main checkout.
    $workTree = Join-Path $repoRoot '.tooling\pre-fix-src'
    $outputDir = Split-Path -Parent $OldEngine

    # git and dotnet both write ordinary progress to stderr; with ErrorActionPreference=Stop that is
    # fatal in PowerShell 5.1, so both calls run with Continue and are judged by their exit code.
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'

    try {
        if (-not (Test-Path $workTree)) {
            Write-Host "building the pre-fix engine from $PreFixRev (git worktree)..."
            # Git may not be on PATH in a restricted session: resolve it explicitly instead of
            # letting a bare "git" fail with CommandNotFoundException.
            $git = @(
                'C:\Program Files\Git\cmd\git.exe',
                'C:\Program Files (x86)\Git\cmd\git.exe',
                (Join-Path $env:LOCALAPPDATA 'Programs\Git\cmd\git.exe')
            ) | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
            if (-not $git) { $git = 'git' }

            & $git -C $repoRoot worktree add --detach $workTree $PreFixRev 2>&1 | ForEach-Object { "    $_" }
            if ($LASTEXITCODE -ne 0) { return $false }
        }

        Write-Host "publishing the pre-fix engine to $outputDir ..."
        & (Join-Path $repoRoot 'tools\dotnet.ps1') publish (Join-Path $workTree 'src\Kmt.Engine\Kmt.Engine.csproj') -c Release -o $outputDir 2>&1 | ForEach-Object { "    $_" }
        if ($LASTEXITCODE -ne 0) { return $false }
    }
    finally {
        $ErrorActionPreference = $previous
    }

    return (Test-Path $OldEngine)
}

if (-not (Test-Path $OldEngine)) {
    if (-not (Build-PreFixEngine)) {
        Write-Host "[FAIL] cannot build the pre-fix engine at $OldEngine" -ForegroundColor Red
        Write-Host "       do it manually: git worktree add --detach .tooling\pre-fix-src $PreFixRev"
        Write-Host "       then: tools\dotnet.ps1 publish .tooling\pre-fix-src\src\Kmt.Engine\Kmt.Engine.csproj -c Release -o .tooling\pre-fix"
        exit 2
    }
}

if (-not $Manual) {
    Write-Host 'NOTE: running in injected mode. Injected input cannot reproduce the WM_INPUT/hook race.'
    Write-Host '      The deterministic regression lives in the unit tests (tests/Kmt.Core.Tests/ChannelLivenessTests.cs).'
    Write-Host '      Re-run with -Manual to exercise the race for real (you will be asked to press a key).'
    Write-Host ''
}

function Invoke-Case([string] $label, [string] $engineExe, [string] $profile) {
    $dir = Join-Path $repoRoot ('.tooling\liveness-' + $profile)
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    Copy-Item $fixture (Join-Path $dir 'engine.json') -Force

    $statusFile = Join-Path $dir ("status.$profile.json")
    if (Test-Path $statusFile) { Remove-Item $statusFile -Force }

    Write-Host ''
    Write-Host "########## $label ##########"
    Write-Host "engine : $engineExe"
    Write-Host "profile: $profile"
    Write-Host "dir    : $dir"

    # $args is a PowerShell automatic variable: never use it for arguments.
    $engineArgs = @(
        '--no-tray',
        '--profile', $profile,
        '--config-dir', $dir,
        '--allow-injected',
        '--status-interval', '1',
        '--duration', '1800'
    )

    $process = Start-Process -FilePath $engineExe -ArgumentList $engineArgs -PassThru -WindowStyle Hidden
    Start-Sleep -Seconds 4

    if ($process.HasExited) {
        Write-Host "[FAIL] engine exited immediately with code $($process.ExitCode)" -ForegroundColor Red
        return 4
    }

    Write-Host "engine pid : $($process.Id)"

    $harnessArgs = @(
        'liveness',
        '--config-dir', $dir,
        '--profile', $profile,
        '--count', "$Rounds",
        '--idle', "$Idle",
        '--hold', '10',
        '--timeout', "$TimeoutSeconds"
    )
    if ($Manual) { $harnessArgs += '--manual' }

    $code = 0
    try {
        & $harnessExe @harnessArgs
        $code = $LASTEXITCODE
    }
    finally {
        if (-not $process.HasExited) { Stop-Process -Id $process.Id -Force }
    }

    Write-Host "[$label] harness exit code: $code"
    return $code
}

if ($Manual) {
    Write-Host 'MANUAL MODE: keep your hands off the keyboard until the prompt appears, then press any key once.'
    Write-Host ''
}

$oldCode = Invoke-Case 'OLD build (pre-fix, rebuilt from git)' $OldEngine 'liveness-old'
$newCode = Invoke-Case 'NEW build (fixed)' $engineNew 'liveness-new'

Write-Host ''
Write-Host '===== A/B summary ====='
Write-Host "old build exit code : $oldCode   (1 = the false reinstall reproduced)"
Write-Host "new build exit code : $newCode   (0 = no false reinstall and the race was exercised; 3 = race not reproduced)"

if ($newCode -eq 1) {
    Write-Host 'WATCHDOG REGRESSION: FAIL (the fixed build still reinstalls a healthy hook)' -ForegroundColor Red
    exit 1
}

if (-not $Manual) {
    Write-Host 'WATCHDOG REGRESSION: NOT APPLICABLE in injected mode (the race cannot be reproduced by injection).' -ForegroundColor Yellow
    exit 3
}

if ($newCode -eq 0 -and $oldCode -eq 1) {
    Write-Host 'WATCHDOG REGRESSION: PASS (bug reproduced on the old build, gone on the fixed build)' -ForegroundColor Green
    exit 0
}

Write-Host 'WATCHDOG REGRESSION: INCONCLUSIVE (see the per-case output above)' -ForegroundColor Yellow
exit 3
