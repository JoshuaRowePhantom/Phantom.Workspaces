param(
    [Parameter(Mandatory)]
    [string] $RepositoryRoot,
    [Parameter(Mandatory)]
    [string] $CacheRoot,
    [Parameter(Mandatory)]
    [string] $PathOutputFile,
    [Parameter(Mandatory)]
    [string] $ProjectDirectory,
    [Parameter(Mandatory)]
    [string] $BaseIntermediateOutputPath,
    [string] $HostBinaryLocation = $env:PHANTOM_TEST_STORAGE_BINARY
)

$ErrorActionPreference = 'Stop'

$configuration = 'Release'
$runtimeIdentifier = 'win-x64'
$appReleaseVersion = '0.0.21'
$nativeTarget = 'x86_64-pc-windows-msvc'
$nativeProfile = 'release'
$nativePackages = @('mxc_ffi', 'plm')
$nativeFeatures = @('dotnetsdk')

$RepositoryRoot = [IO.Path]::GetFullPath($RepositoryRoot)
$CacheRoot = [IO.Path]::GetFullPath($CacheRoot)
$PathOutputFile = [IO.Path]::GetFullPath($PathOutputFile)
. (Join-Path $PSScriptRoot 'CopilotWrapperPrerequisiteCache.ps1')
Assert-PrerequisiteLayout `
    $ProjectDirectory $BaseIntermediateOutputPath $CacheRoot $PathOutputFile '' | Out-Null

function Add-HashText {
    param(
        [Security.Cryptography.IncrementalHash] $Hasher,
        [string] $Value
    )

    $bytes = [Text.Encoding]::UTF8.GetBytes($Value)
    $Hasher.AppendData([BitConverter]::GetBytes($bytes.Length))
    $Hasher.AppendData($bytes)
}

function Get-Sha256 {
    param([string] $Path)

    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Get-PreparedCacheKey {
    param(
        [string] $SourceFingerprint,
        [string] $CopilotSdkPackageVersion,
        [string] $CopilotSdkPackageSha512,
        [string] $CopilotCliVersion,
        [string] $CopilotCliPlatform,
        [string] $CopilotCliDownloadUrl,
        [string] $CopilotCliChecksumsUrl,
        [string] $CopilotCliArchiveSha256,
        [string] $CopilotCliChecksumsSha256,
        [object[]] $Artifacts
    )

    $hasher = [Security.Cryptography.IncrementalHash]::CreateHash(
        [Security.Cryptography.HashAlgorithmName]::SHA256)
    try
    {
        Add-HashText $hasher 'copilot-wrapper-test-prerequisite-v5-cache'
        foreach ($value in @(
            $SourceFingerprint
            $CopilotSdkPackageVersion
            $CopilotSdkPackageSha512
            $CopilotCliVersion
            $CopilotCliPlatform
            $CopilotCliDownloadUrl
            $CopilotCliChecksumsUrl
            $CopilotCliArchiveSha256
            $CopilotCliChecksumsSha256))
        {
            Add-HashText $hasher $value
        }
        $normalizedArtifacts = foreach ($artifact in $Artifacts)
        {
            if ($artifact -is [Collections.IDictionary])
            {
                [pscustomobject]@{
                    RelativePath = [string] $artifact['RelativePath']
                    Sha256 = [string] $artifact['Sha256']
                }
            }
            else
            {
                [pscustomobject]@{
                    RelativePath = [string] $artifact.RelativePath
                    Sha256 = [string] $artifact.Sha256
                }
            }
        }
        foreach ($artifact in $normalizedArtifacts)
        {
            Add-HashText $hasher $artifact.RelativePath
            Add-HashText $hasher $artifact.Sha256
        }

        return [Convert]::ToHexString($hasher.GetHashAndReset()).ToLowerInvariant()
    }
    finally
    {
        $hasher.Dispose()
    }
}

function Test-CompletedCache {
    param(
        [string] $Directory,
        [string] $ExpectedCacheRoot,
        [string] $ExpectedSourceFingerprint
    )

    if ([string]::IsNullOrWhiteSpace($Directory) -or
        [IO.Path]::GetFullPath((Split-Path -Parent $Directory)) -ne
            [IO.Path]::GetFullPath($ExpectedCacheRoot))
    {
        return $false
    }

    $manifestPath = Join-Path $Directory 'prerequisite.json'
    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf))
    {
        return $false
    }

    try
    {
        $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
        if ($manifest.SchemaVersion -ne 5 -or
            $manifest.SourceFingerprint -ne $ExpectedSourceFingerprint -or
            $manifest.CacheKey -notmatch '^[0-9a-f]{64}$' -or
            (Split-Path -Leaf $Directory) -ne $manifest.CacheKey.Substring(0, 16))
        {
            return $false
        }
        $fingerprintPath = Join-Path $Directory 'prerequisite.fingerprint'
        if (-not (Test-Path -LiteralPath $fingerprintPath -PathType Leaf) -or
            (Get-Content -LiteralPath $fingerprintPath -Raw).Trim() -ne $manifest.CacheKey)
        {
            return $false
        }

        $expectedArtifacts = @(
            'prepared/LICENSE.md'
            'prepared/MXC-LICENSE.md'
            'prepared/Microsoft.Mxc.Sdk.dll'
            'prepared/NativeMethods.g.cs'
            'prepared/Phantom.Workspaces.Containers.runtimeconfig.json'
            'prepared/Phantom.Workspaces.Llm.Core.dll'
            'prepared/Phantom.Workspaces.dll'
            'prepared/copilot.exe'
            'prepared/copilot-runtime.exe'
            'prepared/copilot_runtime.dll'
            'prepared/mxc_ffi.dll'
            'prepared/phantom-copilot-wrapper.exe'
            'prepared/phantom-copilot-wrapper.dll'
            'prepared/plm.exe'
            'prepared/runtime.node'
        )
        $artifacts = @($manifest.Artifacts)
        if ($artifacts.Count -ne $expectedArtifacts.Count -or
            (Compare-Object `
                $expectedArtifacts `
                @($artifacts.RelativePath | Sort-Object -Unique)))
        {
            return $false
        }

        foreach ($artifact in $artifacts)
        {
            Write-Verbose "Prerequisite artifact: $($artifact.RelativePath)"
            if ($artifact.Sha256 -notmatch '^[0-9a-f]{64}$' -or
                [IO.Path]::IsPathRooted($artifact.RelativePath) -or
                $artifact.RelativePath -match '(^|[\\/])\.\.([\\/]|$)')
            {
                return $false
            }
            $artifactPath = Join-Path $Directory $artifact.RelativePath
            if (-not (Test-Path -LiteralPath $artifactPath -PathType Leaf))
            {
                return $false
            }
            if ((Get-Sha256 $artifactPath) -ne $artifact.Sha256)
            {
                return $false
            }
        }

        $computedCacheKey = Get-PreparedCacheKey `
            -SourceFingerprint $manifest.SourceFingerprint `
            -CopilotSdkPackageVersion $manifest.CopilotSdkPackageVersion `
            -CopilotSdkPackageSha512 $manifest.CopilotSdkPackageSha512 `
            -CopilotCliVersion $manifest.CopilotCliVersion `
            -CopilotCliPlatform $manifest.CopilotCliPlatform `
            -CopilotCliDownloadUrl $manifest.CopilotCliDownloadUrl `
            -CopilotCliChecksumsUrl $manifest.CopilotCliChecksumsUrl `
            -CopilotCliArchiveSha256 $manifest.CopilotCliArchiveSha256 `
            -CopilotCliChecksumsSha256 $manifest.CopilotCliChecksumsSha256 `
            -Artifacts $artifacts
        return $computedCacheKey -eq $manifest.CacheKey
    }
    catch
    {
        return $false
    }
}

Write-Verbose 'Prerequisite stage: toolchain rustc'
$rustcIdentity = (& rustc -vV 2>&1 | Out-String).Trim()
if ($LASTEXITCODE -ne 0)
{
    throw "rustc -vV failed while identifying the MXC prerequisite toolchain."
}

Write-Verbose 'Prerequisite stage: toolchain cargo'
$cargoIdentity = (& cargo --version 2>&1 | Out-String).Trim()
if ($LASTEXITCODE -ne 0)
{
    throw "cargo --version failed while identifying the MXC prerequisite toolchain."
}

Write-Verbose 'Prerequisite stage: toolchain dotnet SDK'
$dotnetSdkIdentity = (& dotnet --version 2>&1 | Out-String).Trim()
if ($LASTEXITCODE -ne 0)
{
    throw "dotnet --version failed while identifying the wrapper prerequisite toolchain."
}
Write-Verbose 'Prerequisite stage: toolchain MSBuild'
$msbuildIdentity = (& dotnet msbuild -version -nologo 2>&1 | Out-String).Trim()
if ($LASTEXITCODE -ne 0)
{
    throw "dotnet msbuild -version failed while identifying the wrapper prerequisite toolchain."
}
$dotnetIdentity = ".NET SDK $dotnetSdkIdentity; MSBuild $msbuildIdentity"

$packagesPath = Join-Path $RepositoryRoot 'Directory.Packages.props'
[xml] $packages = Get-Content -LiteralPath $packagesPath -Raw
$copilotSdkPackageNodes = @(
    $packages.Project.ItemGroup.PackageVersion |
        Where-Object { $_.Include -eq 'GitHub.Copilot.SDK' }
)
if ($copilotSdkPackageNodes.Count -ne 1)
{
    throw "Directory.Packages.props must declare exactly one GitHub.Copilot.SDK version."
}
$copilotSdkPackageVersion = [string] $copilotSdkPackageNodes[0].Version

Write-Verbose 'Prerequisite stage: SDK package provenance'
$globalPackagesOutput = (& dotnet nuget locals global-packages --list 2>&1 | Out-String).Trim()
if ($LASTEXITCODE -ne 0 -or
    $globalPackagesOutput -notmatch '(?m)^global-packages:\s*(?<path>.+?)\s*$')
{
    throw "dotnet nuget locals could not resolve the global packages directory."
}
$globalPackagesDirectory = [IO.Path]::GetFullPath($Matches.path)
$copilotSdkPackageDirectory = Join-Path `
    $globalPackagesDirectory `
    "github.copilot.sdk\$copilotSdkPackageVersion"
if (-not (Test-Path -LiteralPath $copilotSdkPackageDirectory -PathType Container))
{
    throw "GitHub.Copilot.SDK $copilotSdkPackageVersion was not restored before prerequisite preparation."
}
$copilotSdkPackageHashPath = Join-Path `
    $copilotSdkPackageDirectory `
    "github.copilot.sdk.$copilotSdkPackageVersion.nupkg.sha512"
$copilotSdkPropsPath = Join-Path `
    $copilotSdkPackageDirectory `
    'build\GitHub.Copilot.SDK.props'
$copilotSdkTargetsPath = Join-Path `
    $copilotSdkPackageDirectory `
    'build\GitHub.Copilot.SDK.targets'
foreach ($packageFile in @(
    $copilotSdkPackageHashPath
    $copilotSdkPropsPath
    $copilotSdkTargetsPath))
{
    if (-not (Test-Path -LiteralPath $packageFile -PathType Leaf))
    {
        throw "Restored GitHub.Copilot.SDK provenance file is missing: '$packageFile'."
    }
}
$copilotSdkPackageSha512 = (
    Get-Content -LiteralPath $copilotSdkPackageHashPath -Raw).Trim()
[xml] $copilotSdkProps = Get-Content -LiteralPath $copilotSdkPropsPath -Raw
$copilotCliVersion = [string] $copilotSdkProps.Project.PropertyGroup.CopilotCliVersion
if ([string]::IsNullOrWhiteSpace($copilotCliVersion))
{
    throw "GitHub.Copilot.SDK did not declare CopilotCliVersion."
}
$copilotCliPlatform = 'win32-x64'
$copilotCliReleaseBaseUrl = if (
    [string]::IsNullOrWhiteSpace($env:COPILOT_CLI_DOWNLOAD_BASE_URL))
{
    'https://github.com/github/copilot-cli/releases/download'
}
else
{
    $env:COPILOT_CLI_DOWNLOAD_BASE_URL.TrimEnd('/')
}

Write-Verbose 'Prerequisite stage: source enumeration'
$trackedFiles = @(
    & git -C $RepositoryRoot ls-files --recurse-submodules
)
if ($LASTEXITCODE -ne 0)
{
    throw "git ls-files failed while fingerprinting the wrapper prerequisite."
}

$untrackedFiles = @(
    & git -C $RepositoryRoot ls-files --others --exclude-standard
)
if ($LASTEXITCODE -ne 0)
{
    throw "git ls-files failed while fingerprinting untracked wrapper sources."
}

$sourceFiles = @(
    $trackedFiles
    $untrackedFiles
    [IO.Path]::GetRelativePath($RepositoryRoot, $PSCommandPath)
) | Sort-Object -Unique

Write-Verbose "Prerequisite stage: source fingerprint ($($sourceFiles.Count) files)"
$hasher = [Security.Cryptography.IncrementalHash]::CreateHash(
    [Security.Cryptography.HashAlgorithmName]::SHA256)
try
{
    Add-HashText $hasher 'copilot-wrapper-test-prerequisite-v5-source'
    Add-HashText $hasher $configuration
    Add-HashText $hasher $runtimeIdentifier
    Add-HashText $hasher $appReleaseVersion
    Add-HashText $hasher $nativeTarget
    Add-HashText $hasher $nativeProfile
    Add-HashText $hasher ($nativePackages -join ',')
    Add-HashText $hasher ($nativeFeatures -join ',')
    Add-HashText $hasher $rustcIdentity
    Add-HashText $hasher $cargoIdentity
    Add-HashText $hasher $dotnetIdentity
    Add-HashText $hasher $copilotSdkPackageVersion
    Add-HashText $hasher $copilotSdkPackageSha512
    Add-HashText $hasher (Get-Sha256 $copilotSdkPropsPath)
    Add-HashText $hasher (Get-Sha256 $copilotSdkTargetsPath)
    Add-HashText $hasher $copilotCliVersion
    Add-HashText $hasher $copilotCliPlatform
    Add-HashText $hasher $copilotCliReleaseBaseUrl

    foreach ($relativePath in $sourceFiles)
    {
        $fullPath = Join-Path $RepositoryRoot $relativePath
        if (-not (Test-Path -LiteralPath $fullPath -PathType Leaf))
        {
            continue
        }

        Add-HashText $hasher ($relativePath.Replace('\', '/'))
        $hasher.AppendData([IO.File]::ReadAllBytes($fullPath))
    }

    $sourceFingerprint = [Convert]::ToHexString(
        $hasher.GetHashAndReset()).ToLowerInvariant()
}
finally
{
    $hasher.Dispose()
}

Write-Verbose 'Prerequisite stage: root lease'
$rootLease = Open-PrerequisiteRootLease $ProjectDirectory $CacheRoot -Shared
$rootIdentity = [Convert]::ToHexString(
    [Security.Cryptography.SHA256]::HashData(
        [Text.Encoding]::UTF8.GetBytes($CacheRoot.ToUpperInvariant())))
$mutex = [System.Threading.Mutex]::new(
    $false,
    "Local\Phantom.Workspaces.CopilotWrapperPrerequisite.$rootIdentity")
$ownsMutex = $false
$stagingDirectory = $null
$productionIntermediateDirectory = $null
$workingStorage = $null
$workingParent = $null
$preparationFailure = $null
try
{
    try
    {
        Write-Verbose 'Prerequisite stage: cache mutex'
        $ownsMutex = $mutex.WaitOne()
    }
    catch [Threading.AbandonedMutexException]
    {
        $ownsMutex = $true
    }

    Write-Verbose 'Prerequisite stage: completed-cache validation'
    $cacheDirectory = $null
    if (Test-Path -LiteralPath $CacheRoot)
    {
        Assert-PrerequisiteTreeSafe $CacheRoot
    }
    if (Test-Path -LiteralPath $PathOutputFile -PathType Leaf)
    {
        $candidateCacheDirectory = (
            Get-Content -LiteralPath $PathOutputFile -Raw).Trim()
        if (-not [string]::IsNullOrWhiteSpace($candidateCacheDirectory) -and
            (Test-CompletedCache `
                $candidateCacheDirectory `
                $CacheRoot `
                $sourceFingerprint))
        {
            $cacheDirectory = $candidateCacheDirectory
            $cacheKey = (
                Get-Content `
                    -LiteralPath (Join-Path $cacheDirectory 'prerequisite.fingerprint') `
                    -Raw).Trim()
        }
    }

    if ($null -eq $cacheDirectory)
    {
        if ([string]::IsNullOrWhiteSpace($HostBinaryLocation) -or
            -not [IO.File]::Exists($HostBinaryLocation))
        {
            throw 'The actual test target binary must exist before cold prerequisite preparation.'
        }
        New-Item -ItemType Directory -Path $CacheRoot -Force | Out-Null
        # A nested preparation borrows its caller's issued namespace, not a new
        # namespace attributed to the synthetic project that was just built.
        $storageBinary = if ($env:PHANTOM_TEST_STORAGE_SCOPE) {
            $env:PHANTOM_TEST_STORAGE_BINARY
        } else { $HostBinaryLocation }
        $broker = & (Join-Path $PSScriptRoot 'Import-TestStorageBroker.ps1') `
            -RepositoryRoot $RepositoryRoot -HostBinaryLocation $storageBinary
        if ($env:PHANTOM_TEST_STORAGE_SCOPE)
        {
            $workingParent = [Phantom.Workspaces.Testing.Storage.TestStorageBroker]::BorrowIssuedScope()
            $workingStorage = $workingParent.CreateChildScopeForParentOutcome('c')
        }
        else { $workingStorage = $broker.CreateScope('copilot-prerequisite') }
        # Cache publication and pointer replacement stay on the destination volume,
        # under the existing cache mutex/lease, as durable asset transactions.
        $stagingDirectory = Join-Path `
            $CacheRoot `
            "$($sourceFingerprint.Substring(0, 16)).staging"
        if (Test-Path -LiteralPath $stagingDirectory)
        {
            Assert-PrerequisiteTreeSafe $stagingDirectory
            Remove-Item -LiteralPath $stagingDirectory -Recurse -Force
        }
        $productionIntermediateDirectory = $workingStorage.CreateDirectory('build')
        $cargoTargetDirectory = Join-Path $productionIntermediateDirectory 'cargo'
        $dotnetArtifactsDirectory = Join-Path $productionIntermediateDirectory 'dotnet'
        $publishDirectory = Join-Path $productionIntermediateDirectory 'publish'
        $releaseAssetsDirectory = Join-Path $productionIntermediateDirectory 'release-assets'
        $preparedDirectory = Join-Path $stagingDirectory 'prepared'
        New-Item -ItemType Directory -Path $preparedDirectory -Force | Out-Null

        Write-Host "Preparing immutable Copilot wrapper prerequisite for source $sourceFingerprint before VSTest starts; the real cargo build -p mxc_ffi -p plm may remain output-quiet during codegen/link."

        $savedCargoTargetDirectory = $env:CARGO_TARGET_DIR
        try
        {
            $env:CARGO_TARGET_DIR = $cargoTargetDirectory
            $publishArguments = @(
                'publish'
                (Join-Path $RepositoryRoot 'Phantom.Workspaces\Phantom.Workspaces.csproj')
                '--disable-build-servers'
                '-nologo'
                '-m:1'
                '/nodeReuse:false'
                '-c'
                $configuration
                '-r'
                $runtimeIdentifier
                '-o'
                $publishDirectory
                "-p:PhantomReleaseVersion=$appReleaseVersion"
                '-p:UseSharedCompilation=false'
                '-p:UseArtifactsOutput=true'
                "-p:ArtifactsPath=$dotnetArtifactsDirectory"
                "-p:CopilotWrapperPublishIntermediateRoot=$productionIntermediateDirectory\"
            )
            $profile = [Environment]::GetFolderPath('UserProfile')
            $publishEnvironment = @{
                CARGO_TARGET_DIR = $cargoTargetDirectory
                CARGO_HOME = if ($env:CARGO_HOME) { $env:CARGO_HOME } else { Join-Path $profile '.cargo' }
                RUSTUP_HOME = if ($env:RUSTUP_HOME) { $env:RUSTUP_HOME } else { Join-Path $profile '.rustup' }
                NUGET_PACKAGES = $globalPackagesDirectory
            }
            $publishResult = & (Join-Path $RepositoryRoot 'packaging\validate\Invoke-BoundedProcess.ps1') `
                -FileName dotnet -ProcessArguments $publishArguments -StorageScope $workingStorage `
                -EnvironmentVariables $publishEnvironment -TimeoutSeconds (
                    (Get-Content -LiteralPath (Join-Path $PSScriptRoot 'cold-publish-test-contract.json') -Raw |
                        ConvertFrom-Json).PrepareSeconds)
            $publishLog = $publishResult.StandardOutput -split '\r?\n'
            Write-Host $publishResult.StandardOutput
            Write-Host $publishResult.StandardError
            if ($publishResult.ExitCode -ne 0)
            {
                throw "The real production Release publish failed with exit code $($publishResult.ExitCode)."
            }

            $appAssemblySource = Join-Path `
                $dotnetArtifactsDirectory `
                'bin\Phantom.Workspaces\release_win-x64\Phantom.Workspaces.dll'
            $mxcSdkAssemblySource = Join-Path `
                $dotnetArtifactsDirectory `
                'bin\Microsoft.Mxc.Sdk\release\Microsoft.Mxc.Sdk.dll'
            $wrapperAssemblySource = Join-Path `
                $dotnetArtifactsDirectory `
                'bin\Phantom.Workspaces.Copilot.Cli.Wrapper\release_win-x64\phantom-copilot-wrapper.dll'
            $llmCoreAssemblySource = Join-Path `
                $dotnetArtifactsDirectory `
                'bin\Phantom.Workspaces.Llm.Core\release_win-x64\Phantom.Workspaces.Llm.Core.dll'
            $appExecutableSource = Join-Path $publishDirectory 'Phantom.Workspaces.exe'
            [xml] $mxcSdkProject = Get-Content -LiteralPath (
                Join-Path $RepositoryRoot `
                    'microsoft\mxc\sdk\dotnet\Microsoft.Mxc.Sdk\Microsoft.Mxc.Sdk.csproj') -Raw
            $mxcSdkProjectVersions = @(
                $mxcSdkProject.Project.PropertyGroup |
                    ForEach-Object { [string] $_.Version } |
                    Where-Object { -not [string]::IsNullOrWhiteSpace($_) }
            )
            if ($mxcSdkProjectVersions.Count -ne 1)
            {
                throw 'Microsoft.Mxc.Sdk.csproj must declare exactly one project version.'
            }
            $mxcSdkProjectVersion = $mxcSdkProjectVersions[0].Trim()
            & (Join-Path $RepositoryRoot 'packaging\validate\Assert-PhantomReleaseVersion.ps1') `
                -ExpectedVersion $appReleaseVersion `
                -ApplicationAssemblyPath $appAssemblySource `
                -ApplicationExecutablePath $appExecutableSource

            $parentPrefix = 'Copilot wrapper child PublishDir: '
            $childPrefix = 'Copilot wrapper child confirmed parent PublishDir: '
            $parentPublishDirectories = @(
                $publishLog |
                    ForEach-Object { [string] $_ } |
                    Where-Object { $_.Contains($parentPrefix, [StringComparison]::Ordinal) } |
                    ForEach-Object {
                        $_.Substring($_.IndexOf(
                            $parentPrefix,
                            [StringComparison]::Ordinal) + $parentPrefix.Length).Trim().TrimEnd('\', '/')
                    }
            )
            $childPublishDirectories = @(
                $publishLog |
                    ForEach-Object { [string] $_ } |
                    Where-Object { $_.Contains($childPrefix, [StringComparison]::Ordinal) } |
                    ForEach-Object {
                        $_.Substring($_.IndexOf(
                            $childPrefix,
                            [StringComparison]::Ordinal) + $childPrefix.Length).Trim().TrimEnd('\', '/')
                    }
            )
            if ($parentPublishDirectories.Count -ne 1 -or
                $childPublishDirectories.Count -ne 1 -or
                $parentPublishDirectories[0] -ne $childPublishDirectories[0] -or
                -not [IO.Path]::IsPathFullyQualified($parentPublishDirectories[0]))
            {
                throw "The production publish did not prove one identical absolute parent/child wrapper PublishDir."
            }

            & (Join-Path $RepositoryRoot 'packaging\validate\Assert-CopilotRuntimePayload.ps1') `
                -PayloadDirectory $publishDirectory `
                -RuntimeIdentifier $runtimeIdentifier -StorageScope $workingStorage
            & (Join-Path $RepositoryRoot 'packaging\validate\Assert-MxcRuntimePayload.ps1') `
                -PayloadDirectory $publishDirectory `
                -RuntimeIdentifier $runtimeIdentifier `
                -ManagedOutputPath $dotnetArtifactsDirectory
            & (Join-Path $RepositoryRoot 'packaging\zip\New-ReleaseZip.ps1') `
                -PublishDirectory $publishDirectory `
                -Version $appReleaseVersion `
                -RuntimeIdentifier $runtimeIdentifier `
                -OutputDirectory $releaseAssetsDirectory
            $releaseArchiveName =
                "Phantom.Workspaces-$appReleaseVersion-$runtimeIdentifier.zip"
            $zipPath = Join-Path `
                $releaseAssetsDirectory `
                $releaseArchiveName
            & (Join-Path $RepositoryRoot 'packaging\validate\Assert-CopilotRuntimeZip.ps1') `
                -ZipPath $zipPath `
                -RuntimeIdentifier $runtimeIdentifier -ParentScope $workingStorage
            & (Join-Path $RepositoryRoot 'packaging\validate\Assert-MxcRuntimeZip.ps1') `
                -ZipPath $zipPath `
                -RuntimeIdentifier $runtimeIdentifier `
                -ManagedOutputPath $dotnetArtifactsDirectory -ParentScope $workingStorage
        }
        finally
        {
            $env:CARGO_TARGET_DIR = $savedCargoTargetDirectory
        }

        $wrapperSource = Join-Path `
            $publishDirectory `
            'runtimes\win-x64\native\phantom-copilot-wrapper.exe'
        $wrapperBuildDirectory = Join-Path `
            $dotnetArtifactsDirectory `
            'bin\Phantom.Workspaces.Copilot.Cli.Wrapper\release_win-x64'
        $copilotSource = Get-ChildItem `
                -LiteralPath $wrapperBuildDirectory `
                -Filter 'copilot.exe' `
                -File `
                -Recurse |
            Where-Object {
                $_.FullName.Contains(
                    [IO.Path]::Combine('runtimes', 'win-x64', 'native'),
                    [StringComparison]::OrdinalIgnoreCase)
            } |
            Select-Object -First 1 -ExpandProperty FullName
        $copilotRuntimeSource = Get-ChildItem `
                -LiteralPath $wrapperBuildDirectory `
                -Filter 'copilot_runtime.dll' `
                -File `
                -Recurse |
            Where-Object {
                $_.FullName.Contains(
                    [IO.Path]::Combine('runtimes', 'win-x64', 'native'),
                    [StringComparison]::OrdinalIgnoreCase)
            } |
            Select-Object -First 1 -ExpandProperty FullName
        $copilotSdkWrapperSource = Join-Path (Split-Path $copilotSource) 'copilot-runtime.exe'
        $copilotNodeSource = Join-Path (Split-Path $copilotSource) 'runtime.node'
        $copilotLicenseSource = Get-ChildItem `
                -LiteralPath $wrapperBuildDirectory `
                -Filter 'LICENSE.md' `
                -File `
                -Recurse |
            Where-Object {
                $_.FullName.Contains(
                    [IO.Path]::Combine('runtimes', 'win-x64', 'native'),
                    [StringComparison]::OrdinalIgnoreCase)
            } |
            Select-Object -First 1 -ExpandProperty FullName
        $mxcFfiSource = Join-Path `
            $cargoTargetDirectory `
            "$nativeTarget\$nativeProfile\mxc_ffi.dll"
        $plmSource = Join-Path `
            $cargoTargetDirectory `
            "$nativeTarget\$nativeProfile\plm.exe"
        $bindingsSource = Join-Path `
            $RepositoryRoot `
            'microsoft\mxc\sdk\dotnet\Microsoft.Mxc.Sdk\Native\NativeMethods.g.cs'
        $mxcLicenseSource = Join-Path $RepositoryRoot 'microsoft\mxc\LICENSE.md'
        $runtimeConfigSource = Get-ChildItem `
                -LiteralPath (Join-Path $dotnetArtifactsDirectory 'bin\Phantom.Workspaces.Containers') `
                -Filter 'Phantom.Workspaces.Containers.runtimeconfig.json' `
                -File `
                -Recurse |
            Where-Object {
                $_.FullName.Contains(
                    [IO.Path]::Combine('release_win-x64', ''),
                    [StringComparison]::OrdinalIgnoreCase)
            } |
            Select-Object -First 1 -ExpandProperty FullName

        $copilotInputRoots = @(
            (Join-Path $productionIntermediateDirectory 'copilot-cli')
            (Join-Path $dotnetArtifactsDirectory 'obj\Phantom.Workspaces.Llm.Core\release_win-x64\copilot-cli')
        )
        $copilotInputRoot = $copilotInputRoots |
            Where-Object { Test-Path -LiteralPath $_ -PathType Container } |
            Select-Object -First 1
        if ([string]::IsNullOrWhiteSpace($copilotInputRoot))
        {
            throw "The production publish did not retain its checksum-verified Copilot CLI inputs."
        }
        $copilotArchiveMatches = @(
            Get-ChildItem `
                -LiteralPath $copilotInputRoot `
                -Filter 'copilot.tgz' `
                -File `
                -Recurse
        )
        if ($copilotArchiveMatches.Count -ne 1)
        {
            throw "The wrapper prerequisite must resolve exactly one Copilot CLI source archive; found $($copilotArchiveMatches.Count)."
        }
        $copilotInputDirectory = $copilotArchiveMatches[0].Directory.FullName
        if ($copilotArchiveMatches[0].Directory.Name -ne $copilotCliPlatform -or
            $copilotArchiveMatches[0].Directory.Parent.Name -ne $copilotCliVersion)
        {
            throw "The Copilot CLI input path does not match SDK version $copilotCliVersion and platform $copilotCliPlatform."
        }
        $copilotArchivePath = $copilotArchiveMatches[0].FullName
        $copilotChecksumsPath = Join-Path $copilotInputDirectory 'SHA256SUMS.txt'
        $copilotInputExecutable = Join-Path `
            $copilotInputDirectory `
            "prebuilds\$copilotCliPlatform\copilot-runtime.exe"
        $copilotInputRuntimeLibrary = Join-Path `
            $copilotInputDirectory `
            "prebuilds\$copilotCliPlatform\runtime.node"
        $copilotInputLicense = Join-Path $copilotInputDirectory 'LICENSE.md'
        foreach ($copilotInput in @(
            $copilotChecksumsPath
            $copilotInputExecutable
            $copilotInputRuntimeLibrary
            $copilotInputLicense))
        {
            if (-not (Test-Path -LiteralPath $copilotInput -PathType Leaf))
            {
                throw "The Copilot CLI source input is incomplete: '$copilotInput'."
            }
        }

        $copilotAssetName = "github-copilot-$copilotCliVersion-$copilotCliPlatform.tgz"
        $copilotChecksumPattern =
            "^(?<hash>[0-9a-fA-F]{64})[\t ]+\*?$([Regex]::Escape($copilotAssetName))[\t ]*$"
        $copilotChecksumMatches = @(
            Get-Content -LiteralPath $copilotChecksumsPath |
                Where-Object { $_ -match $copilotChecksumPattern }
        )
        if ($copilotChecksumMatches.Count -ne 1 -or
            $copilotChecksumMatches[0] -notmatch $copilotChecksumPattern)
        {
            throw "The Copilot CLI checksum manifest must contain exactly one entry for '$copilotAssetName'."
        }
        $copilotCliArchiveSha256 = (Get-Sha256 $copilotArchivePath)
        if ($copilotCliArchiveSha256 -ne $Matches.hash.ToLowerInvariant())
        {
            throw "The Copilot CLI source archive hash does not match SHA256SUMS.txt."
        }
        $copilotCliChecksumsSha256 = Get-Sha256 $copilotChecksumsPath
        $copilotCliDownloadUrl =
            "$copilotCliReleaseBaseUrl/v$copilotCliVersion/$copilotAssetName"
        $copilotCliChecksumsUrl =
            "$copilotCliReleaseBaseUrl/v$copilotCliVersion/SHA256SUMS.txt"

        $requiredSources = @(
            $wrapperSource
            $copilotSource
            $copilotSdkWrapperSource
            $copilotNodeSource
            $copilotRuntimeSource
            $copilotLicenseSource
            $mxcFfiSource
            $plmSource
            $mxcLicenseSource
            $bindingsSource
            $runtimeConfigSource
            $appAssemblySource
            $mxcSdkAssemblySource
            $wrapperAssemblySource
            $llmCoreAssemblySource
        )
        foreach ($requiredSource in $requiredSources)
        {
            if ([string]::IsNullOrWhiteSpace($requiredSource))
            {
                throw "The wrapper prerequisite did not report every required artifact."
            }
            if (-not (Test-Path -LiteralPath $requiredSource -PathType Leaf))
            {
                throw "The wrapper prerequisite did not produce required artifact '$requiredSource'."
            }
        }
        if ((Get-Sha256 $copilotSource) -ne
            (Get-Sha256 $copilotInputExecutable))
        {
            throw "The published copilot.exe does not match the checksum-verified CLI source."
        }
        if ((Get-Sha256 $copilotSdkWrapperSource) -ne
            (Get-Sha256 $copilotInputExecutable))
        {
            throw "The SDK copilot-runtime.exe does not match the checksum-verified CLI source."
        }
        if ((Get-Sha256 $copilotNodeSource) -ne
            (Get-Sha256 $copilotInputRuntimeLibrary))
        {
            throw "The SDK runtime.node does not match the checksum-verified CLI source."
        }
        if ((Get-Sha256 $copilotRuntimeSource) -ne
            (Get-Sha256 $copilotInputRuntimeLibrary))
        {
            throw "The published copilot_runtime.dll does not match the checksum-verified CLI source."
        }
        if ((Get-Sha256 $copilotLicenseSource) -ne
            (Get-Sha256 $copilotInputLicense))
        {
            throw "The published Copilot LICENSE.md does not match the checksum-verified CLI source."
        }

        $artifactSources = [ordered]@{
            'prepared/Microsoft.Mxc.Sdk.dll' = $mxcSdkAssemblySource
            'prepared/Phantom.Workspaces.Llm.Core.dll' = $llmCoreAssemblySource
            'prepared/Phantom.Workspaces.dll' = $appAssemblySource
            'prepared/phantom-copilot-wrapper.exe' = $wrapperSource
            'prepared/phantom-copilot-wrapper.dll' = $wrapperAssemblySource
            'prepared/copilot.exe' = $copilotSource
            'prepared/copilot-runtime.exe' = $copilotSdkWrapperSource
            'prepared/copilot_runtime.dll' = $copilotRuntimeSource
            'prepared/runtime.node' = $copilotNodeSource
            'prepared/LICENSE.md' = $copilotLicenseSource
            'prepared/mxc_ffi.dll' = $mxcFfiSource
            'prepared/plm.exe' = $plmSource
            'prepared/MXC-LICENSE.md' = $mxcLicenseSource
            'prepared/NativeMethods.g.cs' = $bindingsSource
            'prepared/Phantom.Workspaces.Containers.runtimeconfig.json' = $runtimeConfigSource
        }
        $artifacts = foreach ($entry in $artifactSources.GetEnumerator())
        {
            $destination = Join-Path $stagingDirectory $entry.Key
            Copy-Item -LiteralPath $entry.Value -Destination $destination
            [ordered]@{
                RelativePath = $entry.Key
                Sha256 = Get-Sha256 $destination
            }
        }

        $cacheKey = Get-PreparedCacheKey `
            -SourceFingerprint $sourceFingerprint `
            -CopilotSdkPackageVersion $copilotSdkPackageVersion `
            -CopilotSdkPackageSha512 $copilotSdkPackageSha512 `
            -CopilotCliVersion $copilotCliVersion `
            -CopilotCliPlatform $copilotCliPlatform `
            -CopilotCliDownloadUrl $copilotCliDownloadUrl `
            -CopilotCliChecksumsUrl $copilotCliChecksumsUrl `
            -CopilotCliArchiveSha256 $copilotCliArchiveSha256 `
            -CopilotCliChecksumsSha256 $copilotCliChecksumsSha256 `
            -Artifacts @($artifacts)
        $manifest = [ordered]@{
            SchemaVersion = 5
            CacheKey = $cacheKey
            SourceFingerprint = $sourceFingerprint
            AppReleaseVersion = $appReleaseVersion
            AppAssemblyVersion = [Reflection.AssemblyName]::GetAssemblyName(
                $appAssemblySource).Version.ToString(3)
            AppFileVersion = ([Version] (
                [Diagnostics.FileVersionInfo]::GetVersionInfo(
                    $appAssemblySource).FileVersion)).ToString(3)
            AppInformationalVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo(
                $appAssemblySource).ProductVersion
            AppExecutableFileVersion = ([Version] (
                [Diagnostics.FileVersionInfo]::GetVersionInfo(
                    $appExecutableSource).FileVersion)).ToString(3)
            AppExecutableProductVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo(
                $appExecutableSource).ProductVersion
            MxcSdkProjectVersion = $mxcSdkProjectVersion
            MxcSdkAssemblyVersion = [Reflection.AssemblyName]::GetAssemblyName(
                $mxcSdkAssemblySource).Version.ToString(3)
            CopilotWrapperAssemblyVersion = [Reflection.AssemblyName]::GetAssemblyName(
                $wrapperAssemblySource).Version.ToString(3)
            LlmCoreAssemblyVersion = [Reflection.AssemblyName]::GetAssemblyName(
                $llmCoreAssemblySource).Version.ToString(3)
            ReleaseArchiveName = $releaseArchiveName
            Configuration = $configuration
            RuntimeIdentifier = $runtimeIdentifier
            NativeTarget = $nativeTarget
            NativeProfile = $nativeProfile
            NativePackages = $nativePackages
            NativeFeatures = $nativeFeatures
            CopilotSdkPackageVersion = $copilotSdkPackageVersion
            CopilotSdkPackageSha512 = $copilotSdkPackageSha512
            CopilotCliVersion = $copilotCliVersion
            CopilotCliPlatform = $copilotCliPlatform
            CopilotCliDownloadUrl = $copilotCliDownloadUrl
            CopilotCliChecksumsUrl = $copilotCliChecksumsUrl
            CopilotCliArchiveSha256 = $copilotCliArchiveSha256
            CopilotCliChecksumsSha256 = $copilotCliChecksumsSha256
            CopilotCliGraphPath = [IO.Path]::GetRelativePath(
                $dotnetArtifactsDirectory,
                $copilotSource).Replace('\', '/')
            ContainerRuntimeConfigGraphPath = [IO.Path]::GetRelativePath(
                $dotnetArtifactsDirectory,
                $runtimeConfigSource).Replace('\', '/')
            RustcIdentity = $rustcIdentity
            CargoIdentity = $cargoIdentity
            DotNetIdentity = $dotnetIdentity
            ProductionPublishValidated = $true
            ProductionPublishWrapperPath = [IO.Path]::GetRelativePath(
                $publishDirectory,
                $wrapperSource).Replace('\', '/')
            Artifacts = $artifacts
        }
        $manifest | ConvertTo-Json -Depth 5 |
            Set-Content -LiteralPath (Join-Path $stagingDirectory 'prerequisite.json') -Encoding utf8
        Set-Content `
            -LiteralPath (Join-Path $stagingDirectory 'prerequisite.fingerprint') `
            -Value $cacheKey `
            -Encoding utf8NoBOM

        $cacheDirectory = Join-Path $CacheRoot $cacheKey.Substring(0, 16)
        if (Test-CompletedCache $cacheDirectory $CacheRoot $sourceFingerprint)
        {
            Remove-Item -LiteralPath $stagingDirectory -Recurse -Force
        }
        else
        {
            if (Test-Path -LiteralPath $cacheDirectory)
            {
                Remove-Item -LiteralPath $cacheDirectory -Recurse -Force
            }
            [IO.Directory]::Move($stagingDirectory, $cacheDirectory)
        }
        $stagingDirectory = $null
        if (-not (Test-CompletedCache $cacheDirectory $CacheRoot $sourceFingerprint))
        {
            throw "The newly prepared Copilot wrapper prerequisite failed completed-cache validation."
        }
        Write-Host "Prepared Copilot wrapper prerequisite $cacheKey."
    }
    else
    {
        Write-Host "Using verified Copilot wrapper prerequisite $cacheKey."
    }

    $pathOutputDirectory = Split-Path -Parent $PathOutputFile
    New-Item -ItemType Directory -Path $pathOutputDirectory -Force | Out-Null
    $temporaryPathOutput = "$PathOutputFile.pending"
    Assert-PrerequisiteOwnedPath $temporaryPathOutput $ProjectDirectory | Out-Null
    Set-Content -LiteralPath $temporaryPathOutput -Value $cacheDirectory -Encoding utf8NoBOM
    [IO.File]::Move($temporaryPathOutput, $PathOutputFile, $true)
    if ($null -ne $workingStorage) { $workingStorage.Complete() }
}
catch
{
    $preparationFailure = $_.Exception
    if ($null -ne $workingStorage)
    {
        $workingStorage.Retain("Prerequisite failure preserved at $($workingStorage.Path); cache transaction $stagingDirectory; pointer $PathOutputFile.pending")
    }
    throw
}
finally
{
    $retirementFailures = [Collections.Generic.List[Exception]]::new()
    foreach ($resource in @($workingStorage, $workingParent))
    {
        if ($null -eq $resource) { continue }
        try { $resource.Dispose() } catch { $retirementFailures.Add($_.Exception) }
    }
    if ($ownsMutex)
    {
        try { $mutex.ReleaseMutex() } catch { $retirementFailures.Add($_.Exception) }
    }
    foreach ($resource in @($mutex, $rootLease))
    {
        try { $resource.Dispose() } catch { $retirementFailures.Add($_.Exception) }
    }
    if ($retirementFailures.Count)
    {
        if ($null -ne $preparationFailure) { $retirementFailures.Insert(0, $preparationFailure) }
        throw [AggregateException]::new('Prerequisite preparation and/or retirement failed.', $retirementFailures)
    }
}
