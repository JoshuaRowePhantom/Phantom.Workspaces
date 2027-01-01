using System.Diagnostics;
using System.Text.Json;
using Phantom.Workspaces.Testing;
using Phantom.Workspaces.Testing.Storage;

namespace Phantom.Workspaces.Tests;

public sealed class ProcessStorageHandoffTests
{
    [Theory]
    [InlineData("valid", null)]
    [InlineData("missing-scope", "no issued storage scope")]
    [InlineData("missing-owner", "no issued storage owner")]
    [InlineData("missing-identity", "no issued storage identity")]
    [InlineData("wrong-owner", "not issued by this broker")]
    [InlineData("wrong-identity", "scope or an ancestor was replaced")]
    [InlineData("outside", "outside its issued binary namespace")]
    [InlineData("namespace-base", "outside its issued binary namespace")]
    [InlineData("root-substitution", "scope or an ancestor was replaced")]
    [InlineData("ancestor-substitution", "scope or an ancestor was replaced")]
    public async Task IssuedScope_BorrowsWithoutPrecleanAndRejectsForeignIdentity(string mode, string? expectedError)
    {
        using var parent = TempDirectory.ForTest("handoff-parent");
        using var issued = TempDirectory.CreateInside(parent.Path, "issued");
        using var launcher = TempDirectory.ForTest("handoff-launcher");
        using var foreign = TempDirectory.ForTest("handoff-foreign");
        File.WriteAllText(Path.Combine(issued.Path, "evidence"), "parent evidence");
        File.WriteAllText(Path.Combine(foreign.Path, "sentinel"), "foreign evidence");
        var scope = TestStorageBroker.GetOwnedScope(issued.Path);
        var script = """
            $ErrorActionPreference = 'Stop'
            $null = & $env:BROKER_IMPORT -RepositoryRoot $env:PHANTOM_TEST_STORAGE_CHECKOUT
            $type = 'Phantom.Workspaces.Testing.Storage.TestStorageBroker' -as [type]
            try {
                $scope = $type::BorrowIssuedScope()
                try {
                    if ($env:BROKER_EXPECTED_ERROR) { throw 'Missing handoff rejection.' }
                    $duplicateRejected = $false
                    try { $null = $type::BorrowIssuedScope() }
                    catch {
                        if (-not $_.Exception.Message.Contains('already attached')) { throw }
                        $duplicateRejected = $true
                    }
                    if (-not $duplicateRejected -or
                        -not [object]::ReferenceEquals($scope, $type::GetOwnedScope($scope.Path))) {
                        throw 'Duplicate attachment lost the active owner.'
                    }
                    $child = $scope.CreateDirectory('domain-child')
                    [IO.File]::WriteAllText((Join-Path $child 'data'), 'child')
                    $type::DeleteOwnedDirectory($child)
                    if ([IO.Directory]::Exists($child)) { throw 'Domain child deletion was deferred.' }
                    $scope.Complete()
                    $type::DeleteOwnedDirectory($scope.Path + [IO.Path]::DirectorySeparatorChar)
                    if ([IO.File]::ReadAllText((Join-Path $scope.Path 'evidence')) -ne 'parent evidence') {
                        throw 'Child completion deleted parent evidence.'
                    }
                    @{ Borrowed = $true } | ConvertTo-Json -Compress
                } finally { $scope.Dispose() }
            } catch {
                if (-not $env:BROKER_EXPECTED_ERROR -or
                    -not $_.Exception.Message.Contains($env:BROKER_EXPECTED_ERROR)) { throw }
                @{ Rejected = $true } | ConvertTo-Json -Compress
            }
            """;
        var start = new ProcessStartInfo("pwsh")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", script })
            start.ArgumentList.Add(argument);
        scope.ConfigureChildProcess(start);
        // Keep the launcher itself outside a deliberately substituted fixture tree.
        var runtime = new ProcessStartInfo();
        TestStorageBroker.GetOwnedScope(launcher.Path).ConfigureChildProcess(runtime);
        start.WorkingDirectory = runtime.WorkingDirectory;
        foreach (var entry in runtime.Environment.Where(entry => !entry.Key.StartsWith("PHANTOM_TEST_STORAGE_", StringComparison.Ordinal)))
            start.Environment[entry.Key] = entry.Value;
        start.Environment["BROKER_IMPORT"] = Path.Combine(TestStorageBroker.FindCheckoutRoot(), "scripts", "Import-TestStorageBroker.ps1");
        start.Environment["BROKER_EXPECTED_ERROR"] = expectedError;
        switch (mode)
        {
            case "missing-scope": start.Environment.Remove(TestStorageBroker.ScopeEnvironmentVariable); break;
            case "missing-owner": start.Environment.Remove(TestStorageBroker.ScopeOwnerEnvironmentVariable); break;
            case "missing-identity": start.Environment.Remove(TestStorageBroker.ScopeIdentityEnvironmentVariable); break;
            case "wrong-owner": start.Environment[TestStorageBroker.ScopeOwnerEnvironmentVariable] = "unissued-owner"; break;
            case "wrong-identity": start.Environment[TestStorageBroker.ScopeIdentityEnvironmentVariable] = "wrong-identity"; break;
            case "outside": start.Environment[TestStorageBroker.ScopeEnvironmentVariable] = Path.GetPathRoot(parent.Path); break;
            case "namespace-base": start.Environment[TestStorageBroker.ScopeEnvironmentVariable] = TestStorageBroker.Shared.BaseDirectory; break;
        }
        var replaced = mode == "root-substitution" ? issued.Path : mode == "ancestor-substitution" ? parent.Path : null;
        var saved = replaced + ".saved";
        var transit = parent.Path + ".transit";
        var issuedInTransit = false;
        var issuedInReplacement = false;
        var originalMoved = false;
        var foreignMoved = false;
        Exception? primaryFailure = null;
        using var use = scope.AcquireUse("Handoff probe exit and both pipe drains");
        try
        {
            if (mode == "ancestor-substitution")
            {
                // As in the broker's ancestor control, move the same open descendant around
                // the parent rename: Windows can otherwise refuse moving that parent.
                Directory.Move(issued.Path, transit);
                issuedInTransit = true;
            }
            if (replaced is not null)
            {
                Directory.Move(replaced, saved);
                originalMoved = true;
                Directory.Move(foreign.Path, replaced);
                foreignMoved = true;
            }
            if (issuedInTransit)
            {
                Directory.Move(transit, issued.Path);
                issuedInTransit = false;
                issuedInReplacement = true;
            }
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Handoff probe did not start.");
            // Retirement proofs must not be canceled with the test's observation.
            var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
            try
            {
                await process.WaitForExitAsync(TestContext.Current.CancellationToken);
                await Task.WhenAll(output, error);
                Assert.True(process.ExitCode == 0, await error);
                using var result = JsonDocument.Parse(await output);
                Assert.True(result.RootElement.GetProperty(expectedError is null ? "Borrowed" : "Rejected").GetBoolean());
            }
            finally
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
                await Task.WhenAll(output, error);
            }
        }
        catch (Exception failure) { primaryFailure = failure; throw; }
        finally
        {
            try
            {
                if (issuedInReplacement)
                {
                    Directory.Move(issued.Path, transit);
                    issuedInTransit = true;
                }
                if (foreignMoved) Directory.Move(replaced!, foreign.Path);
                if (originalMoved) Directory.Move(saved, replaced!);
                if (issuedInTransit) Directory.Move(transit, issued.Path);
            }
            catch (Exception cleanupFailure) when (primaryFailure is not null)
            {
                throw new AggregateException("Handoff control and restoration failed.", primaryFailure, cleanupFailure);
            }
        }
        Assert.Equal("parent evidence", File.ReadAllText(Path.Combine(issued.Path, "evidence")));
        Assert.Equal("foreign evidence", File.ReadAllText(Path.Combine(foreign.Path, "sentinel")));
        Assert.False(File.Exists(Path.Combine(foreign.Path, "evidence")));
    }
}
