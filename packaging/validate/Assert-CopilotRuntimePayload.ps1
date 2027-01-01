<#
.SYNOPSIS
    Release-gate assertions that the published/installed payload bundles the GitHub Copilot SDK
    runtime pair, its native sidecars and license (issues #1376 and #1614).

.DESCRIPTION
    GitHub.Copilot.SDK resolves the Copilot CLI strictly from
    `AppContext.BaseDirectory\runtimes\<rid>\native\copilot.exe` and does NOT search PATH. The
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

.PARAMETER HostBinaryLocation
    Stable binary identity for SDK smoke scratch. Defaults to the bundled CLI for direct validation.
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
    [string] $HostBinaryLocation = $env:PHANTOM_TEST_STORAGE_BINARY,
    [object] $ParentScope
)

$ErrorActionPreference = 'Stop'
$runBounded = Join-Path $PSScriptRoot 'Invoke-BoundedProcess.ps1'

if (-not (Test-Path -LiteralPath $PayloadDirectory))
{
    throw "Payload directory not found: $PayloadDirectory"
}
$PayloadDirectory = (Resolve-Path -LiteralPath $PayloadDirectory).ProviderPath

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
            $startupResult = & $runBounded -FileName $copilotExe -TimeoutSeconds 15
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
    $repositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
    $probe = Join-Path $PSScriptRoot 'CopilotSdkStartupProbe\CopilotSdkStartupProbe.csproj'
    $binary = if ($HostBinaryLocation) { $HostBinaryLocation } else { $copilotExe }
    # Keep the existing package cache out of scratch; package assembly paths can exceed
    # the Windows MSBuild path budget if rooted under a long OS temp directory.
    $packages = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else {
        Join-Path ([Environment]::GetFolderPath('UserProfile')) '.nuget\packages'
    }
    $packages = [IO.Path]::GetFullPath($packages, (Get-Location).ProviderPath)
    $scenario = if ($null -ne $ParentScope -or $env:PHANTOM_TEST_STORAGE_SCOPE) { 'smoke' } else { 'sdk-smoke' }
    & (Join-Path $repositoryRoot 'scripts\Invoke-TestStorageScenario.ps1') `
        -RepositoryRoot $repositoryRoot -HostBinaryLocation $binary `
        -ParentScope $ParentScope -Scenario $scenario -Body {
        param($storage)
        $artifacts = $storage.CreateDirectory('b')
        $sdkStartup = & $runBounded -FileName 'dotnet' -StorageScope $storage `
            -ProcessArguments @('run', '--project', $probe, '--configuration', 'Release',
                '--disable-build-servers', '-p:UseSharedCompilation=false',
                '--artifacts-path', $artifacts, '--', $PayloadDirectory) `
            -EnvironmentVariables @{ NUGET_PACKAGES = $packages } `
            -TimeoutSeconds 90
        if ($sdkStartup.ExitCode -ne 0 -or
            $sdkStartup.StandardOutput -notmatch 'Copilot SDK StartAsync succeeded')
        {
            throw "Installed payload Copilot SDK StartAsync failed (exit $($sdkStartup.ExitCode)): $($sdkStartup.StandardOutput) $($sdkStartup.StandardError) (issue #1614)."
        }
        Write-Host "OK  Installed payload Copilot SDK StartAsync succeeded."
    }
}

Write-Host "Copilot runtime payload validation passed for $RuntimeIdentifier."

# GitHub's pwsh runner exits with the last native exit code after the generated step script ends.
# Exit 1 is the expected no-argument probe result, so do not leak that accepted state to the caller.
$global:LASTEXITCODE = 0
