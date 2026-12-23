namespace Phantom.Workspaces.Agent.Gui.Tests;

public sealed class MainWindowAxamlSourceTraversalTests
{
    [Fact]
    public void ThemeScan_VisitsProductionSourcesButNeverGeneratedOrTestTrees()
    {
        using var directory = Phantom.Workspaces.Testing.TempDirectory.ForTest("axaml");
        var temporary = new DirectoryInfo(directory.Path);
        try
        {
            var expected = Write("Phantom.Workspaces.Agent.Gui", "Controls", "source.axaml");
            var shared = Write("Phantom.Workspaces.Gui.Shared", "Themes", "shared.axaml");
            Write("TestResults", "split-fixture", "fixture.axaml");
            Write("Phantom.Workspaces.Agent.Gui.Tests", "fixtures", "test.axaml");
            Write("Phantom.Workspaces.Agent.Gui", "TestResults", "nested.axaml");
            Write("Phantom.Workspaces.Agent.Gui", "bin", "copied.axaml");
            Write("Phantom.Workspaces.Gui.Shared", "obj", "generated.axaml");
            Write("Phantom.Workspaces.Agent.Gui", "node_modules", "dependency.axaml");

            var files = MainWindowAxamlTests.EnumerateProductionAxamlFiles(temporary).ToArray();

            Assert.Equal(new[] { expected, shared }.Order(), files.Order());
        }
        finally { directory.Dispose(); }

        string Write(string project, string directory, string name)
        {
            var folder = Path.Combine(temporary.FullName, project, directory);
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, name);
            File.WriteAllText(path, "<Control/>");
            return path;
        }
    }
}
