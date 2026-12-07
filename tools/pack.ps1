# Packs the current build into one zip that can be handed to somebody else. The zip is written
# **only** into the workspace's history folder (one file per version) - the project's build area (dist\)
# keeps build output and must not hold a package around.
#
# Why a separate script instead of "publish then zip by hand": the package must contain a few things the
# publish output does not (a reader-facing README, the launchers, an isolated demo config), and the next
# person to pack it should not have to remember which files those are.
#
# ASCII-only on purpose (Windows PowerShell 5.1 reads BOM-less .ps1 as ANSI).
#
# Usage:
#   powershell -File tools/pack.ps1                     # ..\KeyboardMacroTool_v2_HistoryVersions\KeyboardMacroTool-<version>.zip
#   powershell -File tools/pack.ps1 -SelfContained      # ...-selfcontained.zip (no .NET runtime needed)
#   powershell -File tools/pack.ps1 -SkipPublish        # reuse dist\pack-bin (fast re-pack after doc edits)
#   powershell -File tools/pack.ps1 -ZipRoot D:\somewhere\<folder>   # write the zip somewhere else

[CmdletBinding()]
param(
    [string] $Configuration = 'Release',
    [switch] $SelfContained,
    [switch] $SkipPublish,
    [string] $DistRoot = '',
    [string] $HistoryRoot = '',
    [string] $ZipRoot = ''
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$tools = $PSScriptRoot

if ([string]::IsNullOrWhiteSpace($DistRoot)) {
    $DistRoot = Join-Path $repoRoot 'dist'
}

# Default history folder: a sibling of the repo, named like the v1 tool's release folder.
if ([string]::IsNullOrWhiteSpace($HistoryRoot)) {
    $HistoryRoot = Join-Path (Split-Path -Parent $repoRoot) 'KeyboardMacroTool_v2_HistoryVersions'
}

function Fail([string] $message) {
    Write-Host "[FAIL] $message" -ForegroundColor Red
    exit 2
}

# ---- 1. version + package name ----------------------------------------------------------------
# Version has exactly one source of truth: Directory.Build.props.
$propsPath = Join-Path $repoRoot 'Directory.Build.props'
if (-not (Test-Path $propsPath)) { Fail "missing $propsPath" }

$version = ([xml](Get-Content $propsPath -Raw)).Project.PropertyGroup.Version
if ([string]::IsNullOrWhiteSpace($version)) { Fail "no <Version> in Directory.Build.props" }

$packageName = "KeyboardMacroTool-$version"
if ($SelfContained) { $packageName += '-selfcontained' }

# The zip goes **only** to the history folder (one file per version, like the v1 tool's release folder).
# The project's build area (dist\) must not keep a package around: it is build output, and a package
# sitting there looks like something to ship even after it has been superseded. Use -ZipRoot to override.
$zipRoot = if ([string]::IsNullOrWhiteSpace($ZipRoot)) { $HistoryRoot } else { $ZipRoot }
$zipPath = Join-Path $zipRoot "$packageName.zip"

# Staging stays in the build area on purpose (it is plain build output) and is deleted after zipping.
$stageRoot = Join-Path $DistRoot 'pack'
$stage = Join-Path $stageRoot $packageName

# ---- 2. publish (engine + app + plugins) ------------------------------------------------------
$packBin = Join-Path $DistRoot 'pack-bin'
if (-not $SkipPublish) {
    $publishArgs = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $tools 'publish.ps1'),
                     '-Configuration', $Configuration, '-Milestone', 'pack-bin')
    if ($SelfContained) { $publishArgs += '-SelfContained' }

    Write-Host "===== publishing ($Configuration$(if ($SelfContained) { ', self-contained' })) ====="
    # Absolute path on purpose: PATH may not contain the Windows PowerShell directory (restricted
    # sessions), and a bare "powershell" child then fails to start.
    & (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe') @publishArgs
    if ($LASTEXITCODE -ne 0) { Fail "publish failed with exit code $LASTEXITCODE" }
}
else {
    Write-Host "===== reusing $packBin (-SkipPublish) ====="
}

if (-not (Test-Path (Join-Path $packBin 'Kmt.Engine.exe'))) { Fail "no Kmt.Engine.exe in $packBin" }

# One DLL = one function: every shipped plugin must be present, because a missing DLL silently
# drops that action from the config UI (the engine still starts - plugins are optional).
$expectedPlugins = @('Kmt.Plugins.KeyMap', 'Kmt.Plugins.OpenApp', 'Kmt.Plugins.Shell',
                     'Kmt.Plugins.Text', 'Kmt.Plugins.Web', 'Kmt.Plugins.WindowTopmost')
foreach ($plugin in $expectedPlugins) {
    if (-not (Test-Path (Join-Path $packBin "plugins\$plugin.dll"))) { Fail "no $plugin.dll in $packBin\plugins" }
}

# ---- 3. stage: binaries + reader-facing files -------------------------------------------------
Write-Host ""
Write-Host "===== staging $stage ====="
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force -Path $stage | Out-Null
Copy-Item (Join-Path $packBin '*') $stage -Recurse -Force

$docs = Join-Path $repoRoot 'docs'
Copy-Item (Join-Path $docs 'PACKAGE-README.md') (Join-Path $stage 'README.md') -Force
Copy-Item (Join-Path $docs 'USAGE.md') (Join-Path $stage 'USAGE.md') -Force
Copy-Item (Join-Path $docs 'CHANGELOG.md') (Join-Path $stage 'VERSION.md') -Force

# Plugin authoring guide travels with the package: the plugins\ folder is where somebody who wants
# to extend this tool starts, and that README points here for the full contract.
Copy-Item (Join-Path $docs 'PLUGIN-AUTHORING.md') (Join-Path $stage 'PLUGIN-AUTHORING.md') -Force

# Elevated-mode guide travels too: 0.1.5.1 added the "run as administrator" entry points (elevated
# autostart task + tray restart); the capability matrix and the plugin risk note belong in the package.
Copy-Item (Join-Path $docs 'ELEVATED-MODE.md') (Join-Path $stage 'ELEVATED-MODE.md') -Force

# VERSION is generated from Directory.Build.props: the version has exactly one source of truth.
Set-Content -Path (Join-Path $stage 'VERSION') -Value $version -Encoding ASCII -NoNewline

$packaging = Join-Path $repoRoot 'packaging'
foreach ($item in @('start-engine.cmd', 'start-ui.cmd', 'start-demo.cmd', 'examples')) {
    $source = Join-Path $packaging $item
    if (-not (Test-Path $source)) { Fail "missing packaging item: $source" }
    Copy-Item $source $stage -Recurse -Force
}

# plugins\README.md: the short guide for somebody who wants to write their own action plugin
# (project skeleton, where the DLL goes, how to confirm it loaded, common failures).
$pluginsReadme = Join-Path $packaging 'plugins-README.md'
if (-not (Test-Path $pluginsReadme)) { Fail "missing packaging item: $pluginsReadme" }
Copy-Item $pluginsReadme (Join-Path $stage 'plugins\README.md') -Force

# plugins\_template\: uncompiled plugin source (csproj + module + its own README) so somebody who
# wants to extend the tool starts from something that already compiles. It sits in a SUBfolder on
# purpose: the engine only loads plugins\*.dll (top directory only), so it is never loaded.
$pluginsTemplate = Join-Path $packaging 'plugins-template'
if (-not (Test-Path $pluginsTemplate)) { Fail "missing packaging item: $pluginsTemplate" }
Copy-Item $pluginsTemplate (Join-Path $stage 'plugins\_template') -Recurse -Force

# ---- 4. zip (into the history folder) ----------------------------------------------------------
Write-Host ""
Write-Host "===== zipping into $zipRoot ====="
New-Item -ItemType Directory -Force -Path $zipRoot | Out-Null

$replaced = Test-Path $zipPath
if ($replaced) { Remove-Item $zipPath -Force }
Compress-Archive -Path $stage -DestinationPath $zipPath -CompressionLevel Optimal

$zip = Get-Item $zipPath
$hash = (Get-FileHash $zipPath -Algorithm SHA256).Hash

Write-Host ""
Write-Host "package : $($zip.FullName)"
Write-Host ("size    : {0:N1} MB" -f ($zip.Length / 1MB))
Write-Host "sha256  : $hash"
if ($replaced) { Write-Host "note    : replaced the previous build of $packageName" }
Write-Host ""
Write-Host "contents (root):"
Get-ChildItem $stage | Sort-Object Name | ForEach-Object {
    $kind = if ($_.PSIsContainer) { '<dir>' } else { '{0:N0} bytes' -f $_.Length }
    Write-Host ("  {0,-24} {1}" -f $_.Name, $kind)
}

# ---- 5. leave the build area clean --------------------------------------------------------------
# The package must NOT stay in the project's build area: dist\ holds build output, and a zip sitting
# there looks shippable long after it has been superseded. Staging is deleted here.
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
Write-Host ""
Write-Host "staging : removed ($stage)"
Write-Host "note    : the zip lives only in the history folder; dist\ keeps build output, not packages"

Write-Host ""
Write-Host "history folder:"
Get-ChildItem $HistoryRoot -Filter '*.zip' | Sort-Object Name | ForEach-Object {
    Write-Host ("  {0,-34} {1,8:N0} KB  {2}" -f $_.Name, ($_.Length / 1KB), $_.LastWriteTime.ToString('yyyy-MM-dd HH:mm'))
}

exit 0
