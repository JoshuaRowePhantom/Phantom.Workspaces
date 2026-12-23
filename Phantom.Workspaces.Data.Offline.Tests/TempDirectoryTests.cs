using System;
using System.IO;
using LibGit2Sharp;
using Phantom.Workspaces.Testing;
using Phantom.Workspaces.Testing.Storage;
using System.Runtime.ExceptionServices;

namespace Phantom.Workspaces.Data.Offline.Tests;

public sealed class TempDirectoryTests
{
    [Fact]
    public void TempDirectory_AllocatesThroughExternalBroker()
    {
        using var temp = new TempDirectory("AdapterLayout");
        Assert.Equal(Path.Combine(TestStorageBroker.Shared.BaseDirectory, "AdapterLayout"), temp.Path);
    }

    [Fact]
    public void TempDirectory_DefaultUsesCallingScenarioName()
    {
        using var temp = new TempDirectory();
        Assert.Equal(Path.Combine(TestStorageBroker.Shared.BaseDirectory,
            TestStorageBroker.ScenarioDirectoryName(nameof(TempDirectory_DefaultUsesCallingScenarioName))), temp.Path);
    }

    [Fact]
    public void TempDirectory_HeldFileFailure_DoesNotRetryDeletion()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TempDirectory("AdapterHeldFile");
        temp.Complete();
        var path = Path.Combine(temp.Path, "held.txt");
        File.WriteAllText(path, "held");
        var failures = 0;
        var thread = Environment.CurrentManagedThreadId;
        void Observe(object? sender, FirstChanceExceptionEventArgs args)
        {
            if (Environment.CurrentManagedThreadId == thread &&
                args.Exception is IOException error && error.HResult == unchecked((int)0x80070020))
                failures++;
        }
        using (var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            AppDomain.CurrentDomain.FirstChanceException += Observe;
            try
            {
                var error = Assert.Throws<IOException>(() => temp.Dispose());
                Assert.Equal(unchecked((int)0x80070020), error.HResult);
                Assert.Equal(1, failures);
                Assert.True(File.Exists(path));
            }
            finally { AppDomain.CurrentDomain.FirstChanceException -= Observe; }
        }
    }

    [Fact]
    public void TempDirectory_WhenDisposed_DeletesDirectoryFromDisk()
    {
        string path;
        using (var temp = new TempDirectory("AdapterDispose"))
        {
            path = temp.Path;
            Assert.True(Directory.Exists(path));
            temp.Complete();
        }

        Assert.False(Directory.Exists(path));
    }

    [Fact]
    public void TempDirectory_WhenContainsReadOnlyFiles_DisposeStillDeletes()
    {
        string path;
        using (var temp = TempDirectory.ForGit("AdapterReadOnly"))
        {
            path = temp.Path;
            var filePath = Path.Combine(path, "readonly.bin");
            File.WriteAllText(filePath, "content");
            File.SetAttributes(filePath, FileAttributes.ReadOnly);

            var nestedDir = Path.Combine(path, "nested");
            Directory.CreateDirectory(nestedDir);
            var nestedFilePath = Path.Combine(nestedDir, "also-readonly.bin");
            File.WriteAllText(nestedFilePath, "content");
            File.SetAttributes(nestedFilePath, FileAttributes.ReadOnly);
            temp.Complete();
        }

        Assert.False(Directory.Exists(path));
    }

    [Fact]
    public void TempDirectory_WhenContainsInitializedGitRepo_DisposeStillDeletes()
    {
        string path;
        using (var temp = TempDirectory.ForGit("AdapterGitRepo"))
        {
            path = temp.Path;
            Repository.Init(path);
            Assert.True(Directory.Exists(Path.Combine(path, ".git")));
            temp.Complete();
        }

        Assert.False(Directory.Exists(path));
    }

    [Fact]
    public void TempDirectory_WhenTestBodyThrows_PreservesUntilNextExecution()
    {
        string capturedPath = string.Empty;

        Action act = () => TempDirectory.Run("AdapterBodyError", temp =>
        {
            capturedPath = temp.Path;
            File.WriteAllText(Path.Combine(capturedPath, "some-file.txt"), "content");
            throw new InvalidOperationException("simulated test failure");
        });

        Assert.Throws<InvalidOperationException>(act);

        Assert.False(string.IsNullOrEmpty(capturedPath));
        Assert.True(File.Exists(Path.Combine(capturedPath, "some-file.txt")));
        TempDirectory.Run("AdapterBodyError", fresh => Assert.Empty(Directory.EnumerateFileSystemEntries(fresh.Path)));
        Assert.False(Directory.Exists(capturedPath));
    }

    [Fact]
    public void ForceDelete_WhenPathDoesNotExist_DoesNotThrow()
    {
        using var owner = new TempDirectory("MissingChild");
        var missingPath = Path.Combine(owner.Path, "missing");
        Assert.False(Directory.Exists(missingPath));

        TempDirectory.ForceDelete(missingPath);

        Assert.False(Directory.Exists(missingPath));
    }

    [Fact]
    public void ForceDelete_WhenFileIsReadOnly_ClearsAttributeAndDeletes()
    {
        using var owner = TempDirectory.ForGit("ReadOnlyChild");
        var root = Path.Combine(owner.Path, "owned-child");
        Directory.CreateDirectory(root);
        var filePath = Path.Combine(root, "readonly.txt");
        File.WriteAllText(filePath, "content");
        File.SetAttributes(filePath, FileAttributes.ReadOnly);

        TempDirectory.ForceDelete(root);

        Assert.False(Directory.Exists(root));
        Assert.False(File.Exists(filePath));
    }
}
