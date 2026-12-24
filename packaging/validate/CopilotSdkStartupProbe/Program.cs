using System.Diagnostics;
using GitHub.Copilot;

if (args.Length != 1 || !Directory.Exists(args[0]))
    throw new ArgumentException("Expected the installed or published payload directory.");

AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", Path.GetFullPath(args[0]) + Path.DirectorySeparatorChar);
var childEnvironment = new ProcessStartInfo().Environment;
childEnvironment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false";
var connection = RuntimeConnection.ForStdio();
// This is a replacement environment. Preserve the inherited values the payload needs.
connection.Environment = childEnvironment.Where(entry => entry.Value is not null)
    .ToDictionary(entry => entry.Key, entry => entry.Value!);
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
await using var client = new CopilotClient(new CopilotClientOptions
{
    Mode = CopilotClientMode.CopilotCli,
    Connection = connection,
});
await client.StartAsync(timeout.Token);
Console.WriteLine("OK  Installed payload Copilot SDK StartAsync succeeded.");
