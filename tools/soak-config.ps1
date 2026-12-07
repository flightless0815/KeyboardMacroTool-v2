# Builds a soak config directory: the real macros plus a few "exercise" macros that fire during
# ordinary typing, so a multi-day soak actually gets trigger traffic even when the user never presses
# the macros they configured (M1 executes no actions, so pressing them has no visible effect).
#
# Why this is needed:
#   The soak's purpose is to prove the hook survives days of real use. Typing drives the hook anyway,
#   but trigger *matching* is only exercised when something actually matches. Exercise macros keyed on
#   space / enter / backspace / common letter pairs make ordinary typing drive the matching path too.
#
# Safety: exercise macros never swallow keys and (in M1) execute nothing visible, so they cannot
# interfere with normal typing. They live in a SEPARATE config directory, so the real config stays
# untouched. They should be removed before M3 makes actions real.
#
# ASCII-only on purpose: Windows PowerShell 5.1 reads BOM-less .ps1 files as ANSI.
#
# Usage:
#   powershell -File tools\soak-config.ps1
#   powershell -File tools\soak-config.ps1 -Target "$env:ProgramData\KeyboardMacroTool\soak"
#   powershell -File tools\soak-config.ps1 -NoExercise        # copy real config only

[CmdletBinding()]
param(
    [string] $SourceDir = '',
    [string] $Target = '',
    [switch] $NoExercise,
    # One macro per letter key (a-z) so ordinary typing triggers on every keystroke. These use PARTIAL
    # matching on purpose: "contains this key" fires even while the next key is already rolling in,
    # which is what maximises trigger traffic. Real single-key macros usually use strict matching.
    [switch] $NoLetterMacros,
    # Sequence macros that all share the same held prefix (win+Lshift+copilot+<x>+<y>). They exist to
    # reproduce the "hundreds of macros" case: every one of them becomes a candidate whenever the
    # shared modifier keys are pressed, which is the shape that could actually cost time per keystroke.
    [int] $PrefixMacros = 100,
    [switch] $Force
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($SourceDir)) { $SourceDir = Join-Path $env:ProgramData 'KeyboardMacroTool' }
if ([string]::IsNullOrWhiteSpace($Target)) { $Target = Join-Path $SourceDir 'soak' }

$sourceEngine = Join-Path $SourceDir 'engine.json'
$sourceLegacy = Join-Path $SourceDir 'macros.json'

New-Item -ItemType Directory -Force -Path $Target | Out-Null

# ---------------------------------------------------------------- copy the real config
$targetEngine = Join-Path $Target 'engine.json'
$copied = ''

if (Test-Path $sourceEngine) {
    Copy-Item $sourceEngine $targetEngine -Force
    $copied = $sourceEngine
} elseif (Test-Path $sourceLegacy) {
    # Leave the v1 file for the engine to migrate on first run (it never modifies the v1 file).
    Copy-Item $sourceLegacy (Join-Path $Target 'macros.json') -Force
    Write-Host "copied v1 config; the engine will migrate it in memory on first run"
    Write-Host "run the engine once against this directory, then re-run this script to add exercise macros"
    exit 0
} else {
    Write-Host "[FAIL] no engine.json or macros.json under $SourceDir" -ForegroundColor Red
    exit 2
}

Write-Host "source config : $copied"
Write-Host "soak config   : $targetEngine"

if ($NoExercise) {
    Write-Host "exercise macros: skipped (-NoExercise)"
    exit 0
}

# ---------------------------------------------------------------- add exercise macros
$doc = Get-Content $targetEngine -Raw -Encoding UTF8 | ConvertFrom-Json

function New-ExerciseMacro([string] $id, [string] $name, [string] $mode, [string] $hotkey, [bool] $partial = $false) {
    return [pscustomobject]@{
        id      = $id
        name    = $name
        enabled = $true
        trigger = [pscustomobject]@{
            mode              = $mode
            hotkey            = $hotkey
            partialMatch      = $partial
            blockOriginal     = $false
            sequenceTimeoutMs = 3000
        }
        action  = [pscustomobject]@{
            id         = 'text'
            parameters = [pscustomobject]@{ text = '' }
        }
    }
}

$exercise = @(
    (New-ExerciseMacro 'soak-space'     'soak: space (typing exercise, remove before M3)'     'all'      'space'),
    (New-ExerciseMacro 'soak-enter'     'soak: enter (typing exercise, remove before M3)'     'all'      'enter'),
    (New-ExerciseMacro 'soak-backspace' 'soak: backspace (typing exercise, remove before M3)' 'all'      'backspace'),
    (New-ExerciseMacro 'soak-th'        'soak: t+h (typing exercise, remove before M3)'       'sequence' 't+h'),
    (New-ExerciseMacro 'soak-er'        'soak: e+r (typing exercise, remove before M3)'       'sequence' 'e+r'),
    (New-ExerciseMacro 'soak-ing'       'soak: i+n+g (typing exercise, remove before M3)'     'sequence' 'i+n+g')
)

# one macro per letter key: every keystroke of ordinary typing fires exactly one macro
if (-not $NoLetterMacros) {
    foreach ($code in 97..122) {
        $letter = [char][int]$code
        $exercise += (New-ExerciseMacro "soak-key-$letter" "soak: key $letter (per-key exercise, remove before M3)" 'all' "$letter" $true)
    }
}

# macros sharing one held prefix: makes the modifier keys carry a long candidate list
if ($PrefixMacros -gt 0) {
    for ($i = 0; $i -lt $PrefixMacros; $i++) {
        $x = [char][int](97 + ($i % 26))
        $y = [char][int](97 + [int]($i / 26) % 26)
        $n = $i + 1
        $exercise += (New-ExerciseMacro "soak-prefix-$n" "soak: prefix $n (shared-prefix exercise, remove before M3)" 'sequence' "win+Lshift+copilot+$x+$y")
    }
}

$existingIds = @($doc.macros | ForEach-Object { $_.id })
$added = 0
foreach ($macro in $exercise) {
    if ($existingIds -contains $macro.id) { continue }
    $doc.macros += $macro
    $added++
}

$doc.generator = 'soak-config'
$json = $doc | ConvertTo-Json -Depth 8
Set-Content -Path $targetEngine -Value $json -Encoding UTF8

Write-Host "macros total  : $($doc.macros.Count) (added $added exercise macro(s))"
Write-Host ""
Write-Host "what the exercise macros do:"
Write-Host "  - space / enter / backspace: one trigger each, strict matching"
Write-Host "  - t+h, e+r, i+n+g: sequence triggers, strict matching"
if (-not $NoLetterMacros) {
    Write-Host "  - a..z: one macro per letter key, PARTIAL matching, so every keystroke of ordinary"
    Write-Host "          typing fires a trigger (this is what produces real trigger volume)"
}
if ($PrefixMacros -gt 0) {
    Write-Host "  - $PrefixMacros macros all sharing the held prefix win+Lshift+copilot+<x>+<y>:"
    Write-Host "          reproduces the 'hundreds of macros' case, where pressing a shared modifier"
    Write-Host "          makes the engine scan every one of them"
}
Write-Host ""
Write-Host "They never swallow keys, and in M1 they run nothing. Names carry 'remove before M3'."
Write-Host ""
Write-Host "soak command:"
Write-Host "  Start-Process 'dist\Kmt.Engine.exe' -ArgumentList '--profile soak --config-dir `"$Target`" --status-interval 60 --heartbeat 300'"
