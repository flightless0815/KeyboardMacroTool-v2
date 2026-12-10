# Builds the action-plugin assemblies and installs their DLLs into a plugins\ directory.
#
# Why a script and not a ProjectReference: the engine must NOT reference any action implementation
# (M3a boundary: "host has zero built-in action knowledge"). A ProjectReference would put the plugin
# types on the host's compile path - exactly what the boundary forbids. So the plugins are built
# separately and their DLLs are *dropped next to* the engine, which loads them the same way it would
# load a third-party plugin.
#
# Default target is the engine's dev output (src\Kmt.Engine\bin\<cfg>\net8.0-windows\plugins), which is
# what PluginHost.DefaultDirectory resolves to when you run the engine from its own build output.
# publish.ps1 calls this with -OutDirectory to fill dist\<milestone>\plugins instead.
#
# ASCII-only on purpose (Windows PowerShell 5.1 reads BOM-less .ps1 as ANSI).
#
# Usage:
#   powershell -File tools/plugins.ps1                    # Debug -> engine bin\Debug\...\plugins
#   powershell -File tools/plugins.ps1 -Configuration Release
#   powershell -File tools/plugins.ps1 -OutDirectory dist\m3\plugins

[CmdletBinding()]
param(
    [string] $Configuration = 'Debug',
    [string] $OutDirectory = '',
    # Distribution packages must not carry machine paths or symbols; -IncludeSymbols is for a local
    # debugging build only (same rule as publish.ps1).
    [switch] $IncludeSymbols,
    [switch] $Quiet
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot

$cleanArgs = @('-p:Deterministic=true')
if (-not $IncludeSymbols) {
    $cleanArgs += '-p:DebugType=none'
    $cleanArgs += ('-p:PathMap=' + $repoRoot + '=/_/')
}

# Plugin projects: assembly name -> project path + TFM folder in its build output.
# One DLL = one function: every shipped feature is its own plugin project (the three legacy
# built-ins text / open_app / key_map are just ordinary plugins too).
# Most plugins target net8.0; the window-topmost one needs WinForms, so it is net8.0-windows.
$plugins = @(
    @{ Name = 'Kmt.Plugins.KeyMap';        Path = 'src\Kmt.Plugins.KeyMap\Kmt.Plugins.KeyMap.csproj';                 Tfm = 'net8.0' },
    @{ Name = 'Kmt.Plugins.OpenApp';       Path = 'src\Kmt.Plugins.OpenApp\Kmt.Plugins.OpenApp.csproj';               Tfm = 'net8.0' },
    @{ Name = 'Kmt.Plugins.Shell';         Path = 'src\Kmt.Plugins.Shell\Kmt.Plugins.Shell.csproj';                   Tfm = 'net8.0' },
    @{ Name = 'Kmt.Plugins.Text';          Path = 'src\Kmt.Plugins.Text\Kmt.Plugins.Text.csproj';                     Tfm = 'net8.0' },
    @{ Name = 'Kmt.Plugins.Web';           Path = 'src\Kmt.Plugins.Web\Kmt.Plugins.Web.csproj';                       Tfm = 'net8.0' },
    @{ Name = 'Kmt.Plugins.WindowTopmost'; Path = 'src\Kmt.Plugins.WindowTopmost\Kmt.Plugins.WindowTopmost.csproj';   Tfm = 'net8.0-windows' }
)

if ([string]::IsNullOrWhiteSpace($OutDirectory)) {
    $OutDirectory = Join-Path $repoRoot "src\Kmt.Engine\bin\$Configuration\net8.0-windows\plugins"
} elseif (-not [System.IO.Path]::IsPathRooted($OutDirectory)) {
    $OutDirectory = Join-Path $repoRoot $OutDirectory
}

foreach ($plugin in $plugins) {
    $full = Join-Path $repoRoot $plugin.Path
    if (-not (Test-Path $full)) {
        Write-Host "[FAIL] missing plugin project: $full" -ForegroundColor Red
        exit 2
    }
}

$dotnet = Join-Path $PSScriptRoot 'dotnet.ps1'

foreach ($plugin in $plugins) {
    if (-not $Quiet) { Write-Host "building $($plugin.Name) ($Configuration)..." }
    & $dotnet build (Join-Path $repoRoot $plugin.Path) -c $Configuration -v q -nologo @cleanArgs
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

New-Item -ItemType Directory -Force -Path $OutDirectory | Out-Null

# Remove plugins we no longer build, so a renamed plugin cannot keep loading from a stale copy.
# Only our own Kmt.Plugins.* files are touched - a third-party DLL dropped in here stays.
Get-ChildItem $OutDirectory -Filter 'Kmt.Plugins.*.dll' -File -ErrorAction SilentlyContinue | ForEach-Object {
    if ($plugins.Name -notcontains $_.BaseName) {
        Write-Host "  removing stale plugin: $($_.Name)"
        Remove-Item $_.FullName -Force
    }
}

$installed = @()
foreach ($plugin in $plugins) {
    $source = Join-Path $repoRoot "src\$($plugin.Name)\bin\$Configuration\$($plugin.Tfm)\$($plugin.Name).dll"
    if (-not (Test-Path $source)) {
        Write-Host "[FAIL] plugin output not found: $source" -ForegroundColor Red
        exit 3
    }

    $target = Join-Path $OutDirectory "$($plugin.Name).dll"
    Copy-Item $source $target -Force
    $installed += Get-Item $target
}

if (-not $Quiet) {
    Write-Host ""
    Write-Host "===== $OutDirectory ====="
    foreach ($file in ($installed | Sort-Object Name)) {
        $hash = (Get-FileHash $file.FullName -Algorithm SHA256).Hash
        Write-Host ("  {0,-28} {1,10:N0} bytes  {2}" -f $file.Name, $file.Length, $hash)
    }

    Write-Host ""
    Write-Host "plugins installed: $($installed.Count)"
}

exit 0
