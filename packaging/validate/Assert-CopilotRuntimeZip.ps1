<#
.SYNOPSIS
    Release-gate assertion that the FINAL packaged release zip preserves the nested Copilot CLI
    runtime layout (issue #1377, regression of #1376).

.DESCRIPTION
    `New-ReleaseZip.ps1` previously flattened the directory tree, dropping
    `runtimes\<rid>\native\copilot.exe` to the ZIP root. The self-updater faithfully preserves
    whatever the ZIP contains, so the installed payload lost the nested runtime path and the
    GitHub.Copilot.SDK provider - which resolves the CLI strictly from
    `AppContext.BaseDirectory\runtimes\<rid>\native\copilot.exe` - failed.

    This script extracts the produced ZIP to a temporary directory and reuses
    Assert-CopilotRuntimePayload.ps1 to assert the nested SDK runtime pair, sidecars and
    LICENSE.md are present and to start the SDK on matching architectures. It validates the
    SHIPPED artifact, not the publish directory, closing
    the gap that let the flatten reach releases.

.PARAMETER ZipPath
    The release zip produced by New-ReleaseZip.ps1.

.PARAMETER RuntimeIdentifier
    The runtime identifier the payload was published for (e.g. win-x64, win-arm64).

.PARAMETER SkipStartupSmoke
    Skip launching copilot.exe --version. Set this when validating a zip whose RID differs from the
    host architecture (e.g. asserting the win-arm64 zip on an x64 runner), because the bundled
    binary cannot execute on a mismatched CPU.

.PARAMETER HostBinaryLocation
    Existing published application or test binary identifying standalone broker storage.
    An enclosing broker scope can supply the identity instead.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $ZipPath,
    [Parameter(Mandatory)]
    [string] $RuntimeIdentifier,
    [Parameter()]
    [switch] $SkipStartupSmoke,
    [Parameter()]
    [switch] $SkipSdkStartupSmoke,
    [string] $HostBinaryLocation = $env:PHANTOM_TEST_STORAGE_BINARY,
    [object] $ParentScope
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $ZipPath -PathType Leaf))
{
    throw "Release zip not found: $ZipPath"
}
$ZipPath = (Resolve-Path -LiteralPath $ZipPath).ProviderPath

$assertPayload = Join-Path $PSScriptRoot 'Assert-CopilotRuntimePayload.ps1'
if (-not (Test-Path -LiteralPath $assertPayload))
{
    throw "Companion payload assertion script not found: $assertPayload"
}

$repositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$scenario = if ($null -ne $ParentScope -or $env:PHANTOM_TEST_STORAGE_SCOPE) {
    'zip-c'
} else {
    "zip-copilot-$RuntimeIdentifier-$([IO.Path]::GetFileName($ZipPath))"
}
& (Join-Path $repositoryRoot 'scripts\Invoke-TestStorageScenario.ps1') `
    -RepositoryRoot $repositoryRoot -HostBinaryLocation $HostBinaryLocation `
    -ParentScope $ParentScope -Scenario $scenario -Body {
    param($storage)
    $extractRoot = $storage.GetPath('extract')
    [System.IO.Compression.ZipFile]::ExtractToDirectory($ZipPath, $extractRoot)

    Write-Host "Extracted $ZipPath -> $extractRoot"

    & $assertPayload -PayloadDirectory $extractRoot -RuntimeIdentifier $RuntimeIdentifier `
        -SkipStartupSmoke:$SkipStartupSmoke -SkipSdkStartupSmoke:$SkipSdkStartupSmoke `
        -ParentScope $storage
}

Write-Host "Release zip runtime payload validation passed for $RuntimeIdentifier ($ZipPath)."
