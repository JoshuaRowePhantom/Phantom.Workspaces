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
                @"scripts\cold-publish-test-contract.json",
                @"scripts\test-install.ps1",
                @"packaging\zip\New-ReleaseZip.ps1",
                @"packaging\validate\Invoke-BoundedProcess.ps1",
            })
            {
                var destination = Path.Combine(checkout, file);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(Path.Combine(repository, file), destination);
            }
            var validatorDirectory = Path.Combine(checkout, "packaging", "validate");
            File.Move(Path.Combine(validatorDirectory, "Invoke-BoundedProcess.ps1"),
                Path.Combine(validatorDirectory, "Bounded.ps1"));
            File.WriteAllText(Path.Combine(validatorDirectory, "FakePublish.ps1"), """
                $ErrorActionPreference = 'Stop'
                if ($env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH -ne 'false') { throw 'Publish changed PATH opt-out' }
                $publishArguments = @($env:INSTALL_FIXTURE_ARGUMENTS | ConvertFrom-Json)
                $destination = $publishArguments[[Array]::IndexOf($publishArguments, '-o') + 1]
                $scope = $env:PHANTOM_TEST_STORAGE_SCOPE
                if ((Split-Path $env:CARGO_TARGET_DIR) -ne $scope -or
                    !($publishArguments -like "-p:ArtifactsPath=$scope\b-*") -or
                    $publishArguments -notcontains '-p:PublishReadyToRun=false') { throw 'Publish scratch or FastPublish lost' }
                foreach ($cache in $env:CARGO_HOME, $env:RUSTUP_HOME, $env:NUGET_PACKAGES) {
                    if ($cache -ne $env:INSTALL_FIXTURE_CACHE) { throw 'Durable cache was redirected' }
                }
                if ($env:INSTALL_FIXTURE_PUBLISH -eq 'nonzero') {
                    [Console]::Out.WriteLine('publish stdout evidence')
                    [Console]::Error.WriteLine('publish stderr evidence')
                    exit 42
                }
                $native = Join-Path $destination 'runtimes\win-x64\native'
                New-Item -ItemType Directory -Force -Path $native | Out-Null
                Set-Content -LiteralPath (Join-Path $destination 'Phantom.Workspaces.exe') -Value exe
                Set-Content -LiteralPath (Join-Path $native 'copilot.exe') -Value cli
                """);
            File.WriteAllText(Path.Combine(validatorDirectory, "Invoke-BoundedProcess.ps1"), """
                param($FileName, $ProcessArguments, $StorageScope, $TimeoutSeconds, $EnvironmentVariables)
                if ($FileName -eq 'dotnet') {
                    if ($TimeoutSeconds -ne 1500) { throw 'Wrong publish deadline' }
                    $EnvironmentVariables.INSTALL_FIXTURE_ARGUMENTS = ConvertTo-Json -InputObject $ProcessArguments -Compress
                    $arguments = @{
                        FileName = (Join-Path $PSHOME 'pwsh.exe')
                        ProcessArguments = @('-NoProfile', '-NonInteractive', '-File', "$PSScriptRoot\FakePublish.ps1")
                        StorageScope = $StorageScope; TimeoutSeconds = $TimeoutSeconds; EnvironmentVariables = $EnvironmentVariables
                    }
                    if ($env:INSTALL_FIXTURE_PUBLISH -eq 'start') {
                        $arguments.FileName = Join-Path $PSScriptRoot 'missing-publish.exe'
                    }
                    & "$PSScriptRoot\Bounded.ps1" @arguments
                    return
                }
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
                $env:CARGO_HOME = $env:RUSTUP_HOME = $env:NUGET_PACKAGES = $env:INSTALL_FIXTURE_CACHE = $env:CARGO_TARGET_DIR
                New-Item -ItemType Directory -Path $env:CARGO_TARGET_DIR | Out-Null
                $sentinel = Join-Path $env:CARGO_TARGET_DIR 'sentinel'
                Set-Content -LiteralPath $sentinel -Value durable
                Set-Location (Join-Path $PSScriptRoot 'checkout')
                $broker = & '.\scripts\Import-TestStorageBroker.ps1' -HostBinaryLocation $binary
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
                foreach ($failure in 'start', 'nonzero') {
                    $before = @(Get-ChildItem -LiteralPath $broker.BaseDirectory -Directory -Filter 'i-*' |
                        Select-Object -ExpandProperty FullName)
                    $env:INSTALL_FIXTURE_PUBLISH = $failure
                    try { Invoke-Installer @{}; throw 'Expected publish failure' } catch {
                        $expected = if ($failure -eq 'start') { '*missing-publish.exe*' } else { '*exit code 42*' }
                        if ($_ -notlike $expected -or $_.Exception -is [AggregateException]) { throw }
                    }
                    $evidence = Get-ChildItem -LiteralPath $broker.BaseDirectory -Directory -Filter 'i-*' |
                        Where-Object FullName -notin $before
                    if (!$evidence -or !(Test-Path -LiteralPath (Join-Path $evidence.FullName 'b-0.0.1'))) { throw 'Publish scratch not retained' }
                    try {
                        [void] [Phantom.Workspaces.Testing.Storage.TestStorageBroker]::GetOwnedScope($evidence.FullName)
                        throw 'Failed publish still has an active owner'
                    } catch { if ($_ -notlike '*no active broker-issued owner*') { throw } }
                    if ($failure -eq 'nonzero' -and (
                        (Get-Content -LiteralPath (Join-Path $evidence.FullName 'publish-0.0.1.stdout.log')) -ne 'publish stdout evidence' -or
                        (Get-Content -LiteralPath (Join-Path $evidence.FullName 'publish-0.0.1.stderr.log')) -ne 'publish stderr evidence')) {
                        throw 'Missing drained publish output'
                    }
                    $env:INSTALL_FIXTURE_PUBLISH = $null
                    Invoke-Installer @{}
                    $after = @(Get-ChildItem -LiteralPath $broker.BaseDirectory -Directory -Filter 'i-*').FullName
                    if (Compare-Object @($before + $evidence.FullName | Where-Object { $_ }) $after) {
                        throw 'Retry touched retained scratch or left its own scratch'
                    }
                }
                $before = @(Get-ChildItem -LiteralPath $broker.BaseDirectory -Directory -Filter 'i-*' |
                    Select-Object -ExpandProperty FullName)
                Invoke-Installer @{ KeepSandbox = $true; SkipUpdate = $true }
                $kept = Get-ChildItem -LiteralPath $broker.BaseDirectory -Directory -Filter 'i-*' |
                    Where-Object FullName -notin $before
                if (!$kept -or (Test-Path -LiteralPath (Join-Path $kept.FullName 'staging\publish-B'))) { throw 'Keep or SkipUpdate lost' }
                $env:INSTALL_FIXTURE_FAIL = '1'
                try { Invoke-Installer @{}; throw 'Expected installer failure' }
                catch { if ($_ -notlike '*Assertion failed: --install --silent exited 0*') { throw } }
                $failed = Get-ChildItem -LiteralPath $broker.BaseDirectory -Directory -Filter 'i-*' |
                    Where-Object FullName -notin ($before + $kept.FullName)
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
