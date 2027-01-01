param(
    [Parameter(Mandatory)]
    [string] $RepositoryRoot,
    [Parameter(Mandatory)]
    [string] $PublishDirectory,
    [Parameter(Mandatory)]
    [string] $ManagedOutputPath,
    [Parameter(Mandatory)]
    [string] $Version,
    [Parameter(Mandatory)]
    [string] $RuntimeIdentifier,
    [object] $ParentScope
)

$ErrorActionPreference = 'Stop'
$binary = if ($env:PHANTOM_TEST_STORAGE_SCOPE) {
    $env:PHANTOM_TEST_STORAGE_BINARY
} else {
    Join-Path $PublishDirectory 'Phantom.Workspaces.exe'
}

# This archive is only a validation input, not a release asset or cache transaction.
& (Join-Path $PSScriptRoot 'Invoke-TestStorageScenario.ps1') `
    -RepositoryRoot $RepositoryRoot -HostBinaryLocation $binary -ParentScope $ParentScope -Scenario 'cw-zip' -Body {
    param($storage)
    $archive = & (Join-Path $RepositoryRoot 'packaging\zip\New-ReleaseZip.ps1') `
        -PublishDirectory $PublishDirectory -Version $Version `
        -RuntimeIdentifier $RuntimeIdentifier -OutputDirectory ($storage.CreateDirectory('z'))
    & (Join-Path $RepositoryRoot 'packaging\validate\Assert-CopilotRuntimeZip.ps1') `
        -ZipPath $archive.AssetPath -RuntimeIdentifier $RuntimeIdentifier -ParentScope $storage | Out-Host
    & (Join-Path $RepositoryRoot 'packaging\validate\Assert-MxcRuntimeZip.ps1') `
        -ZipPath $archive.AssetPath -RuntimeIdentifier $RuntimeIdentifier `
        -ManagedOutputPath $ManagedOutputPath -ParentScope $storage | Out-Host
    $archive.AssetName
}
