<#
.SYNOPSIS
    Packs edgecli and mcp-edge from this checkout and installs them as global .NET tools, without publishing.
.DESCRIPTION
    Also builds edgecli-fast, a NativeAOT client that hands commands to the edgecli background service
    without starting the .NET runtime. A running service keeps the installed files open, so it is stopped first.
.EXAMPLE
    .\scripts\install-local.ps1 -Version 0.1.0-local.1
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $Version
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$packDirectory = Join-Path ([IO.Path]::GetTempPath()) 'edgemcp-local-pack'
$nativePublishDirectory = Join-Path ([IO.Path]::GetTempPath()) 'edgecli-fast-publish'
if (Test-Path $packDirectory) { Remove-Item $packDirectory -Recurse -Force }

$toolsRoot = Join-Path $env:USERPROFILE '.dotnet\tools'
Get-Process -Name edgecli -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -and $_.Path.StartsWith($toolsRoot, [StringComparison]::OrdinalIgnoreCase) } |
    ForEach-Object { Stop-Process -Id $_.Id -Force }

foreach ($project in 'src\EdgeMcp.CLI\EdgeMcp.CLI.csproj', 'src\EdgeMcp.McpServer\EdgeMcp.McpServer.csproj') {
    & dotnet pack (Join-Path $repoRoot $project) -c Release -o $packDirectory "-p:Version=$Version" -nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "Packing $project failed." }
}

$nativeRuntime = if ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq 'Arm64') { 'win-arm64' } else { 'win-x64' }
& dotnet publish (Join-Path $repoRoot 'src\EdgeMcp.CLI.Native\EdgeMcp.CLI.Native.csproj') -c Release -r $nativeRuntime -o $nativePublishDirectory -nologo -v q
if ($LASTEXITCODE -ne 0) { throw "Native AOT publish of edgecli-fast failed." }

foreach ($id in 'EdgeMcp.CLI', 'EdgeMcp.McpServer') {
    $installed = (& dotnet tool list --global) -match "^\s*$([regex]::Escape($id.ToLowerInvariant()))\s"
    $verb = if ($installed) { 'update' } else { 'install' }
    & dotnet tool $verb --global $id --add-source $packDirectory --version $Version
    if ($LASTEXITCODE -ne 0) { throw "Installing $id failed." }
}

$managedCliPath = (Get-Command edgecli -ErrorAction Stop).Source
Copy-Item (Join-Path $nativePublishDirectory 'edgecli-fast.exe') (Join-Path (Split-Path -Parent $managedCliPath) 'edgecli-fast.exe') -Force
$configurationDirectory = Join-Path $env:LOCALAPPDATA 'edgemcp'
New-Item -ItemType Directory -Path $configurationDirectory -Force | Out-Null
# edgecli-fast derives the service pipe name from this version, so it only talks to the matching build.
Set-Content -Path (Join-Path $configurationDirectory 'native-client.txt') -Encoding utf8 -Value $managedCliPath, $Version

Remove-Item $packDirectory -Recurse -Force
Remove-Item $nativePublishDirectory -Recurse -Force
Write-Host "Installed edgecli, edgecli-fast and mcp-edge $Version from this checkout."
