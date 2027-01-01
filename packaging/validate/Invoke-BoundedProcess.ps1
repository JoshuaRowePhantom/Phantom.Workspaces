[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $FileName,
    [Parameter()]
    [string[]] $ProcessArguments = @(),
    [Parameter(Mandatory)]
    [ValidateRange(1, 2520)]
    [int] $TimeoutSeconds,
    [Parameter()]
    [System.Collections.IDictionary] $EnvironmentVariables = @{},
    [object] $StorageScope
)

$ErrorActionPreference = 'Stop'
$startInfo = [System.Diagnostics.ProcessStartInfo]::new($FileName)
$startInfo.UseShellExecute = $false
$startInfo.RedirectStandardOutput = $true
$startInfo.RedirectStandardError = $true
if ($null -ne $StorageScope) { $StorageScope.ConfigureChildProcess($startInfo) }
$toolPathOptOut = 'DOTNET_ADD_GLOBAL_TOOLS_TO_PATH'
$toolPathError = 'Owned child processes must disable .NET global-tool PATH registration before launch.'
$keyComparison = if ($IsWindows) { [StringComparison]::OrdinalIgnoreCase } else { [StringComparison]::Ordinal }
$startInfo.Environment[$toolPathOptOut] = 'false'
foreach ($key in $EnvironmentVariables.Keys)
{
    $value = [string] $EnvironmentVariables[$key]
    if ($key -isnot [string] -or $key.Length -eq 0 -or $key.Contains('=') -or
        $key.Contains([char] 0) -or $value.Contains([char] 0))
    {
        throw 'Invalid child process environment override.'
    }
    if ([string]::Equals($key, $toolPathOptOut, $keyComparison))
    {
        if (-not [string]::Equals($value, 'false', [StringComparison]::OrdinalIgnoreCase))
        {
            throw $toolPathError
        }
        # Keep the canonical value the launcher already installed.
        continue
    }
    $startInfo.Environment[$key] = $value
}
# ProcessStartInfo applies platform key semantics, including Windows case aliases.
if (-not [string]::Equals($startInfo.Environment[$toolPathOptOut], 'false',
        [StringComparison]::OrdinalIgnoreCase))
{
    throw $toolPathError
}
foreach ($argument in $ProcessArguments)
{
    [void] $startInfo.ArgumentList.Add($argument)
}

$process = [System.Diagnostics.Process]::new()
$process.StartInfo = $startInfo
$deadline = [System.Threading.CancellationTokenSource]::new(
    [TimeSpan]::FromSeconds($TimeoutSeconds))
$started = $false
$drained = $false
$stdout = $null
$stderr = $null
$storageUse = if ($null -ne $StorageScope) {
    $StorageScope.AcquireUse('Bounded process exit and both output drains')
} else { $null }
$primaryFailure = $null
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
        $drained = $true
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
        if ($null -ne $storageUse)
        {
            if ($started -and -not $drained)
            {
                # Exit and both drains share the existing five-second retirement budget.
                $retirement = [System.Threading.CancellationTokenSource]::new(5000)
                try
                {
                    if (-not $process.HasExited)
                    {
                        try { $process.Kill($true) }
                        catch [System.InvalidOperationException] { if (-not $process.HasExited) { throw } }
                    }
                    [void] $process.WaitForExitAsync($retirement.Token).GetAwaiter().GetResult()
                    if ($null -eq $stdout -or $null -eq $stderr)
                    {
                        throw 'Cannot prove both scoped process output streams were drained.'
                    }
                    [void] [System.Threading.Tasks.Task]::WhenAll([System.Threading.Tasks.Task[]] @($stdout, $stderr)).
                        WaitAsync($retirement.Token).GetAwaiter().GetResult()
                }
                finally { $retirement.Dispose() }
            }
            $storageUse.Dispose()
        }
        elseif ($started -and -not $process.HasExited)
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
