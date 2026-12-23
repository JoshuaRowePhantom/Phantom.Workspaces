using Phantom.Workspaces.Testing;

namespace Phantom.Workspaces.Llm.Core.Tests;

internal sealed class FileSandbox : IDisposable
{
    private readonly TempDirectory directory = TempDirectory.ForTest("filesystem");
    public string RootPath => this.directory.Path;

    public string WriteFile(string relativePath, string content)
    {
        var fullPath = Path.Combine(this.RootPath, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath) ?? this.RootPath);
        File.WriteAllText(fullPath, content.Replace("\n", Environment.NewLine, StringComparison.Ordinal));
        return fullPath;
    }

    public void Dispose() => this.directory.Dispose();
}
