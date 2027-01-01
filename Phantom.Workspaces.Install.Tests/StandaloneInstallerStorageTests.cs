namespace Phantom.Workspaces.Install.Tests;

public sealed class StandaloneInstallerStorageTests
{
    [Fact]
    public async Task StandaloneInstaller_OwnsPackagingAndSandboxAcrossSuccessKeepAndFailure()
    {
        var repository = MxcRepositoryTestSupport.Root.FullName;
        var root = Path.Combine(repository, "artifacts", $"install-storage-{Guid.NewGuid():N}");
        var checkout = Path.Combine(root, "checkout");
        Directory.CreateDirectory(Path.Combine(root, "scratch"));
        try
        {
            foreach (var file in new[]
            {
                @"Phantom.Workspaces.slnx",
                @"Phantom.Workspaces.Testing.Storage\TestStorageBroker.cs",
                @"scripts\Import-TestStorageBroker.ps1",
                @"scripts\Invoke-TestStorageScenario.ps1",
                @"scripts\Invoke-WithDotNetPathOptOut.ps1",
                @"scripts\Invoke-StreamingNativeProcess.ps1",
                @"scripts\test-install.ps1",
                @"packaging\zip\New-ReleaseZip.ps1",
            })
            {
                var destination = Path.Combine(checkout, file);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(Path.Combine(repository, file), destination);
            }
            var validatorDirectory = Path.Combine(checkout, "packaging", "validate");
            Directory.CreateDirectory(validatorDirectory);
            File.WriteAllText(Path.Combine(validatorDirectory, "Invoke-BoundedProcess.ps1"), """
                param($FileName, $ProcessArguments, $StorageScope, $TimeoutSeconds)
                $sandbox = $ProcessArguments[-1]
                if ($TimeoutSeconds -ne 240 -or $ProcessArguments[-2] -ne '--install-root' -or
                    $sandbox -ne (Join-Path $StorageScope.Path 's\test install')) {
                    throw 'Management command did not receive an owned install root as one argument'
                }
                $current = Join-Path $sandbox 'current'
                switch ($ProcessArguments[0]) {
                    '--install' {
                        if ($FileName -ne (Join-Path $StorageScope.Path 'staging\extract-A\Phantom.Workspaces.exe')) {
                            throw 'Install must use the packaged ZIP'
                        }
                        if ($env:INSTALL_FIXTURE_FAIL) { return @{ ExitCode = 7 } }
                        $version = Join-Path $sandbox 'versions\0.0.1'
                        New-Item -ItemType Directory -Path $version -Force | Out-Null
                        Copy-Item -Path (Join-Path (Split-Path $FileName) '*') -Destination $version -Recurse
                        New-Item -ItemType Junction -Path $current -Target $version | Out-Null
                    }
                    '--apply-update' {
                        Remove-Item -LiteralPath $current
                        New-Item -ItemType Junction -Path $current -Target $ProcessArguments[1] | Out-Null
                    }
                    '--uninstall' { Remove-Item -LiteralPath $current }
                    default { throw 'Unexpected management action' }
                }
                @{ ExitCode = 0 }
                """);
            var harness = Path.Combine(root, "harness.ps1");
            File.WriteAllText(harness, """
                param($binary)
                $ErrorActionPreference = 'Stop'
                $env:TEMP = $env:TMP = $env:TMPDIR = Join-Path $PSScriptRoot 'scratch'
                Get-ChildItem Env:PHANTOM_TEST_STORAGE_* | Remove-Item
                $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'true'
                $env:CARGO_TARGET_DIR = Join-Path $PSScriptRoot 'outside'
                New-Item -ItemType Directory -Path $env:CARGO_TARGET_DIR | Out-Null
                $sentinel = Join-Path $env:CARGO_TARGET_DIR 'sentinel'
                Set-Content -LiteralPath $sentinel -Value durable
                Set-Location (Join-Path $PSScriptRoot 'checkout')
                $broker = & '.\scripts\Import-TestStorageBroker.ps1' -HostBinaryLocation $binary
                function dotnet {
                    if ($env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH -ne 'false') { throw 'Publish changed PATH opt-out' }
                    $destination = $args[[Array]::IndexOf($args, '-o') + 1]
                    $scope = Split-Path (Split-Path $destination)
                    if ((Split-Path $env:CARGO_TARGET_DIR) -ne $scope -or
                        !($args -like "-p:ArtifactsPath=$scope\b-*") -or
                        $args -notcontains '-p:PublishReadyToRun=false') { throw 'Publish scratch or FastPublish lost' }
                    $native = Join-Path $destination 'runtimes\win-x64\native'
                    New-Item -ItemType Directory -Force -Path $native | Out-Null
                    Set-Content -LiteralPath (Join-Path $destination 'Phantom.Workspaces.exe') -Value exe
                    Set-Content -LiteralPath (Join-Path $native 'copilot.exe') -Value cli
                    $global:LASTEXITCODE = 0
                }
                function Invoke-Installer($switches) {
                    & '.\scripts\test-install.ps1' -RuntimeIdentifier win-x64 -HostBinaryLocation $binary `
                        -Sandbox 'test install' -FastPublish @switches
                }
                foreach ($unsafe in $env:CARGO_TARGET_DIR, '..\outside', 'NUL', 'test install ') {
                    try {
                        & '.\scripts\test-install.ps1' -RuntimeIdentifier win-x64 -HostBinaryLocation $binary -Sandbox $unsafe
                        throw 'Expected unsafe sandbox rejection'
                    } catch { if ($_ -notlike '*single safe directory name*') { throw } }
                }
                Invoke-Installer @{}
                if (Get-ChildItem -LiteralPath $broker.BaseDirectory -Directory -Filter 'i-*') { throw 'Success left scratch' }
                Invoke-Installer @{ KeepSandbox = $true; SkipUpdate = $true }
                $kept = Get-ChildItem -LiteralPath $broker.BaseDirectory -Directory -Filter 'i-*'
                if (!$kept -or (Test-Path -LiteralPath (Join-Path $kept.FullName 'staging\publish-B'))) { throw 'Keep or SkipUpdate lost' }
                $env:INSTALL_FIXTURE_FAIL = '1'
                try { Invoke-Installer @{}; throw 'Expected installer failure' }
                catch { if ($_ -notlike '*Assertion failed: --install --silent exited 0*') { throw } }
                $failed = Get-ChildItem -LiteralPath $broker.BaseDirectory -Directory -Filter 'i-*' |
                    Where-Object FullName -ne $kept.FullName
                if (!$failed -or !(Test-Path -LiteralPath (Join-Path $failed.FullName 'staging\packages\Phantom.Workspaces-0.0.1-win-x64.zip.sha256'))) {
                    throw 'Failure lost ZIP evidence'
                }
                if (!(Test-Path -LiteralPath $sentinel) -or $env:CARGO_TARGET_DIR -ne (Split-Path $sentinel) -or
                    $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH -ne 'true') { throw 'Caller state changed' }
                """);
            var result = await MxcRepositoryTestSupport.InvokeAsync("pwsh",
                new MxcRepositoryTestSupport.InvocationOptions { Timeout = TimeSpan.FromMinutes(1) },
                "-NoProfile", "-NonInteractive", "-File", harness, typeof(StandaloneInstallerStorageTests).Assembly.Location);
            Assert.True(result.ExitCode == 0, result.StandardOutput + result.StandardError);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
