[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Debug',

    [switch] $PrepareOnly
)

$ErrorActionPreference = 'Stop'
if (-not $IsWindows -or [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64')
{
    throw 'The developer desktop launcher requires Windows x64 (the supported MXC runtime).'
}

$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'Phantom.Workspaces\Phantom.Workspaces.csproj'
$rid = 'win-x64'
$output = Join-Path $root "Phantom.Workspaces\bin\$Configuration\desktop"
$payload = Join-Path $output 'publish'
$artifacts = Join-Path $output 'artifacts'
$app = Join-Path $payload 'Phantom.Workspaces.exe'

$previous = $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH
try
{
    $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'
    # Avalonia's generated resources must finish compiling before dependent projects consume the assemblies.
    dotnet publish $project -c $Configuration -r $rid --disable-build-servers -m:1 `
        -p:UseSharedCompilation=false -p:UseArtifactsOutput=true "-p:ArtifactsPath=$artifacts" -o $payload
    if ($LASTEXITCODE -ne 0) { throw "Desktop publish failed (exit $LASTEXITCODE)." }

    & (Join-Path $root 'packaging\validate\Assert-CopilotRuntimePayload.ps1') `
        -PayloadDirectory $payload -RuntimeIdentifier $rid -SkipStartupSmoke
    & (Join-Path $root 'packaging\validate\Assert-MxcRuntimePayload.ps1') `
        -PayloadDirectory $payload -RuntimeIdentifier $rid -ManagedOutputPath $artifacts
    if (-not (Test-Path -LiteralPath $app -PathType Leaf)) { throw "Expected desktop executable '$app'." }

    if (-not $PrepareOnly) { Start-Process -FilePath $app -WorkingDirectory $payload }
    Write-Output $app
}
finally
{
    $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = $previous
}
