using System.Diagnostics;
using System.IO.Compression;

namespace Phantom.Workspaces.Install.Tests;

/// <summary>
/// Exercises <c>packaging\zip\New-ReleaseZip.ps1</c> to guard against the packaging flatten that
/// dropped <c>runtimes\&lt;rid&gt;\native\copilot.exe</c> to the ZIP root (issue #1377, regression of
/// #1376). The script is invoked over a synthetic publish directory and the produced ZIP is
/// inspected directly, so the structure-preserving behaviour is asserted on the real shipped seam.
/// </summary>
public sealed class MxcRuntimeZipTests
{
    private const string Rid = "win-x64";
    private static readonly string NestedRuntimeEntry = $"runtimes/{Rid}/native/copilot.exe";
    private static readonly string MxcLibraryEntry = $"runtimes/{Rid}/native/mxc_ffi.dll";
    private static readonly string MxcPlmEntry = $"runtimes/{Rid}/native/plm.exe";
    private static readonly string MxcLicenseEntry = $"runtimes/{Rid}/native/MXC-LICENSE.md";

    [Fact]
    public async Task NewReleaseZip_PreservesRuntimesNativeSubpath()
    {
        using var sandbox = new TempDirectory();
        var publishDirectory = SeedPublishDirectory(sandbox.Path);
        var outputDirectory = Path.Combine(sandbox.Path, "packages");

        var zipPath = await InvokePackagingAsync(publishDirectory, outputDirectory);

        using var archive = ZipFile.OpenRead(zipPath);
        var entries = archive.Entries.Select(entry => entry.FullName).ToArray();

        Assert.Contains(NestedRuntimeEntry, entries);
        Assert.DoesNotContain("copilot.exe", entries);
    }

    [Fact]
    public async Task ReleaseZip_Excludes_Pdb_ButKeepsStructure()
    {
        using var sandbox = new TempDirectory();
        var publishDirectory = SeedPublishDirectory(sandbox.Path);
        var outputDirectory = Path.Combine(sandbox.Path, "packages");

        var zipPath = await InvokePackagingAsync(publishDirectory, outputDirectory);

        using var archive = ZipFile.OpenRead(zipPath);
        var entries = archive.Entries.Select(entry => entry.FullName).ToArray();

        Assert.DoesNotContain(entries, entry => entry.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("Phantom.Workspaces.exe", entries);
        Assert.Contains(NestedRuntimeEntry, entries);
        Assert.Contains($"runtimes/{Rid}/native/LICENSE.md", entries);
    }

    [Fact]
    public async Task MxcRuntimeZip_NativeUnit_PreservesRelativePaths()
    {
        using var sandbox = new TempDirectory();
        var publishDirectory = SeedPublishDirectory(sandbox.Path);
        var outputDirectory = Path.Combine(sandbox.Path, "packages");

        var zipPath = await InvokePackagingAsync(publishDirectory, outputDirectory);

        using var archive = ZipFile.OpenRead(zipPath);
        var entries = archive.Entries.Select(entry => entry.FullName).ToArray();
        Assert.Contains(MxcLibraryEntry, entries);
        Assert.Contains(MxcPlmEntry, entries);
        Assert.Contains(MxcLicenseEntry, entries);
        Assert.DoesNotContain("mxc_ffi.dll", entries);
        Assert.DoesNotContain("plm.exe", entries);
    }

    [Fact]
    public async Task MxcRuntimeZip_MissingZip_Fails()
    {
        using var sandbox = new TempDirectory();
        var script = Path.Combine(
            FindRepositoryRoot().FullName, "packaging", "validate", "Assert-MxcRuntimeZip.ps1");
        var startInfo = new ProcessStartInfo("pwsh")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-File");
        startInfo.ArgumentList.Add(script);
        startInfo.ArgumentList.Add("-ZipPath");
        startInfo.ArgumentList.Add(Path.Combine(sandbox.Path, "missing.zip"));
        startInfo.ArgumentList.Add("-RuntimeIdentifier");
        startInfo.ArgumentList.Add(Rid);
        startInfo.ArgumentList.Add("-ManagedOutputPath");
        startInfo.ArgumentList.Add(sandbox.Path);
        var owner = Phantom.Workspaces.Testing.Storage.TestStorageBroker.GetOwnedScope(sandbox.Path);
        owner.ConfigureChildProcess(startInfo);
        using var use = owner.AcquireUse("Missing release archive validator exit and pipe drains");

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start MXC zip validator.");
        var stderrRead = process.StandardError.ReadToEndAsync();
        var stdoutRead = process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        var stderr = await stderrRead;
        await stdoutRead;

        Assert.NotEqual(0, process.ExitCode);
        Assert.Contains("Release zip not found", stderr, StringComparison.Ordinal);
    }

    private static string SeedPublishDirectory(string root)
    {
        var publishDirectory = Path.Combine(root, "publish");
        var nativeDirectory = Path.Combine(publishDirectory, "runtimes", Rid, "native");
        Directory.CreateDirectory(nativeDirectory);

        File.WriteAllText(Path.Combine(publishDirectory, "Phantom.Workspaces.exe"), "exe-bytes");
        File.WriteAllText(Path.Combine(publishDirectory, "Phantom.Workspaces.pdb"), "pdb-bytes");
        File.WriteAllText(Path.Combine(nativeDirectory, "copilot.exe"), "copilot-bytes");
        File.WriteAllText(Path.Combine(nativeDirectory, "LICENSE.md"), "GitHub Copilot CLI License");
        File.WriteAllText(Path.Combine(nativeDirectory, "mxc_ffi.dll"), "mxc-bytes");
        File.WriteAllText(Path.Combine(nativeDirectory, "plm.exe"), "plm-bytes");
        File.WriteAllText(Path.Combine(nativeDirectory, "MXC-LICENSE.md"), "MIT License");
        return publishDirectory;
    }

    private static async Task<string> InvokePackagingAsync(string publishDirectory, string outputDirectory)
    {
        var script = Path.Combine(
            FindRepositoryRoot().FullName, "packaging", "zip", "New-ReleaseZip.ps1");
        Assert.True(File.Exists(script), $"Packaging script not found: {script}");

        var startInfo = new ProcessStartInfo("pwsh")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-File");
        startInfo.ArgumentList.Add(script);
        startInfo.ArgumentList.Add("-PublishDirectory");
        startInfo.ArgumentList.Add(publishDirectory);
        startInfo.ArgumentList.Add("-Version");
        startInfo.ArgumentList.Add("0.0.0");
        startInfo.ArgumentList.Add("-RuntimeIdentifier");
        startInfo.ArgumentList.Add(Rid);
        startInfo.ArgumentList.Add("-OutputDirectory");
        startInfo.ArgumentList.Add(outputDirectory);
        var owner = Phantom.Workspaces.Testing.Storage.TestStorageBroker.GetOwnedScope(publishDirectory);
        owner.ConfigureChildProcess(startInfo);
        using var use = owner.AcquireUse("Release packaging process and stdout/stderr drain");

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start pwsh for New-ReleaseZip.ps1.");
        var stdoutRead = process.StandardOutput.ReadToEndAsync();
        var stderrRead = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var stdout = await stdoutRead;
        var stderr = await stderrRead;

        Assert.True(
            process.ExitCode == 0,
            $"New-ReleaseZip.ps1 failed (exit {process.ExitCode}).\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");

        var zipPath = Path.Combine(outputDirectory, $"Phantom.Workspaces-0.0.0-{Rid}.zip");
        Assert.True(File.Exists(zipPath), $"Expected release zip not produced: {zipPath}");
        return zipPath;
    }

    private static DirectoryInfo FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "Phantom.Workspaces.slnx")))
            {
                return current;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root from test base directory.");
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            this.Path = Phantom.Workspaces.Testing.TempDirectory.ForTest("release-zip").Path;
        }

        public string Path { get; }

        public void Dispose()
        {
            Phantom.Workspaces.Testing.TempDirectory.RequestCleanup(this.Path);
        }
    }
}
