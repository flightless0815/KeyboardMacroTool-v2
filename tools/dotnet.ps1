# Wrapper around the dotnet CLI. Three environment problems are handled here:
#   1) The dotnet.exe first on PATH is C:\Program Files (x86)\dotnet (runtime only, no SDK),
#      so this script always uses the x64 one.
#   2) The file sandbox forbids writing to the user profile, and the CLI writes first-run
#      sentinel files into ~/.dotnet, so DOTNET_CLI_HOME and NUGET_PACKAGES are redirected
#      into .tooling/ inside the repo (git-ignored).
#   3) MSBuild worker nodes, the MSBuild server and the Roslyn compiler server all talk over
#      named pipes, which are blocked in this sandbox. Symptoms are silent build failures with
#      "0 errors" and a log that just stops. So builds are forced into a single node
#      (-m:1) and both servers are disabled.
#
# Deliberately no param() block: arguments are forwarded verbatim, so flags such as
# "-v m" or "--version" reach the CLI instead of being bound as script parameters.
#
# NOTE: keep this file ASCII-only. Windows PowerShell 5.1 reads BOM-less .ps1 files as ANSI,
#       which corrupts non-ASCII characters and can break parsing.
#
# Usage:
#   powershell -File tools/dotnet.ps1 build KeyboardMacroTool.sln
#   powershell -File tools/dotnet.ps1 run --project tests/Kmt.Core.Tests

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$toolRoot = Join-Path $repoRoot '.tooling'
$dotnet = 'C:\Program Files\dotnet\dotnet.exe'

if (-not (Test-Path $dotnet)) {
    Write-Error "x64 dotnet not found at $dotnet. Install the .NET 8 SDK first."
    exit 1
}

New-Item -ItemType Directory -Force -Path $toolRoot | Out-Null
$env:DOTNET_CLI_HOME = $toolRoot
$env:NUGET_PACKAGES = Join-Path $toolRoot 'nuget-packages'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
$env:MSBUILDDISABLENODEREUSE = '1'

$forwarded = @($args)
$multiNodeCommands = @('build', 'restore', 'test', 'publish', 'pack', 'clean')

if ($forwarded.Count -gt 0 -and $multiNodeCommands -contains $forwarded[0]) {
    $hasMaxCpu = $false
    foreach ($a in $forwarded) { if ($a -match '^(-m|--maxcpucount|-maxcpucount)') { $hasMaxCpu = $true } }
    if (-not $hasMaxCpu) { $forwarded += '-m:1' }

    $hasSharedComp = $false
    foreach ($a in $forwarded) { if ($a -match 'UseSharedCompilation') { $hasSharedComp = $true } }
    if (-not $hasSharedComp) { $forwarded += '-p:UseSharedCompilation=false' }
}

& $dotnet @forwarded
exit $LASTEXITCODE
