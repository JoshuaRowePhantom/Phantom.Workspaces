[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $FileName,
    [Parameter()]
    [string[]] $ProcessArguments = @(),
    [Parameter()]
    [object] $SyntheticCopilotEnvironment,
    [Parameter()]
    [object] $StorageScope,
    [Collections.IDictionary] $EnvironmentVariables = @{},
    [Parameter(Mandatory)]
    [ValidateRange(1, 2520)]
    [int] $TimeoutSeconds
)

$ErrorActionPreference = 'Stop'
$startInfo = [System.Diagnostics.ProcessStartInfo]::new($FileName)
$startInfo.UseShellExecute = $false
$startInfo.RedirectStandardOutput = $true
$startInfo.RedirectStandardError = $true
$startInfo.Environment['DOTNET_ADD_GLOBAL_TOOLS_TO_PATH'] = 'false'
if ($null -ne $StorageScope) { $StorageScope.ConfigureChildProcess($startInfo) }
if ($null -ne $SyntheticCopilotEnvironment)
{
    $SyntheticCopilotEnvironment.ApplyTo($startInfo)
}
foreach ($key in $EnvironmentVariables.Keys)
{
    $startInfo.Environment[$key] = $EnvironmentVariables[$key]
}
if (-not ('Phantom.Workspaces.Testing.SyntheticCopilotEnvironment' -as [type])) {
    Add-Type -Path (Join-Path $PSScriptRoot '..\..\Phantom.Workspaces.Testing\SyntheticCopilotEnvironment.cs')
}
[Phantom.Workspaces.Testing.SyntheticCopilotEnvironment]::ValidateChildProcessEnvironment($startInfo)
foreach ($argument in $ProcessArguments)
{
    [void] $startInfo.ArgumentList.Add($argument)
}

$process = [System.Diagnostics.Process]::new()
$process.StartInfo = $startInfo
$deadline = [System.Threading.CancellationTokenSource]::new(
    [TimeSpan]::FromSeconds($TimeoutSeconds))
$started = $false
$stdout = $null
$stderr = $null
$primaryFailure = $null
$storageUse = if ($null -ne $StorageScope) { $StorageScope.AcquireUse('Bounded process exit and both pipe drains') } else { $null }
try
{
    if (-not $process.Start())
    {
        throw "Could not start '$FileName'."
    }
    $started = $true
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    try
    {
        [void] $process.WaitForExitAsync($deadline.Token).GetAwaiter().GetResult()
        $standardOutput = $stdout.WaitAsync($deadline.Token).GetAwaiter().GetResult()
        $standardError = $stderr.WaitAsync($deadline.Token).GetAwaiter().GetResult()
    }
    catch [System.OperationCanceledException]
    {
        throw "Process '$FileName' exceeded its $TimeoutSeconds-second end-to-end deadline."
    }
    [pscustomobject]@{
        ExitCode = $process.ExitCode
        StandardOutput = $standardOutput
        StandardError = $standardError
    }
}
catch
{
    $primaryFailure = $_.Exception
    throw
}
finally
{
    try
    {
    if ($started -and -not $process.HasExited)
    {
        try
        {
            $process.Kill($true)
            if (-not $process.WaitForExit(5000))
            {
                throw "Process '$FileName' did not terminate after its end-to-end deadline."
            }
        }
        catch [System.InvalidOperationException]
        {
            # The process exited between HasExited and Kill.
        }
    }
    if ($started)
    {
        [void] $process.WaitForExitAsync().GetAwaiter().GetResult()
        if ($null -ne $stdout -and $null -ne $stderr)
        {
            # This script entry point has no UI synchronization context.
            [void] [System.Threading.Tasks.Task]::WhenAll([System.Threading.Tasks.Task[]] @($stdout, $stderr)).
                WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()
        }
    }
    if ($null -ne $storageUse) { $storageUse.Dispose() }
    if ($null -ne $primaryFailure -and $null -ne $stdout -and $null -ne $stderr)
    {
        Write-Host "Retired '$FileName' after failure; drained native output follows:"
        Write-Host $stdout.GetAwaiter().GetResult()
        Write-Host $stderr.GetAwaiter().GetResult()
    }
    }
    catch
    {
        if ($null -ne $primaryFailure)
        {
            throw [AggregateException]::new('Bounded process operation and retirement failed.',
                [Exception[]] @($primaryFailure, $_.Exception))
        }
        throw
    }
    finally
    {
        $deadline.Dispose()
        $process.Dispose()
    }
}
