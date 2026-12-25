using System.Reflection;
using System.Text.Json;
using Avalonia.Headless.XUnit;
using Phantom.Workspaces.Gui.Shared.Controls;
using Xunit;

namespace Phantom.Workspaces.Gui.Shared.Tests;

public sealed class NativeDocumentFailureTests
{
    [AvaloniaFact]
    public async Task DocumentFailure_RetiresStagedInputsAndRetainsTheFirstExceptionIdentity()
    {
        var browser = new ControllableWebViewControl();
        var type = typeof(ControllableWebViewControl);
        var publicationType = type.GetNestedType("NativePublication", BindingFlags.NonPublic)!;
        var active = Activator.CreateInstance(publicationType,
            new object?[] { new[] { JsonSerializer.Serialize(new { generation = "A", id = "active-A" }) }, 1L, 0L, false, "A" })!;
        type.GetField("activePublication", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(browser, active);
        type.GetField("pendingRecords", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(browser, 1);
        type.GetField("pendingBytes", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(browser,
            publicationType.GetProperty("Bytes")!.GetValue(active));
        browser.BeginBatch();
        browser.PostMessageToJavaScript(JsonSerializer.Serialize(new { generation = "A", id = "staged-A" }));
        var first = new InvalidOperationException("first exact owner failure");
        var fail = type.GetMethod("FailPublication", BindingFlags.Instance | BindingFlags.NonPublic)!;
        fail.Invoke(browser, [active, first]);
        var completion = (TaskCompletionSource)publicationType.GetProperty("Completion")!.GetValue(active)!;
        Assert.Same(first, await Assert.ThrowsAsync<InvalidOperationException>(() => completion.Task));
        var staged = browser.EndBatchAsync();
        Assert.True(staged.IsCompleted);
        Assert.Same(first, await Assert.ThrowsAsync<InvalidOperationException>(() => staged));
        fail.Invoke(browser, [active, new InvalidOperationException("late error must not replace first")]);
        Assert.Same(first, Assert.Throws<InvalidOperationException>(() => browser.PostMessageToJavaScript(
            JsonSerializer.Serialize(new { generation = "A", id = "late-A" }))));
        Assert.Equal(0, browser.PendingPublicationRecords);
        Assert.Equal(0, browser.PendingPublicationBytes);
        browser.BeginBatch();
        browser.PostMessageToJavaScript(JsonSerializer.Serialize(new { generation = "B", id = "foreign-B" }));
        var foreign = browser.EndBatchAsync();
        Assert.False(foreign.IsCompleted);
        Assert.Equal(1, browser.PendingPublicationRecords);
        type.GetMethod("RetirePublications", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(browser, null);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => foreign);
    }
}
