<#
.SYNOPSIS
    Release-gate assertions that the published/installed payload bundles the GitHub Copilot SDK
    runtime pair, its native sidecars and license (issues #1376 and #1614).

.DESCRIPTION
    The startup probe explicitly selects the payload's
    `runtimes\<rid>\native\copilot.exe` through RuntimeConnection.ForStdio, ignoring inherited
    COPILOT_CLI_PATH and COPILOT_SDK_DEFAULT_CONNECTION overrides. It does NOT search PATH. The
    single-file publish previously dropped that Content-registered binary, so the installed payload
    had no runtime and the provider failed with "Copilot runtime not found". These checks fail the
    build if the loose runtime and its required license are absent, and (unless -SkipStartupSmoke)
    launch the bundled `copilot.exe` without server-mode arguments and confirm it reaches the
    runtime's expected argument validation, then start a genuine SDK client from that payload.

    Implements the CI / packaging checks documented in docs/design/build-and-installation.md:
      - Publish_IncludesCopilotRuntime_ForEachRid
      - Distribution_IncludesCopilotCliLicense
      - InstalledPayload_StartsCopilotProvider_Smoke

.PARAMETER PayloadDirectory
    The published/installed payload directory (the folder containing Phantom.Workspaces.exe). This
    directory is AppContext.BaseDirectory at runtime.

.PARAMETER RuntimeIdentifier
    The runtime identifier the payload was published for (e.g. win-x64, win-arm64).

.PARAMETER SkipStartupSmoke
    Skip launching copilot.exe and the SDK. Set this when validating a payload whose RID differs from
    the host architecture (e.g. asserting the win-arm64 payload on an x64 runner), because the
    bundled binary cannot execute on a mismatched CPU.

.PARAMETER SkipSdkStartupSmoke
    Test-fixture-only escape hatch for synthetic payloads without all SDK-staged native assets.
    Release and installed-payload validation must not set this.

.PARAMETER RepositoryRoot
    Owned source/bootstrap location when a test copies the validator to exercise a protocol fault.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $PayloadDirectory,
    [Parameter(Mandatory)]
    [string] $RuntimeIdentifier,
    [Parameter()]
    [switch] $SkipStartupSmoke,
    [Parameter()]
    [switch] $SkipSdkStartupSmoke,
    [Parameter()]
    [string] $RepositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..')),
    [object] $StorageScope,
    [string] $StorageRole = 'smoke'
)

$ErrorActionPreference = 'Stop'
$runBounded = Join-Path $PSScriptRoot 'Invoke-BoundedProcess.ps1'

if (-not (Test-Path -LiteralPath $PayloadDirectory))
{
    throw "Payload directory not found: $PayloadDirectory"
}

$nativeDir = Join-Path $PayloadDirectory "runtimes\$RuntimeIdentifier\native"

# Publish_IncludesCopilotRuntime_ForEachRid
$copilotExe = Join-Path $nativeDir 'copilot.exe'
if (-not (Test-Path -LiteralPath $copilotExe))
{
    throw "Copilot runtime missing from payload: expected loose file '$copilotExe' (issue #1376). " +
        "GitHub.Copilot.SDK resolves the CLI from AppContext.BaseDirectory\runtimes\<rid>\native\copilot.exe."
}
Write-Host "OK  Copilot runtime present: $copilotExe"

$sdkWrapper = Join-Path $nativeDir 'copilot-runtime.exe'
if (-not (Test-Path -LiteralPath $sdkWrapper -PathType Leaf))
{
    throw "SDK runtime wrapper missing from payload: expected loose file '$sdkWrapper' (issue #1614)."
}
$runtimeNode = Join-Path $nativeDir 'runtime.node'
if (-not (Test-Path -LiteralPath $runtimeNode -PathType Leaf))
{
    throw "SDK runtime.node sidecar missing from payload: '$runtimeNode' (issue #1614)."
}
Write-Host "OK  Copilot SDK runtime pair and sidecar present: $sdkWrapper"

$wrapperExe = Join-Path $nativeDir 'phantom-copilot-wrapper.exe'
if (-not (Test-Path -LiteralPath $wrapperExe -PathType Leaf))
{
    throw "Copilot MXC wrapper missing from payload: expected loose file '$wrapperExe' (issue #1476)."
}
Write-Host "OK  Copilot MXC wrapper present: $wrapperExe"

foreach ($mxcFile in @('mxc_ffi.dll', 'plm.exe', 'MXC-LICENSE.md'))
{
    $mxcPath = Join-Path $nativeDir $mxcFile
    if (-not (Test-Path -LiteralPath $mxcPath -PathType Leaf))
    {
        throw "Copilot containment dependency missing from payload: expected '$mxcPath' (issue #1476)."
    }
}

# Distribution_IncludesCopilotCliLicense
$licenseFile = Join-Path $nativeDir 'LICENSE.md'
if (-not (Test-Path -LiteralPath $licenseFile))
{
    throw "GitHub Copilot CLI LICENSE.md missing from payload: expected '$licenseFile' (issue #1376). " +
        "The CLI is redistributed under the GitHub Copilot CLI License, which requires shipping a copy of LICENSE.md."
}
$licenseText = Get-Content -LiteralPath $licenseFile -Raw
if ($licenseText -notmatch 'GitHub Copilot CLI License')
{
    throw "LICENSE.md at '$licenseFile' does not look like the GitHub Copilot CLI License (issue #1376)."
}
Write-Host "OK  Copilot CLI LICENSE.md present: $licenseFile"

# InstalledPayload_StartsCopilotProvider_Smoke — confirm the bundled runtime actually launches.
$smokeStorage = $null
$inheritedStorage = $null
$smokeSucceeded = $false
$smokeFailure = $null
try
{
if ($SkipStartupSmoke)
{
    Write-Host "SKIP Startup smoke for $RuntimeIdentifier (cross-RID payload)."
}
else
{
    if ($IsWindows)
    {
        try
        {
            $executableStream = [System.IO.File]::Open(
                $copilotExe,
                [System.IO.FileMode]::Open,
                [System.IO.FileAccess]::Read,
                [System.IO.FileShare]::Read)
            try
            {
                $peReader = [System.Reflection.PortableExecutable.PEReader]::new($executableStream)
                try
                {
                    $characteristics = $peReader.PEHeaders.CoffHeader.Characteristics
                    if (-not $characteristics.HasFlag(
                            [System.Reflection.PortableExecutable.Characteristics]::ExecutableImage))
                    {
                        throw [System.BadImageFormatException]::new(
                            'The file is not marked as an executable image.')
                    }
                }
                finally
                {
                    $peReader.Dispose()
                }
            }
            finally
            {
                $executableStream.Dispose()
            }
        }
        catch
        {
            throw "Bundled copilot.exe could not be launched: invalid Windows executable image: " +
                "$($_.Exception.Message) (issue #1376)."
        }

        if (-not ('Phantom.Workspaces.NativeErrorMode' -as [type]))
        {
            Add-Type -TypeDefinition @'
using System.Runtime.InteropServices;

namespace Phantom.Workspaces
{
    public static class NativeErrorMode
    {
        [DllImport("kernel32.dll")]
        public static extern uint GetThreadErrorMode();

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetThreadErrorMode(uint newMode, out uint oldMode);
    }
}
'@
        }
    }

    $repositoryRoot = [IO.Path]::GetFullPath($RepositoryRoot)
    $binary = if ($env:PHANTOM_TEST_STORAGE_BINARY) { $env:PHANTOM_TEST_STORAGE_BINARY } else { $copilotExe }
    $broker = if ($null -eq $StorageScope) {
        & (Join-Path $repositoryRoot 'scripts\Import-TestStorageBroker.ps1') `
            -RepositoryRoot $repositoryRoot -HostBinaryLocation $binary
    } else { $null }
    if ($null -eq $StorageScope -and $env:PHANTOM_TEST_STORAGE_SCOPE)
    {
        $inheritedStorage = [Phantom.Workspaces.Testing.Storage.TestStorageBroker]::BorrowIssuedScope()
        $StorageScope = $inheritedStorage
    }
    if ($null -ne $StorageScope)
    {
        $smokeStorage = $StorageScope.CreateChildScopeForParentOutcome($StorageRole)
    }
    else { $smokeStorage = $broker.CreateScope('payload-smoke') }

    $previousNativeErrorPreference = $PSNativeCommandUseErrorActionPreference
    [uint32] $previousThreadErrorMode = 0
    $threadErrorModeChanged = $false
    try
    {
        if ($IsWindows)
        {
            $requestedThreadErrorMode =
                [Phantom.Workspaces.NativeErrorMode]::GetThreadErrorMode() -bor 0x0001 -bor 0x0002
            if (-not [Phantom.Workspaces.NativeErrorMode]::SetThreadErrorMode(
                    $requestedThreadErrorMode,
                    [ref] $previousThreadErrorMode))
            {
                throw [System.ComponentModel.Win32Exception]::new(
                    [System.Runtime.InteropServices.Marshal]::GetLastWin32Error(),
                    'Failed to suppress Windows hard-error UI for the Copilot startup smoke.')
            }
            $threadErrorModeChanged = $true
        }

        $PSNativeCommandUseErrorActionPreference = $false
        try
        {
            if (-not ('Phantom.Workspaces.Testing.SyntheticCopilotEnvironment' -as [type]))
            {
                Add-Type -Path (Join-Path $repositoryRoot 'Phantom.Workspaces.Testing\SyntheticCopilotEnvironment.cs')
            }
            $handoff = [System.Diagnostics.ProcessStartInfo]::new()
            $smokeStorage.ConfigureChildProcess($handoff)
            $values = [System.Collections.Generic.Dictionary[string,string]]::new()
            foreach ($entry in $handoff.Environment.GetEnumerator())
            {
                if ($null -ne $entry.Value) { $values.Add($entry.Key, $entry.Value) }
            }
            $syntheticEnvironment = [Phantom.Workspaces.Testing.SyntheticCopilotEnvironment]::new(
                $smokeStorage.CreateDirectory('cli'), $values)
            Write-Host "Copilot runtime smoke synthetic state: $($syntheticEnvironment.RootDirectory)"
            $startupResult = & $runBounded -FileName $copilotExe -TimeoutSeconds 15 `
                -SyntheticCopilotEnvironment $syntheticEnvironment -StorageScope $smokeStorage
            $startup = $startupResult.StandardOutput + $startupResult.StandardError
            $startupExitCode = $startupResult.ExitCode
        }
        catch
        {
            throw "Bundled copilot.exe could not be launched: $($_.Exception.Message) (issue #1376)."
        }
    }
    finally
    {
        $PSNativeCommandUseErrorActionPreference = $previousNativeErrorPreference
        if ($threadErrorModeChanged)
        {
            [uint32] $discardedThreadErrorMode = 0
            if (-not [Phantom.Workspaces.NativeErrorMode]::SetThreadErrorMode(
                    $previousThreadErrorMode,
                    [ref] $discardedThreadErrorMode))
            {
                throw [System.ComponentModel.Win32Exception]::new(
                    [System.Runtime.InteropServices.Marshal]::GetLastWin32Error(),
                    'Failed to restore the Windows thread error mode after the Copilot startup smoke.')
            }
        }
    }

    if ($startupExitCode -ne 1 -or
        ($startup | Out-String) -notmatch 'SDK server mode requires --server or --headless')
    {
        throw "Bundled copilot.exe did not reach expected server-mode argument validation (exit $startupExitCode): $startup (issue #1376)."
    }
    Write-Host "OK  Copilot runtime launches and validates server mode."
}

if (-not $SkipStartupSmoke -and -not $SkipSdkStartupSmoke)
{
    $probe = Join-Path $repositoryRoot 'packaging\validate\CopilotSdkStartupProbe\CopilotSdkStartupProbe.csproj'
    $probeArtifacts = $smokeStorage.CreateDirectory('sdk-build')
    $sdkStartup = & $runBounded -FileName 'dotnet' `
        -ProcessArguments @('run', '--project', $probe, '--configuration', 'Release',
            '--disable-build-servers', '-p:UseSharedCompilation=false',
            '--artifacts-path', $probeArtifacts, '--', $PayloadDirectory) `
        -TimeoutSeconds 90 -StorageScope $smokeStorage `
        -EnvironmentVariables @{ NUGET_PACKAGES = $smokeStorage.CreateDirectory('n') }
    if ($sdkStartup.ExitCode -ne 0 -or
        $sdkStartup.StandardOutput -notmatch 'Copilot SDK StartAsync succeeded')
    {
        throw "Installed payload Copilot SDK StartAsync failed (exit $($sdkStartup.ExitCode)): $($sdkStartup.StandardOutput) $($sdkStartup.StandardError) (issue #1614)."
    }
    Write-Host "OK  Installed payload Copilot SDK StartAsync succeeded."
}

Write-Host "Copilot runtime payload validation passed for $RuntimeIdentifier."
$smokeSucceeded = $true
}
catch
{
    $smokeFailure = $_.Exception
    throw
}
finally
{
    try
    {
        if ($null -ne $smokeStorage)
        {
            if ($smokeSucceeded) { $smokeStorage.Complete() }
            $smokeStorage.Dispose()
        }
        if ($null -ne $inheritedStorage) { $inheritedStorage.Dispose() }
    }
    catch
    {
        if ($null -ne $smokeFailure)
        {
            throw [AggregateException]::new('Payload validation and storage retirement failed.',
                [Exception[]] @($smokeFailure, $_.Exception))
        }
        throw
    }
}

# GitHub's pwsh runner exits with the last native exit code after the generated step script ends.
# Exit 1 is the expected no-argument probe result, so do not leak that accepted state to the caller.
$global:LASTEXITCODE = 0
