namespace Phantom.Workspaces.Install.Tests;

public sealed class CopilotSdkSmokeStorageTests
{
    [Fact]
    public async Task ProbeFailureRetainsScratch_AndSuccessfulRetryPrecleansAndRemovesIt()
    {
        var repository = MxcRepositoryTestSupport.Root.FullName;
        var root = Path.Combine(repository, "artifacts", $"sdk-smoke-{Guid.NewGuid():N}");
        var checkout = Path.Combine(root, "checkout");
        var scratch = Path.Combine(root, "scratch");
        var validation = Path.Combine(checkout, "packaging", "validate");
        var probe = Path.Combine(validation, "CopilotSdkStartupProbe");
        var native = Path.Combine(checkout, "payload", "runtimes", "win-x64", "native");
        Directory.CreateDirectory(native);
        Directory.CreateDirectory(probe);
        Directory.CreateDirectory(scratch);
        try
        {
            foreach (var file in new[]
            {
                @"Phantom.Workspaces.slnx",
                @"Phantom.Workspaces.Testing.Storage\TestStorageBroker.cs",
                @"scripts\Import-TestStorageBroker.ps1",
                @"scripts\Invoke-TestStorageScenario.ps1",
                @"packaging\validate\Assert-CopilotRuntimePayload.ps1",
                @"packaging\validate\Invoke-BoundedProcess.ps1",
            })
            {
                var destination = Path.Combine(checkout, file);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(Path.Combine(repository, file), destination);
            }
            // Only the preliminary CLI-argument probe is substituted. The SDK stage uses the
            // real bounded launcher and a deterministic dotnet project with no package restores.
            File.Move(Path.Combine(validation, "Invoke-BoundedProcess.ps1"), Path.Combine(validation, "bounded.ps1"));
            File.WriteAllText(Path.Combine(validation, "Invoke-BoundedProcess.ps1"), """
                param($FileName, $ProcessArguments, $TimeoutSeconds, $EnvironmentVariables, $StorageScope)
                if ($FileName -ne 'dotnet') {
                    return [pscustomobject]@{
                        ExitCode = 1; StandardOutput = 'SDK server mode requires --server or --headless'; StandardError = ''
                    }
                }
                if ($TimeoutSeconds -ne 90) { throw 'SDK watchdog changed' }
                & "$PSScriptRoot\bounded.ps1" @PSBoundParameters
                """);
            File.Copy(typeof(CopilotSdkSmokeStorageTests).Assembly.Location, Path.Combine(native, "copilot.exe"));
            foreach (var file in new[] { "copilot-runtime.exe", "runtime.node", "phantom-copilot-wrapper.exe",
                "mxc_ffi.dll", "plm.exe", "MXC-LICENSE.md", "LICENSE.md" })
                File.WriteAllText(Path.Combine(native, file), "GitHub Copilot CLI License");
            File.WriteAllText(Path.Combine(probe, "CopilotSdkStartupProbe.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <OutputType>Exe</OutputType>
                    <ImplicitUsings>enable</ImplicitUsings>
                  </PropertyGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(probe, "Program.cs"), """
                string Env(string name) => Environment.GetEnvironmentVariable(name) ?? throw new Exception(name);
                var scope = Env("PHANTOM_TEST_STORAGE_SCOPE");
                if (Env("DOTNET_ADD_GLOBAL_TOOLS_TO_PATH") != "false" ||
                    Env("NUGET_PACKAGES") != Env("PHANTOM_EXPECTED_PACKAGES") ||
                    Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar) != Path.Combine(scope, "tmp") ||
                    !AppContext.BaseDirectory.StartsWith(Path.Combine(scope, "b") + Path.DirectorySeparatorChar) ||
                    args.Length != 1 || !Path.IsPathFullyQualified(args[0]) || !Directory.Exists(args[0]))
                    throw new Exception("Incorrect scratch, PATH isolation, or payload argument");
                var receipt = Path.Combine(Path.GetTempPath(), "receipt");
                if (File.Exists(receipt)) throw new Exception("Previous scratch survived retry");
                File.WriteAllText(receipt, "probe evidence");
                if (File.Exists(Path.Combine(args[0], "fail")))
                {
                    Console.Error.WriteLine("intentional smoke failure");
                    return 7;
                }
                Console.WriteLine("Copilot SDK StartAsync succeeded");
                return 0;
                """);
            var harness = Path.Combine(root, "harness.ps1");
            File.WriteAllText(harness, """
                param($binary)
                $ErrorActionPreference = 'Stop'
                $env:TEMP = $env:TMP = $env:TMPDIR = Join-Path $PSScriptRoot 'scratch'
                Get-ChildItem Env:PHANTOM_TEST_STORAGE_* | Remove-Item
                Set-Location (Join-Path $PSScriptRoot 'checkout')
                $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'true'
                $env:NUGET_PACKAGES = $env:PHANTOM_EXPECTED_PACKAGES = Join-Path $PSScriptRoot 'packages'
                New-Item -ItemType Directory -Path $env:NUGET_PACKAGES | Out-Null
                Set-Content -LiteralPath (Join-Path $env:NUGET_PACKAGES 'durable') -Value 'keep'
                $broker = & '.\scripts\Import-TestStorageBroker.ps1' -HostBinaryLocation $binary
                $scenario = Join-Path $broker.BaseDirectory 'sdk-smoke'
                function Validate {
                    & '.\packaging\validate\Assert-CopilotRuntimePayload.ps1' -PayloadDirectory 'payload' `
                        -RuntimeIdentifier win-x64 -HostBinaryLocation $binary
                }
                New-Item -ItemType File -Path '.\payload\fail' | Out-Null
                try {
                    Validate
                    throw 'Expected validation failure'
                } catch {
                    if ($_ -notlike '*exit 7*intentional smoke failure*') { throw }
                }
                if (!(Test-Path -LiteralPath (Join-Path $scenario 'tmp\receipt'))) { throw 'Missing retained evidence' }
                if (!(Test-Path -LiteralPath (Join-Path $scenario 'b\obj'))) { throw 'Missing retained build' }
                Remove-Item -LiteralPath '.\payload\fail'
                Validate
                if (Test-Path -LiteralPath $scenario) { throw 'Successful smoke left owned scratch' }
                if ($env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH -ne 'true') { throw 'Parent environment changed' }
                if (!(Test-Path -LiteralPath (Join-Path $env:NUGET_PACKAGES 'durable'))) { throw 'Deleted package cache' }
                if (Test-Path -LiteralPath '.\packaging\validate\CopilotSdkStartupProbe\obj') { throw 'Shared obj escaped' }
                """);
            var result = await MxcRepositoryTestSupport.InvokeAsync("pwsh",
                new MxcRepositoryTestSupport.InvocationOptions { Timeout = TimeSpan.FromMinutes(3) },
                "-NoProfile", "-NonInteractive", "-File", harness, typeof(CopilotSdkSmokeStorageTests).Assembly.Location);
            Assert.True(result.ExitCode == 0, result.StandardOutput + result.StandardError);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
