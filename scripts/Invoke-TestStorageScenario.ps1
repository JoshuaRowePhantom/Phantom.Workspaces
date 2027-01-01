param(
    [string] $RepositoryRoot = (Split-Path $PSScriptRoot -Parent),
    [Parameter(Mandatory)]
    [string] $Scenario,
    [string] $HostBinaryLocation = $env:PHANTOM_TEST_STORAGE_BINARY,
    [object] $ParentScope,
    [Parameter(Mandatory)]
    [scriptblock] $Body
)
$ErrorActionPreference = 'Stop'
$broker = if ($null -eq $ParentScope) {
    & (Join-Path $PSScriptRoot 'Import-TestStorageBroker.ps1') `
        -RepositoryRoot $RepositoryRoot -HostBinaryLocation $HostBinaryLocation
} else { $null }
$borrowed = $null
$storage = $null
$primary = $null
try
{
    if ($null -eq $ParentScope -and $env:PHANTOM_TEST_STORAGE_SCOPE)
    {
        $borrowed = [Phantom.Workspaces.Testing.Storage.TestStorageBroker]::BorrowIssuedScope()
        $ParentScope = $borrowed
    }
    if ($null -ne $ParentScope)
    {
        $storage = $ParentScope.CreateChildScopeForParentOutcome($Scenario)
    }
    else { $storage = $broker.CreateScope($Scenario) }
    & $Body $storage
    $storage.Complete()
}
catch
{
    $primary = $_.Exception
    if ($null -ne $storage)
    {
        $storage.Retain("Failed or cancelled scenario preserved at $($storage.Path)")
        [Console]::Error.WriteLine("Test storage preserved for inspection: $($storage.Path)")
    }
    throw
}
finally
{
    $failures = [Collections.Generic.List[Exception]]::new()
    foreach ($resource in @($storage, $borrowed))
    {
        if ($null -eq $resource) { continue }
        try { $resource.Dispose() } catch { $failures.Add($_.Exception) }
    }
    if ($failures.Count)
    {
        if ($null -ne $primary) { $failures.Insert(0, $primary) }
        throw [AggregateException]::new('Scenario and/or storage retirement failed.', $failures)
    }
}
