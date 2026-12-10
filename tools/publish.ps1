# Publishes a milestone's deliverables (engine + config UI + the dlls they need) into dist\<tag>\ and
# prints the SHA256 of each artifact, so the acceptance docs can point at exactly what was tested.
#
# Why a per-milestone subdirectory: dist\ is where FROZEN artifacts live, and the M1 artifact (dist\m1)
# is still referenced by docs/M1-ACCEPTANCE.md and may still be running as the soak engine. Publishing
# M2b must not overwrite it - "which build produced this evidence" is the whole point of the hash table.
#
# Framework-dependent by default on purpose: the dev machines already have the .NET 8 desktop
# runtime, and a self-contained publish would be ~150 MB per artifact for no benefit here.
# For a package handed to somebody else (who may not have the runtime) use -SelfContained.
#
# ASCII-only on purpose (Windows PowerShell 5.1 reads BOM-less .ps1 as ANSI).
#
# Usage:
#   powershell -File tools/publish.ps1                 # Release build into dist\m3a\
#   powershell -File tools/publish.ps1 -Milestone m4   # dist\m4\
#   powershell -File tools/publish.ps1 -SelfContained   # win-x64, no .NET runtime needed on target
#   powershell -File tools/publish.ps1 -Configuration Debug

[CmdletBinding()]
param(
    [string] $Configuration = 'Release',
    [string] $Milestone = 'm3a',
    [string] $DistRoot = '',
    [switch] $SelfContained,
    # Distribution builds must not carry machine paths or symbols. Default = clean: no .pdb, and every
    # absolute source path mapped to /_/ (see the workspace rule: nothing about this machine except the
    # committer identity may reach the remote). Pass -IncludeSymbols only for a local debugging build.
    [switch] $IncludeSymbols
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot

# Build flags shared by every project in a distribution package.
$cleanArgs = @('-p:Deterministic=true')
if (-not $IncludeSymbols) {
    $cleanArgs += '-p:DebugType=none'
    $cleanArgs += ('-p:PathMap=' + $repoRoot + '=/_/')
}

if ([string]::IsNullOrWhiteSpace($DistRoot)) {
    $DistRoot = Join-Path $repoRoot 'dist'
}

$outputDirectory = Join-Path $DistRoot $Milestone

$projects = @(
    @{ Name = 'engine'; Path = 'src\Kmt.Engine\Kmt.Engine.csproj' },
    @{ Name = 'app';    Path = 'src\Kmt.App\Kmt.App.csproj' }
)

# Action plugins are NOT ProjectReferences of the engine (M3a: the host has zero built-in action
# knowledge), so publishing the engine does not bring them along. They are built and installed
# separately, into the plugins\ subdirectory the engine scans at startup.
$pluginProjects = @(
    @{ Name = 'Kmt.Plugins.KeyMap';        Path = 'src\Kmt.Plugins.KeyMap\Kmt.Plugins.KeyMap.csproj' },
    @{ Name = 'Kmt.Plugins.OpenApp';       Path = 'src\Kmt.Plugins.OpenApp\Kmt.Plugins.OpenApp.csproj' },
    @{ Name = 'Kmt.Plugins.Shell';         Path = 'src\Kmt.Plugins.Shell\Kmt.Plugins.Shell.csproj' },
    @{ Name = 'Kmt.Plugins.Text';          Path = 'src\Kmt.Plugins.Text\Kmt.Plugins.Text.csproj' },
    @{ Name = 'Kmt.Plugins.WindowTopmost'; Path = 'src\Kmt.Plugins.WindowTopmost\Kmt.Plugins.WindowTopmost.csproj' },
    @{ Name = 'Kmt.Plugins.Web';           Path = 'src\Kmt.Plugins.Web\Kmt.Plugins.Web.csproj' }
)

foreach ($project in ($projects + $pluginProjects)) {
    $full = Join-Path $repoRoot $project.Path
    if (-not (Test-Path $full)) {
        Write-Host "[FAIL] missing project: $full" -ForegroundColor Red
        exit 2
    }
}

# Only this milestone's own directory is replaced; dist\ and other milestones stay untouched.
if (Test-Path $outputDirectory) {
    Remove-Item $outputDirectory -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $outputDirectory | Out-Null

$dotnet = Join-Path $PSScriptRoot 'dotnet.ps1'

foreach ($project in $projects) {
    Write-Host "publishing $($project.Name) ($Configuration)..."
    if ($SelfContained) {
        & $dotnet publish (Join-Path $repoRoot $project.Path) -c $Configuration -o $outputDirectory `
            -r win-x64 --self-contained true -v q -nologo @cleanArgs
    }
    else {
        & $dotnet publish (Join-Path $repoRoot $project.Path) -c $Configuration -o $outputDirectory -v q -nologo @cleanArgs
    }
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

# Plugins go into their own subdirectory: that is the only place the engine looks for them.
Write-Host "installing action plugins ($Configuration)..."
& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'plugins.ps1') `
    -Configuration $Configuration -OutDirectory (Join-Path $outputDirectory 'plugins') -Quiet
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

# Belt and braces: even with DebugType=none, drop anything symbolic from a distribution package.
if (-not $IncludeSymbols) {
    Get-ChildItem $outputDirectory -Recurse -File -Filter '*.pdb' -ErrorAction SilentlyContinue |
        ForEach-Object { Remove-Item $_.FullName -Force }
}

Write-Host ""
Write-Host "===== $outputDirectory ====="
Get-ChildItem $outputDirectory -File |
    Where-Object { $_.Extension -in @('.exe', '.dll') } |
    Sort-Object Name |
    ForEach-Object {
        $hash = (Get-FileHash $_.FullName -Algorithm SHA256).Hash
        Write-Host ("  {0,-28} {1,10:N0} bytes  {2}" -f $_.Name, $_.Length, $hash)
    }

Write-Host ""
Write-Host "===== $outputDirectory\plugins ====="
Get-ChildItem (Join-Path $outputDirectory 'plugins') -File -ErrorAction SilentlyContinue |
    Sort-Object Name |
    ForEach-Object {
        $hash = (Get-FileHash $_.FullName -Algorithm SHA256).Hash
        Write-Host ("  {0,-28} {1,10:N0} bytes  {2}" -f $_.Name, $_.Length, $hash)
    }

Write-Host ""
Write-Host "artifacts : $outputDirectory"
Write-Host "other milestones left untouched:"
Get-ChildItem $DistRoot -Directory -ErrorAction SilentlyContinue |
    ForEach-Object { Write-Host "  dist\$($_.Name)" }
Write-Host "note: dist\ is git-ignored; record the hashes in docs\M3A-ACCEPTANCE.md (M1/M2B for their own milestones)"
exit 0
