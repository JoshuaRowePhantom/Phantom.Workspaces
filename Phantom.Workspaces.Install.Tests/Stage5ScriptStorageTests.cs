using System.Xml.Linq;

namespace Phantom.Workspaces.Install.Tests;

public sealed class Stage5ScriptStorageTests
{
    [Theory]
    [InlineData("", false)]
    [InlineData("VSTestNoBuild", false)]
    [InlineData("NoBuild", false)]
    [InlineData("", true)]
    public async Task PrerequisiteTarget_ColdHostBuildPrecedesPreparationAndNoBuildNeverBuilds(
        string noBuildProperty, bool originalOrdering)
    {
        await using var fixture = new MxcRepositoryTestSupport.TestDirectory();
        var project = Path.Combine(fixture.Path, "ColdHost.csproj");
        var receipt = Path.Combine(fixture.Path, "host.path");
        var source = XDocument.Parse(MxcRepositoryTestSupport.Read(
            "Phantom.Workspaces.Install.Tests", "Phantom.Workspaces.Install.Tests.csproj"));
        var targets = source.Root!.Elements("Target")
            .Where(target => (string?)target.Attribute("Name") is
                "BuildCopilotWrapperTestHost" or "PrepareCopilotWrapperTestPrerequisite")
            .Select(target => new XElement(target)).ToArray();
        var prepare = targets.Single(target =>
            (string?)target.Attribute("Name") == "PrepareCopilotWrapperTestPrerequisite");
        if (originalOrdering)
            prepare.Attribute("DependsOnTargets")!.Remove();

        // Keep the production target ordering and identity assignment, but replace
        // cache preparation with a receipt written only after the host exists.
        prepare.Attribute("Condition")?.Remove();
        prepare.Elements().Where(element => element.Name != "PropertyGroup").Remove();
        prepare.Add(
            new XElement("Error",
                new XAttribute("Condition", "!Exists('$(TestStorageHostBinaryLocation)')"),
                new XAttribute("Text", "Actual cold host binary is absent.")),
            new XElement("Error",
                new XAttribute("Condition", "'$(TestStorageHostBinaryLocation)' != '$(TargetPath)'"),
                new XAttribute("Text", "Host identity must be the actual target binary.")),
            new XElement("WriteLinesToFile",
                new XAttribute("File", receipt),
                new XAttribute("Lines", "$(TestStorageHostBinaryLocation)")));
        new XDocument(new XElement("Project",
            new XAttribute("Sdk", "Microsoft.NET.Sdk"),
            new XElement("PropertyGroup", new XElement("TargetFramework", "net10.0")),
            targets)).Save(project);

        var arguments = new List<string>
        {
            "msbuild", project, "-restore", "-nologo", "/nodeReuse:false",
            "-p:DesignTimeBuild=false", "-t:PrepareCopilotWrapperTestPrerequisite",
        };
        if (noBuildProperty.Length > 0)
            arguments.Add($"-p:{noBuildProperty}=true");
        var result = await MxcRepositoryTestSupport.InvokeAsync("dotnet", arguments.ToArray());
        var diagnostics = result.StandardOutput + result.StandardError;
        if (noBuildProperty.Length == 0 && !originalOrdering)
        {
            Assert.True(result.ExitCode == 0, diagnostics);
            var binary = File.ReadAllText(receipt).Trim();
            Assert.Equal("ColdHost.dll", Path.GetFileName(binary));
            Assert.True(File.Exists(binary));
        }
        else
        {
            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("Actual cold host binary is absent.", diagnostics);
            Assert.False(File.Exists(receipt));
            Assert.Empty(Directory.GetFiles(fixture.Path, "ColdHost.dll", SearchOption.AllDirectories));
        }
    }
}
