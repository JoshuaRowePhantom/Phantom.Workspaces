using System.Text.Json;

namespace Phantom.Workspaces.Tests;

public sealed partial class ProcessIsolatedSplitAcceptanceTests
{
    [Fact]
    public async Task Preparation_ProductionRepositoryStagesReachPreparedWithinOriginalDeadline()
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var storage = Phantom.Workspaces.Testing.TempDirectory.ForGit("split-preparation-stages");
        var seedPath = Path.Combine(storage.Path, "seed.json");
        await File.WriteAllTextAsync(seedPath, JsonSerializer.Serialize(CreateSeed()), cancellation);
        await using var role = new RoleProcess("prepare", Path.Combine(storage.Path, "entities"), seedPath);
        try
        {
            var protocol = new SplitScenarioProtocol(TimeProvider.System, cancellation);
            var session = await protocol.PrepareAsync(role);
            Assert.Equal(Caller, session.UserComputerProfileEntityId);
            Assert.Equal(0, await role.WaitForExitAsync(cancellation));
            Assert.Contains("completed repository-initialization", role.DiagnosticOutput);
            Assert.Contains("completed git-commit", role.DiagnosticOutput);
            TestContext.Current.TestOutputHelper!.WriteLine(role.DiagnosticOutput);
        }
        catch
        {
            TestContext.Current.TestOutputHelper!.WriteLine(role.DiagnosticOutput);
            throw;
        }
    }
}
