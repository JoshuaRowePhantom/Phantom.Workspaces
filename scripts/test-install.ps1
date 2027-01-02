<#
.SYNOPSIS
    End-to-end build/install verification for Phantom.Workspaces in a throwaway sandbox.

.DESCRIPTION
    Exercises the whole publish -> package -> install -> update -> uninstall flow against the real
    packaged executable, without creating a GitHub release or touching the developer's real
    per-user install. The managed install root is redirected to a temporary sandbox via the
    --install-root override, so nothing under %LOCALAPPDATA% is modified.

    Each stage prints PASS/FAIL. The central broker precleans the fixed scenario,
    cleans only after success, and retains/reports the whole workflow on failure.

.PARAMETER RuntimeIdentifier
    The publish runtime identifier. Defaults to the current process architecture.

.PARAMETER FastPublish
    Skip ReadyToRun and single-file compression for quicker iteration.

.PARAMETER Sandbox
    A relative child of the broker-owned scenario. Defaults to 'install'.

.PARAMETER SkipUpdate
    Stop after the install stage (skip the simulated update).

.PARAMETER KeepSandbox
    Do not delete the sandbox on completion (for inspection).
#>
[CmdletBinding()]
param(
    [string] $RuntimeIdentifier,
    [switch] $FastPublish,
    [string] $Sandbox,
    [switch] $SkipUpdate,
    [switch] $KeepSandbox,
    [string] $HostBinaryLocation = $env:PHANTOM_TEST_STORAGE_BINARY
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$repoRoot = Resolve-Path (Join-Path $PSScriptRoot '..')
$guiProject = Join-Path $repoRoot 'Phantom.Workspaces\Phantom.Workspaces.csproj'
$packagingScript = Join-Path $repoRoot 'packaging\zip\New-ReleaseZip.ps1'

function Resolve-Rid
{
    $rid = if ($RuntimeIdentifier)
    {
        $RuntimeIdentifier
    }
    else
    {
        switch ([System.Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture)
        {
            'Arm64' { 'win-arm64' }
            default { 'win-x64' }
        }
    }

    if ($rid -eq 'win-arm64')
    {
        throw 'Microsoft MXC-backed Phantom.Workspaces releases currently support only win-x64.'
    }

    return $rid
}

$failures = 0
function Assert-That([bool] $condition, [string] $message)
{
    if ($condition)
    {
        Write-Host "PASS  $message" -ForegroundColor Green
    }
    else
    {
        Write-Host "FAIL  $message" -ForegroundColor Red
        $script:failures++
        throw "Assertion failed: $message"
    }
}

function Invoke-Exe([string] $exePath, [string[]] $arguments)
{
    $result = & (Join-Path $repoRoot 'packaging\validate\Invoke-BoundedProcess.ps1') `
        -FileName $exePath -ProcessArguments $arguments -StorageScope $installStorage -TimeoutSeconds 240
    Write-Host $result.StandardOutput
    Write-Host $result.StandardError
    return $result.ExitCode
}

function Invoke-Publish([string] $version, [string] $rid, [string] $outputDirectory)
{
    $prepareSeconds = (Get-Content -LiteralPath (Join-Path $PSScriptRoot 'cold-publish-test-contract.json') -Raw |
        ConvertFrom-Json).PrepareSeconds
    $publishArgs = @(
        'publish', $guiProject, '--disable-build-servers', '-m:1', '/nodeReuse:false',
        '-p:UseSharedCompilation=false',
        '--artifacts-path', $installStorage.CreateDirectory("build-$version"),
        '-c', 'Release',
        '-r', $rid,
        "-p:PhantomReleaseVersion=$version",
        '-o', $outputDirectory
    )
    if ($FastPublish)
    {
        $publishArgs += @('-p:PublishReadyToRun=false', '-p:EnableCompressionInSingleFile=false')
    }

    $profile = [Environment]::GetFolderPath('UserProfile')
    $environment = @{
        CARGO_HOME = if ($env:CARGO_HOME) { $env:CARGO_HOME } else { Join-Path $profile '.cargo' }
        RUSTUP_HOME = if ($env:RUSTUP_HOME) { $env:RUSTUP_HOME } else { Join-Path $profile '.rustup' }
        NUGET_PACKAGES = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $profile '.nuget\packages' }
        CARGO_TARGET_DIR = $installStorage.CreateDirectory("cargo-$version")
    }
    $result = & (Join-Path $repoRoot 'packaging\validate\Invoke-BoundedProcess.ps1') `
        -FileName dotnet -ProcessArguments $publishArgs -StorageScope $installStorage `
        -EnvironmentVariables $environment -TimeoutSeconds $prepareSeconds
    Write-Host $result.StandardOutput
    Write-Host $result.StandardError
    if ($result.ExitCode -ne 0)
    {
        throw "dotnet publish failed for version $version ($rid)."
    }
}

function Get-LinkTargetVersion([string] $linkPath)
{
    $item = Get-Item -LiteralPath $linkPath -ErrorAction Stop
    $target = $item.Target
    if (-not $target) { return $null }
    if ($target -is [array]) { $target = $target[0] }
    return Split-Path -Leaf $target.TrimEnd('\', '/')
}

$rid = Resolve-Rid
& (Join-Path $PSScriptRoot 'Invoke-TestStorageScenario.ps1') `
    -RepositoryRoot $repoRoot -HostBinaryLocation $HostBinaryLocation -Scenario "test-install-$rid" -Body {
param($installStorage)
$Sandbox = $installStorage.CreateDirectory($(if ($Sandbox) { $Sandbox } else { 'install' }))
$staging = $installStorage.CreateDirectory('staging')
$publishA = Join-Path $staging 'publish-A'
$publishB = Join-Path $staging 'publish-B'
$packageOut = Join-Path $staging 'packages'
$versionA = '0.0.1'
$versionB = '0.0.2'

    New-Item -ItemType Directory -Force -Path $staging, $Sandbox | Out-Null
    Write-Host "Sandbox install root: $Sandbox"
    Write-Host "Runtime identifier:   $rid"

    # Stage 1: Publish version A.
    Write-Host "`n== Stage 1: publish $versionA =="
    Invoke-Publish -version $versionA -rid $rid -outputDirectory $publishA
    $exeA = Join-Path $publishA 'Phantom.Workspaces.exe'
    Assert-That (Test-Path -LiteralPath $exeA) "Published executable exists ($versionA)."

    # Stage 2: Package the portable zip + checksum.
    Write-Host "`n== Stage 2: package $versionA =="
    $package = & $packagingScript -PublishDirectory $publishA -Version $versionA -RuntimeIdentifier $rid -OutputDirectory $packageOut
    Assert-That (Test-Path -LiteralPath $package.AssetPath) "Release zip created."
    Assert-That (Test-Path -LiteralPath $package.ChecksumPath) "Checksum file created."

    # Stage 4: Install into the sandbox from the EXTRACTED ZIP (not the raw publish output), so the
    # packaging step - which produces the exact payload the self-updater ships - is exercised
    # end-to-end. Installing from the flattened publish dir would miss the zip flatten (issue #1377).
    Write-Host "`n== Stage 3: install $versionA into sandbox =="
    $extractA = Join-Path $staging 'extract-A'
    New-Item -ItemType Directory -Force -Path $extractA | Out-Null
    Add-Type -AssemblyName System.IO.Compression.FileSystem | Out-Null
    [System.IO.Compression.ZipFile]::ExtractToDirectory($package.AssetPath, $extractA)
    $extractedExeA = Join-Path $extractA 'Phantom.Workspaces.exe'
    Assert-That (Test-Path -LiteralPath $extractedExeA) "Extracted zip contains Phantom.Workspaces.exe."
    Assert-That (Test-Path -LiteralPath (Join-Path $extractA "runtimes\$rid\native\copilot.exe")) `
        "Extracted zip preserves runtimes\$rid\native\copilot.exe (issue #1377)."
    $installExit = Invoke-Exe $extractedExeA @('--install', '--silent', '--install-root', $Sandbox)
    Assert-That ($installExit -eq 0) "--install --silent exited 0."
    $currentLink = Join-Path $Sandbox 'current'
    Assert-That (Test-Path -LiteralPath (Join-Path $Sandbox "versions\$versionA")) "versions\$versionA created."
    Assert-That ((Get-LinkTargetVersion $currentLink) -eq $versionA) "current resolves to $versionA."
    Assert-That (Test-Path -LiteralPath (Join-Path $Sandbox "versions\$versionA\runtimes\$rid\native\copilot.exe")) `
        "installed versions\$versionA\runtimes\$rid\native\copilot.exe exists (issue #1377)."
    Assert-That (Test-Path -LiteralPath (Join-Path $currentLink "runtimes\$rid\native\copilot.exe")) `
        "current\runtimes\$rid\native\copilot.exe resolves (issue #1377)."

    if (-not $SkipUpdate)
    {
        # Stage 5: Simulate an update to version B via --apply-update.
        Write-Host "`n== Stage 4: publish + stage $versionB =="
        Invoke-Publish -version $versionB -rid $rid -outputDirectory $publishB
        $stagedB = Join-Path $Sandbox "versions\$versionB"
        New-Item -ItemType Directory -Force -Path $stagedB | Out-Null
        Copy-Item -Path (Join-Path $publishB '*') -Destination $stagedB -Recurse -Force

        Write-Host "`n== Stage 5: apply update to $versionB =="
        # Launch the apply-update process from the staged version (not through `current`), so it
        # does not hold the `current` junction open while repointing it.
        $stagedExe = Join-Path $stagedB 'Phantom.Workspaces.exe'
        $applyExit = Invoke-Exe $stagedExe @('--apply-update', $stagedB, '--install-root', $Sandbox)
        Assert-That ($applyExit -eq 0) "--apply-update exited 0."
        Assert-That ((Get-LinkTargetVersion $currentLink) -eq $versionB) "current resolves to $versionB."
        Assert-That (Test-Path -LiteralPath (Join-Path $Sandbox "versions\$versionA")) "previous version $versionA retained for rollback."
    }

    # Stage 7: Uninstall + purge.
    Write-Host "`n== Stage 6: uninstall =="
    # Run uninstall from the original publish output (outside the sandbox) so no sandbox file is
    # locked while the managed tree is deleted.
    $uninstallExit = Invoke-Exe $exeA @('--uninstall', '--purge', '--install-root', $Sandbox)
    Assert-That ($uninstallExit -eq 0) "--uninstall --purge exited 0."
    Assert-That (-not (Test-Path -LiteralPath $currentLink)) "managed app tree removed."

    Write-Host "`nAll stages passed." -ForegroundColor Green
    if ($KeepSandbox)
    {
        $installStorage.Retain("Explicit -KeepSandbox: $($installStorage.Path)")
        Write-Host "Sandbox retained at: $Sandbox"
    }
if ($failures -gt 0)
{
    throw 'Install verification failed.'
}
}
