using System.IO.Compression;

namespace Phantom.Workspaces.Install.Tests;

public sealed class MxcZipStorageTests
{
    [Fact]
    public async Task MxcZip_FailureRetainsExtraction_AndSameScenarioPrecleansAndCleansOnSuccess()
    {
        await RunAsync("""
            $broker = & "$checkout/scripts/Import-TestStorageBroker.ps1" -HostBinaryLocation $binary
            $role = [Phantom.Workspaces.Testing.Storage.TestStorageBroker]::ScenarioDirectoryName('zip-mxc-win-x64-payload.zip')
            $scenario = Join-Path $broker.BaseDirectory $role
            function ValidateZip {
                & $validator -ZipPath $zip -RuntimeIdentifier win-x64 -ManagedOutputPath $root -HostBinaryLocation $binary
            }
            try {
                ValidateZip
                throw 'Expected payload validation failure'
            } catch {
                if ($_ -notlike '*MXC runtime payload is incomplete*') { throw }
            }
            $extract = Join-Path $scenario 'extract'
            if (!(Test-Path -LiteralPath (Join-Path $extract 'receipt.txt'))) { throw 'Failure lost its extraction' }
            if (Test-Path -Path (Join-Path $root '.mxc-validation-*')) { throw 'Archive-adjacent scratch' }
            Set-Content -LiteralPath (Join-Path $extract 'stale.txt') -Value 'must preclean'
            Copy-Item -LiteralPath $syntheticPayload -Destination $payload -Force
            ValidateZip
            if (Test-Path -LiteralPath $scenario) { throw 'Success left the scenario behind' }
            if (!(Test-Path -LiteralPath $zip)) { throw 'The input archive is not owned scratch' }
            """);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MxcZip_ParentOwnsCleanup_AndDuplicateRoleCannotPreclean(bool parentSucceeds)
    {
        await RunAsync("""
            Copy-Item -LiteralPath $syntheticPayload -Destination $payload -Force
            $broker = & "$checkout/scripts/Import-TestStorageBroker.ps1" -HostBinaryLocation $binary
            $parent = $broker.CreateScope('parent')
            $receipt = Join-Path $parent.Path 'zip-m/extract/receipt.txt'
            try {
                $arguments = @{
                    ZipPath = $zip; RuntimeIdentifier = 'win-x64'
                    ManagedOutputPath = $root; ParentScope = $parent
                }
                & $validator @arguments
                if (!(Test-Path -LiteralPath $receipt)) { throw 'Child prematurely deleted evidence' }
                try {
                    & $validator @arguments
                    throw 'Expected duplicate-role rejection'
                } catch {
                    if ($_ -notlike '*distinct stable role*') { throw }
                }
                if (!(Test-Path -LiteralPath $receipt)) { throw 'Duplicate role deleted original evidence' }
                if ($parentSucceeds) { $parent.Complete() }
            } finally {
                $parent.Dispose()
            }
            if ((Test-Path -LiteralPath $receipt) -eq $parentSucceeds) { throw 'Parent outcome was not respected' }
            """, parentSucceeds);
    }

    private static async Task RunAsync(string body, bool parentSucceeds = false)
    {
        var repository = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(repository.FullName, "Phantom.Workspaces.slnx")))
            repository = repository.Parent ?? throw new DirectoryNotFoundException("No product checkout");

        // The broker rejects scratch inside its checkout. Mirror just the script inputs so the
        // test can use an isolated scratch sibling without touching the machine's broker namespace.
        var root = Path.Combine(repository.FullName, "artifacts", $"mxc-zip-storage-{Guid.NewGuid():N}");
        var checkout = Path.Combine(root, "checkout");
        var scratch = Path.Combine(root, "scratch");
        Directory.CreateDirectory(scratch);
        try
        {
            foreach (var file in new[]
            {
                "Phantom.Workspaces.slnx",
                "Phantom.Workspaces.Testing.Storage/TestStorageBroker.cs",
                "scripts/Import-TestStorageBroker.ps1",
                "scripts/Invoke-TestStorageScenario.ps1",
                "packaging/validate/Assert-MxcRuntimeZip.ps1",
                "packaging/validate/Assert-MxcRuntimePayload.ps1",
            })
            {
                var destination = Path.Combine(checkout, file);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(Path.Combine(repository.FullName, file), destination);
            }
            var zip = Path.Combine(root, "payload.zip");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            using (var receipt = new StreamWriter(archive.CreateEntry("receipt.txt").Open()))
                receipt.Write("extracted");

            File.WriteAllText(Path.Combine(root, "synthetic-payload.ps1"), """
                param($PayloadDirectory, $RuntimeIdentifier, $ManagedOutputPath)
                if ($RuntimeIdentifier -ne 'win-x64' -or !(Test-Path -LiteralPath $ManagedOutputPath)) {
                    throw 'Validator changed its payload arguments'
                }
                if ((Get-Content -LiteralPath (Join-Path $PayloadDirectory 'receipt.txt') -Raw) -ne 'extracted') {
                    throw 'Validator did not extract the archive'
                }
                if (Test-Path -LiteralPath (Join-Path $PayloadDirectory 'stale.txt')) { throw 'Scratch was not precleaned' }
                """);
            var harness = Path.Combine(root, "harness.ps1");
            File.WriteAllText(harness, $$"""
                param($binary)
                $ErrorActionPreference = 'Stop'
                $root = $PSScriptRoot
                $env:TEMP = $env:TMP = $env:TMPDIR = Join-Path $root 'scratch'
                Get-ChildItem Env:PHANTOM_TEST_STORAGE_* | Remove-Item
                $checkout = Join-Path $root 'checkout'
                Set-Location -LiteralPath $checkout
                $validator = Join-Path $checkout 'packaging/validate/Assert-MxcRuntimeZip.ps1'
                $payload = Join-Path $checkout 'packaging/validate/Assert-MxcRuntimePayload.ps1'
                $syntheticPayload = Join-Path $root 'synthetic-payload.ps1'
                $zip = Join-Path $root 'payload.zip'
                $parentSucceeds = ${{parentSucceeds.ToString().ToLowerInvariant()}}
                {{body}}
                """);
            var result = await MxcRepositoryTestSupport.InvokeAsync("pwsh",
                new MxcRepositoryTestSupport.InvocationOptions { Timeout = TimeSpan.FromSeconds(60) },
                "-NoProfile", "-NonInteractive", "-File", harness, typeof(MxcZipStorageTests).Assembly.Location);
            Assert.True(result.ExitCode == 0, result.StandardOutput + result.StandardError);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
