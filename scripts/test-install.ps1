<#
.SYNOPSIS
    End-to-end build/install verification for Phantom.Workspaces in a throwaway sandbox.

.DESCRIPTION
    Exercises the whole publish -> package -> install -> update -> uninstall flow against the real
    packaged executable, without creating a GitHub release or touching the developer's real
    per-user install. The managed install root is redirected to a temporary sandbox via the
    --install-root override, so nothing under %LOCALAPPDATA% is modified.

    Each stage prints PASS/FAIL. The broker cleans successful runs and reports the retained
    working directory on failure.

.PARAMETER RuntimeIdentifier
    The publish runtime identifier. Defaults to the current process architecture.

.PARAMETER FastPublish
    Skip ReadyToRun and single-file compression for quicker iteration.

.PARAMETER Sandbox
    A single directory name inside the owned sandbox; defaults to 'install'.
    Absolute paths and path traversal are not accepted.

.PARAMETER SkipUpdate
    Skip the simulated update; still verify uninstall.

.PARAMETER KeepSandbox
    Retain the working directory on success, after verifying uninstall. Standalone runs only.

.PARAMETER HostBinaryLocation
    Existing product or test binary identifying broker storage. Defaults to the enclosing
    broker identity or the Debug installer test assembly if already built.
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

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).ProviderPath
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

function Assert-That([bool] $condition, [string] $message)
{
    if ($condition)
    {
        Write-Host "PASS  $message" -ForegroundColor Green
    }
    else
    {
        Write-Host "FAIL  $message" -ForegroundColor Red
        throw "Assertion failed: $message"
    }
}

function Invoke-Exe([string] $exePath, [string[]] $arguments, [object] $storage)
{
    $result = & (Join-Path $repoRoot 'packaging\validate\Invoke-BoundedProcess.ps1') `
        -FileName $exePath -ProcessArguments $arguments -StorageScope $storage -TimeoutSeconds 240
    Write-Host $result.StandardOutput
    Write-Host $result.StandardError
    return $result.ExitCode
}

function Invoke-Publish([string] $version, [string] $rid, [string] $outputDirectory, [object] $storage)
{
    $build = $storage.CreateDirectory("b-$version")
    $publishArgs = @(
        'publish', $guiProject,
        '--disable-build-servers', '-m:1', '/nodeReuse:false',
        '-p:UseSharedCompilation=false',
        '-p:UseArtifactsOutput=true',
        "-p:ArtifactsPath=$build",
        "-p:CopilotWrapperPublishIntermediateRoot=$build\",
        '-c', 'Release',
        '-r', $rid,
        "-p:PhantomReleaseVersion=$version",
        '-o', $outputDirectory
    )
    if ($FastPublish)
    {
        $publishArgs += @('-p:PublishReadyToRun=false', '-p:EnableCompressionInSingleFile=false')
    }

    $prepareSeconds = (Get-Content -LiteralPath (Join-Path $PSScriptRoot 'cold-publish-test-contract.json') -Raw |
        ConvertFrom-Json).PrepareSeconds
    $profile = [Environment]::GetFolderPath('UserProfile')
    $environment = @{
        CARGO_TARGET_DIR = $storage.CreateDirectory("c-$version")
        CARGO_HOME = if ($env:CARGO_HOME) { $env:CARGO_HOME } else { Join-Path $profile '.cargo' }
        RUSTUP_HOME = if ($env:RUSTUP_HOME) { $env:RUSTUP_HOME } else { Join-Path $profile '.rustup' }
        NUGET_PACKAGES = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $profile '.nuget\packages' }
    }
    foreach ($cache in 'CARGO_HOME', 'RUSTUP_HOME', 'NUGET_PACKAGES')
    {
        $environment[$cache] = [IO.Path]::GetFullPath($environment[$cache], (Get-Location).ProviderPath)
    }
    $result = & (Join-Path $repoRoot 'packaging\validate\Invoke-BoundedProcess.ps1') `
        -FileName dotnet -ProcessArguments $publishArgs -StorageScope $storage `
        -EnvironmentVariables $environment -TimeoutSeconds $prepareSeconds
    Write-Host $result.StandardOutput
    Write-Host $result.StandardError
    if ($result.ExitCode -ne 0)
    {
        Set-Content -LiteralPath ($storage.GetPath("publish-$version.stdout.log")) -Value $result.StandardOutput -ErrorAction Continue
        Set-Content -LiteralPath ($storage.GetPath("publish-$version.stderr.log")) -Value $result.StandardError -ErrorAction Continue
        throw "dotnet publish failed for version $version ($rid) with exit code $($result.ExitCode)."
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
if (-not $Sandbox) { $Sandbox = 'install' }
if ($Sandbox -cnotmatch '\A[A-Za-z0-9][A-Za-z0-9 _-]{0,31}\z' -or
    $Sandbox.EndsWith(' ') -or $Sandbox -match '\A(?:CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])\z')
{
    throw '-Sandbox must be a single safe directory name inside broker-owned storage, not a path.'
}
if ($KeepSandbox -and $env:PHANTOM_TEST_STORAGE_SCOPE)
{
    throw '-KeepSandbox is only supported outside an enclosing broker scope.'
}
if (-not $HostBinaryLocation)
{
    $HostBinaryLocation = Join-Path $repoRoot 'Phantom.Workspaces.Install.Tests\bin\Debug\net10.0\Phantom.Workspaces.Install.Tests.dll'
    if (-not [IO.File]::Exists($HostBinaryLocation))
    {
        throw 'Build the Debug installer test assembly first or pass -HostBinaryLocation with an existing product or test binary.'
    }
}
# Keep concurrent runs and explicitly retained runs independent.
$scenario = "i-$([Guid]::NewGuid().ToString('N').Substring(0, 14))"
& (Join-Path $PSScriptRoot 'Invoke-TestStorageScenario.ps1') `
    -RepositoryRoot $repoRoot -HostBinaryLocation $HostBinaryLocation -Scenario $scenario -Body {
    param($storage)
    $Sandbox = $storage.CreateDirectory("s\$Sandbox")
    $staging = $storage.CreateDirectory('staging')
    $publishA = Join-Path $staging 'publish-A'
    $publishB = Join-Path $staging 'publish-B'
    $packageOut = Join-Path $staging 'packages'
    $versionA = '0.0.1'
    $versionB = '0.0.2'
    Write-Host "Sandbox install root: $Sandbox"
    Write-Host "Runtime identifier:   $rid"

    # Stage 1: Publish version A.
    Write-Host "`n== Stage 1: publish $versionA =="
    Invoke-Publish -version $versionA -rid $rid -outputDirectory $publishA -storage $storage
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
    $installExit = Invoke-Exe $extractedExeA @('--install', '--silent', '--install-root', $Sandbox) $storage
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
        Invoke-Publish -version $versionB -rid $rid -outputDirectory $publishB -storage $storage
        $stagedB = Join-Path $Sandbox "versions\$versionB"
        New-Item -ItemType Directory -Force -Path $stagedB | Out-Null
        Copy-Item -Path (Join-Path $publishB '*') -Destination $stagedB -Recurse -Force

        Write-Host "`n== Stage 5: apply update to $versionB =="
        # Launch the apply-update process from the staged version (not through `current`), so it
        # does not hold the `current` junction open while repointing it.
        $stagedExe = Join-Path $stagedB 'Phantom.Workspaces.exe'
        $applyExit = Invoke-Exe $stagedExe @('--apply-update', $stagedB, '--install-root', $Sandbox) $storage
        Assert-That ($applyExit -eq 0) "--apply-update exited 0."
        Assert-That ((Get-LinkTargetVersion $currentLink) -eq $versionB) "current resolves to $versionB."
        Assert-That (Test-Path -LiteralPath (Join-Path $Sandbox "versions\$versionA")) "previous version $versionA retained for rollback."
    }

    # Stage 7: Uninstall + purge.
    Write-Host "`n== Stage 6: uninstall =="
    # Run uninstall from the original publish output (outside the sandbox) so no sandbox file is
    # locked while the managed tree is deleted.
    $uninstallExit = Invoke-Exe $exeA @('--uninstall', '--purge', '--install-root', $Sandbox) $storage
    Assert-That ($uninstallExit -eq 0) "--uninstall --purge exited 0."
    Assert-That (-not (Test-Path -LiteralPath $currentLink)) "managed app tree removed."

    Write-Host "`nAll stages passed." -ForegroundColor Green
    if ($KeepSandbox)
    {
        $storage.Retain("Explicit -KeepSandbox: $($storage.Path)")
        Write-Host "Working directory retained at: $($storage.Path)"
    }
}
