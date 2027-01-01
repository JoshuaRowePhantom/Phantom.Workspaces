<#
.PARAMETER HostBinaryLocation
    The existing published application or test binary that identifies the
    standalone storage namespace. An enclosing broker scope can supply it instead.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $ZipPath,
    [Parameter(Mandatory)]
    [string] $RuntimeIdentifier,
    [Parameter(Mandatory)]
    [string] $ManagedOutputPath,
    [string] $HostBinaryLocation = $env:PHANTOM_TEST_STORAGE_BINARY,
    [object] $ParentScope,
    [string] $StorageRole = 'zip-m'
)

$ErrorActionPreference = 'Stop'
if (-not (Test-Path -LiteralPath $ZipPath -PathType Leaf))
{
    throw "Release zip not found: $ZipPath"
}

$ZipPath = (Resolve-Path -LiteralPath $ZipPath).ProviderPath
$repositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
& (Join-Path $repositoryRoot 'scripts\Invoke-TestStorageScenario.ps1') `
    -RepositoryRoot $repositoryRoot -HostBinaryLocation $HostBinaryLocation `
    -ParentScope $ParentScope -Scenario $(if ($null -ne $ParentScope -or $env:PHANTOM_TEST_STORAGE_SCOPE) {
        $StorageRole
    } else { "zip-mxc-$RuntimeIdentifier-$([IO.Path]::GetFileName($ZipPath))" }) -Body {
    param($storage)
    $extractRoot = $storage.GetPath('extract')
    [IO.Compression.ZipFile]::ExtractToDirectory($ZipPath, $extractRoot)
    & (Join-Path $PSScriptRoot 'Assert-MxcRuntimePayload.ps1') `
        -PayloadDirectory $extractRoot `
        -RuntimeIdentifier $RuntimeIdentifier `
        -ManagedOutputPath $ManagedOutputPath
}

Write-Host "MXC release zip validation passed for $RuntimeIdentifier."
