using GitHub.Copilot;
using Phantom.Workspaces.Testing;
using Phantom.Workspaces.Testing.Storage;

if (args.Length != 1 || !Directory.Exists(args[0]))
    throw new ArgumentException("Expected the installed or published payload directory.");

AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", Path.GetFullPath(args[0]) + Path.DirectorySeparatorChar);
var cliPath = SyntheticCopilotEnvironment.PairedCliPath(args[0]);
if (Environment.GetEnvironmentVariable(TestStorageBroker.ScopeEnvironmentVariable) is not null)
{
    using var parent = TestStorageBroker.BorrowIssuedScope();
    using var scope = parent.CreateChildScope("sdk-smoke");
    await SmokeAsync(scope);
}
else
{
    var broker = TestStorageBroker.ForCheckout(TestStorageBroker.FindCheckoutRoot(), typeof(Program).Assembly.Location);
    await broker.RunScenarioAsync("sdk-smoke", SmokeAsync);
}

async Task SmokeAsync(TestStorageScope scope)
{
    var handoff = new System.Diagnostics.ProcessStartInfo();
    scope.ConfigureChildProcess(handoff);
    var profile = new SyntheticCopilotEnvironment(scope.Path, handoff.Environment
        .Where(entry => entry.Value is not null).ToDictionary(entry => entry.Key, entry => entry.Value!));
    Console.WriteLine($"Copilot SDK smoke synthetic state: {profile.RootDirectory}");
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    SyntheticCopilotEnvironment.ValidateChildProcessEnvironment(profile.Environment);
    await using var client = new CopilotClient(new CopilotClientOptions
    {
        // Validate this payload, never the invoking agent's CLI or default transport.
        Connection = RuntimeConnection.ForStdio(cliPath),
        Mode = CopilotClientMode.CopilotCli,
        BaseDirectory = profile.CopilotHome,
        WorkingDirectory = profile.WorkingDirectory,
        Environment = profile.Environment,
        UseLoggedInUser = false,
    });
    await client.StartAsync(timeout.Token);
    Console.WriteLine("OK  Installed payload Copilot SDK StartAsync succeeded.");
}
