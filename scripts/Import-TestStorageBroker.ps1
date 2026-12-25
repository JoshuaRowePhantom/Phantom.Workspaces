param(
    [string] $RepositoryRoot = (Split-Path $PSScriptRoot -Parent),
    [string] $HostBinaryLocation
)
$ErrorActionPreference = 'Stop'
$source = Join-Path $RepositoryRoot 'Phantom.Workspaces.Testing.Storage\TestStorageBroker.cs'
$fingerprint = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash
$key = 'Phantom.Workspaces.Testing.Storage.SourceHash'
$loadedHash = [AppDomain]::CurrentDomain.GetData($key)
if ($loadedHash -and $loadedHash -cne $fingerprint) {
    throw 'A different broker source is already loaded in this process.'
}
$type = 'Phantom.Workspaces.Testing.Storage.TestStorageBroker' -as [type]
if (-not $type) {
    Add-Type -Path $source -CompilerOptions '/nullable:enable'
    $type = 'Phantom.Workspaces.Testing.Storage.TestStorageBroker' -as [type]
}
if ($type::ContractVersion -ne 11) {
    throw 'The loaded test storage broker has an incompatible contract.'
}
[AppDomain]::CurrentDomain.SetData($key, $fingerprint)
$type::ForCheckout([IO.Path]::GetFullPath($RepositoryRoot), $HostBinaryLocation)
