namespace Phantom.Workspaces.Install.Tests;

public sealed class PrerequisiteArchiveStorageTests
{
    [Fact]
    public async Task ArchiveAndBothExtractionsAreRetainedOnFailureAndCleanedOnSuccess()
    {
        var repository = MxcRepositoryTestSupport.Root.FullName;
        var root = Path.Combine(repository, "artifacts", $"prerequisite-zip-{Guid.NewGuid():N}");
        var checkout = Path.Combine(root, "checkout");
        var scratch = Path.Combine(root, "scratch");
        Directory.CreateDirectory(scratch);
        try
        {
            foreach (var file in new[]
            {
                @"Phantom.Workspaces.slnx",
                @"Phantom.Workspaces.Testing.Storage\TestStorageBroker.cs",
                @"scripts\Import-TestStorageBroker.ps1",
                @"scripts\Invoke-TestStorageScenario.ps1",
                @"scripts\Test-CopilotPrerequisiteReleaseArchive.ps1",
                @"packaging\zip\New-ReleaseZip.ps1",
                @"packaging\validate\Assert-CopilotRuntimeZip.ps1",
                @"packaging\validate\Assert-MxcRuntimeZip.ps1",
            })
            {
                var destination = Path.Combine(checkout, file);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(Path.Combine(repository, file), destination);
            }
            var validators = Path.Combine(checkout, "packaging", "validate");
            File.WriteAllText(Path.Combine(validators, "Assert-CopilotRuntimePayload.ps1"), """
                param($PayloadDirectory, $RuntimeIdentifier, $ParentScope, [switch] $SkipStartupSmoke, [switch] $SkipSdkStartupSmoke)
                if ($RuntimeIdentifier -ne 'win-x64' -or $SkipStartupSmoke -or $SkipSdkStartupSmoke -or
                    $null -eq $ParentScope -or !(Test-Path -LiteralPath (Join-Path $PayloadDirectory 'Phantom.Workspaces.exe'))) {
                    throw 'Copilot ZIP did not validate its extracted payload'
                }
                """);
            File.WriteAllText(Path.Combine(validators, "Assert-MxcRuntimePayload.ps1"), """
                param($PayloadDirectory, $RuntimeIdentifier, $ManagedOutputPath)
                if ($RuntimeIdentifier -ne 'win-x64' -or
                    !(Test-Path -LiteralPath (Join-Path $PayloadDirectory 'Phantom.Workspaces.exe')) -or
                    (Get-Content -LiteralPath (Join-Path $ManagedOutputPath 'marker') -Raw) -ne 'durable') {
                    throw 'MXC ZIP did not validate its extracted payload and managed output'
                }
                if ($env:PHANTOM_TEST_FAIL_MXC) { throw 'intentional MXC validation failure' }
                """);
            var harness = Path.Combine(root, "harness.ps1");
            File.WriteAllText(harness, """
                $ErrorActionPreference = 'Stop'
                $env:TEMP = $env:TMP = $env:TMPDIR = Join-Path $PSScriptRoot 'scratch'
                Get-ChildItem Env:PHANTOM_TEST_STORAGE_* | Remove-Item
                $checkout = Join-Path $PSScriptRoot 'checkout'
                Set-Location -LiteralPath $checkout
                $publish = Join-Path $PSScriptRoot 'publish'
                $managed = Join-Path $PSScriptRoot 'managed'
                New-Item -ItemType Directory -Path $publish,$managed | Out-Null
                $binary = Join-Path $publish 'Phantom.Workspaces.exe'
                Set-Content -LiteralPath $binary -Value 'fixture'
                Set-Content -LiteralPath (Join-Path $managed 'marker') -Value 'durable' -NoNewline
                $broker = & '.\scripts\Import-TestStorageBroker.ps1' -HostBinaryLocation $binary
                $scope = Join-Path $broker.BaseDirectory 'cw-zip'
                function Validate {
                    & '.\scripts\Test-CopilotPrerequisiteReleaseArchive.ps1' -RepositoryRoot $checkout `
                        -PublishDirectory $publish -ManagedOutputPath $managed -Version 0.0.21 -RuntimeIdentifier win-x64
                }
                $env:PHANTOM_TEST_FAIL_MXC = '1'
                try { Validate; throw 'Expected validation failure' }
                catch { if ($_ -notlike '*intentional MXC validation failure*') { throw } }
                foreach ($entry in 'z\Phantom.Workspaces-0.0.21-win-x64.zip',
                    'z\Phantom.Workspaces-0.0.21-win-x64.zip.sha256',
                    'zip-c\extract\Phantom.Workspaces.exe', 'zip-m\extract\Phantom.Workspaces.exe') {
                    if (!(Test-Path -LiteralPath (Join-Path $scope $entry))) { throw "Missing retained evidence: $entry" }
                }
                $env:PHANTOM_TEST_FAIL_MXC = $null
                $archiveName = Validate
                if ($archiveName -isnot [string] -or $archiveName -cne 'Phantom.Workspaces-0.0.21-win-x64.zip') {
                    throw "Expected a single archive name for the prerequisite manifest; got: $archiveName"
                }
                if (Test-Path -LiteralPath $scope) { throw 'Successful archive validation left scratch' }
                if (!(Test-Path -LiteralPath $binary) -or !(Test-Path -LiteralPath (Join-Path $managed 'marker'))) {
                    throw 'Archive validation deleted input outputs'
                }
                """);
            var result = await MxcRepositoryTestSupport.InvokeAsync("pwsh",
                new MxcRepositoryTestSupport.InvocationOptions { Timeout = TimeSpan.FromMinutes(1) },
                "-NoProfile", "-NonInteractive", "-File", harness);
            Assert.True(result.ExitCode == 0, result.StandardOutput + result.StandardError);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
