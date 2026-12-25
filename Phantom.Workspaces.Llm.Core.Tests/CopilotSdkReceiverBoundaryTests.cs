using System.Reflection;
using System.Threading.Tasks.Sources;
using Microsoft.Extensions.AI;

namespace Phantom.Workspaces.Llm.Core.Tests;

public sealed partial class CopilotSdkChatClientTests
{
    [Theory]
    [InlineData("synchronous", false)]
    [InlineData("synchronous", true)]
    [InlineData("incomplete", false)]
    [InlineData("incomplete", true)]
    [InlineData("source", false)]
    [InlineData("source", true)]
    public async Task LifecycleReceiverEndBoundary_ValueTaskGuard_DelegatesExactlyOnce(string completion, bool expected)
    {
        await using var client = new CopilotSdkChatClient("gpt-5", "Copilot", null, null);
        using var boundary = new LifecycleReceiverEndBoundary(client, "session", "new-call", null);
        var result = new FunctionResultContent("child", "distinctive result");
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new SingleConsumptionGuardSource();
        var invocations = 0;
        Func<FunctionResultContent, ValueTask<bool>> original = actual =>
        {
            invocations++;
            Assert.Same(result, actual);
            return completion switch
            {
                "synchronous" => new(expected),
                "incomplete" => new(pending.Task),
                _ => source.Value,
            };
        };
        Func<FunctionResultContent, ValueTask<bool>> wrapper = boundary.Wrap(original);
        var observed = wrapper(result).AsTask();
        Assert.Equal(1, invocations);
        if (completion != "synchronous") Assert.False(observed.IsCompleted);
        if (completion == "incomplete") pending.SetResult(expected);
        if (completion == "source") source.Complete(expected);
        Assert.Equal(expected, await observed);
        Assert.Equal(1, invocations);
        Assert.Equal(completion == "source" ? 1 : 0, source.Consumptions);
    }

    [Theory]
    [InlineData("false")]
    [InlineData("fault")]
    [InlineData("cancelled")]
    public async Task LifecycleReceiverEndBoundary_HeldCallback_PreservesFaultAndCancellation(string outcome)
    {
        await using var client = new CopilotSdkChatClient("gpt-5", "Copilot", null, null);
        using var boundary = new LifecycleReceiverEndBoundary(client, "session", "new-call", null);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var failure = new FormatException("exact original guard failure");
        var cancelled = new OperationCanceledException(cancellation.Token);
        var old = new FunctionResultContent("child", "old")
        {
            AdditionalProperties = new()
            {
                [CopilotSdkStreamAdapter.InvocationToolCallIdPropertyName] = "call",
            },
        };
        var current = new FunctionResultContent("child", "new")
        {
            AdditionalProperties = new()
            {
                [CopilotSdkStreamAdapter.InvocationToolCallIdPropertyName] = "new-call",
            },
        };
        var invocations = new List<FunctionResultContent>();
        var source = new SingleConsumptionGuardSource();
        var wrapper = boundary.Wrap(result =>
        {
            invocations.Add(result);
            return ReferenceEquals(result, current) ? new(false) : source.Value;
        });
        var held = wrapper(old).AsTask();
        await boundary.Held.Task;
        Assert.False(held.IsCompleted);
        Assert.Empty(invocations);
        Assert.False(await wrapper(current));
        Assert.Same(current, Assert.Single(invocations));
        boundary.Release.SetResult();
        if (outcome == "fault") source.Fail(failure);
        else if (outcome == "cancelled") source.Fail(cancelled);
        else source.Complete(false);
        if (outcome == "fault")
            Assert.Same(failure, await Assert.ThrowsAsync<FormatException>(() => held));
        else if (outcome == "cancelled")
        {
            var observed = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => held);
            Assert.Same(cancelled, observed);
            Assert.Equal(cancellation.Token, observed.CancellationToken);
        }
        else Assert.False(await held);
        Assert.Collection(invocations, result => Assert.Same(current, result), result => Assert.Same(old, result));
        Assert.Equal(1, source.Consumptions);
    }

    [Fact]
    public async Task LifecycleReceiverEndBoundary_SetupFails_ReleasesOwnedSubscription()
    {
        await using var client = new CopilotSdkChatClient("gpt-5", "Copilot", null, null);
        var subscribers = typeof(CopilotSdkChatClient).GetField(
            "SubAgentReceiverEndProcessed", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var before = subscribers.GetValue(client);
        var failure = new FormatException("exact setup failure");
        LifecycleReceiverEndBoundary? acquired = null;
        Assert.Same(failure, Assert.Throws<FormatException>(() =>
            new LifecycleReceiverEndBoundary(client, "session", "new-call", boundary =>
            {
                acquired = boundary;
                Assert.NotSame(before, subscribers.GetValue(client));
                throw failure;
            })));
        Assert.Same(before, subscribers.GetValue(client));
        Assert.True(acquired!.Release.Task.IsCompletedSuccessfully);
        using (var normal = new LifecycleReceiverEndBoundary(client, "session", "new-call", null))
            Assert.NotSame(before, subscribers.GetValue(client));
        Assert.Same(before, subscribers.GetValue(client));
    }

    private sealed class SingleConsumptionGuardSource : IValueTaskSource<bool>
    {
        private ManualResetValueTaskSourceCore<bool> core = new() { RunContinuationsAsynchronously = true };
        internal int Consumptions { get; private set; }
        internal ValueTask<bool> Value => new(this, this.core.Version);
        internal void Complete(bool value) => this.core.SetResult(value);
        internal void Fail(Exception failure) => this.core.SetException(failure);
        public bool GetResult(short token)
        {
            Assert.Equal(0, this.Consumptions++);
            return this.core.GetResult(token);
        }
        public ValueTaskSourceStatus GetStatus(short token) => this.core.GetStatus(token);
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            this.core.OnCompleted(continuation, state, token, flags);
    }
}
