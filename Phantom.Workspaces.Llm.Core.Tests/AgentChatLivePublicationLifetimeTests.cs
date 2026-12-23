using System.Reflection;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;

namespace Phantom.Workspaces.Llm.Core.Tests;

public sealed class AgentChatLivePublicationLifetimeTests
{
    [Theory]
    [InlineData("terminate")]
    [InlineData("dispose")]
    [InlineData("unregister-then-terminate")]
    public async Task CompletedProvider_HeldLiveCapacity_SettlesOwnedProcessingWithoutExternalReceipt(string shutdown)
    {
        var client = new DeterministicTestChatClient();
        var stream = client.EnqueueStreamingResponse();
        var disposalTime = new FakeTimeProvider();
        var chat = await CreateAsync(client, disposalTime);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IDisposable? capacity = null;
        try
        {
            chat.EnqueueUserMessage("input");
            await stream.WaitForClaimedAsync();
            capacity = chat.History.RegisterProjectionCapacity(() =>
            {
                entered.TrySetResult();
                return held.Task;
            });
            stream.EnqueueUpdate(new ChatResponseUpdate(ChatRole.Assistant, "complete provider payload"));
            stream.Complete();
            await stream.WaitForDisposalAsync();
            await entered.Task;
            var processing = (Task)typeof(AgentChat).GetField(
                "processTask", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(chat)!;
            Assert.False(processing.IsCompleted);
            if (shutdown == "unregister-then-terminate") capacity.Dispose();
            if (shutdown == "dispose")
            {
                var disposing = chat.DisposeAsync().AsTask();
                disposalTime.Advance(AgentChat.DisposeDrainTimeout);
                await disposing;
            }
            else await chat.TerminateAsync();
            Assert.True(processing.IsCompleted);
            Assert.False(held.Task.IsCompleted);
            Assert.Equal(1, stream.DisposalCount);
            Assert.True(chat.IsTerminal);
        }
        finally
        {
            capacity?.Dispose();
            held.TrySetResult();
            await chat.DisposeAsync();
        }
    }

    [Fact]
    public async Task PublicNotes_AdmitBeforeMutation_KeepExactProducerOrderAcrossHeldCapacity()
    {
        await using var chat = await CreateAsync(new DeterministicTestChatClient(), new FakeTimeProvider());
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var capacity = chat.History.RegisterProjectionCapacity(() =>
        {
            if (chat.History.Count == 0) return Task.CompletedTask;
            entered.TrySetResult();
            return held.Task;
        });
        try
        {
            chat.EnqueueSystemNote("system");
            await entered.Task;
            chat.EnqueueHelpNote("help");
            chat.EnqueueTransientDiagnostic("transient");
            var pending = chat.WaitForNotePublicationsAsync();
            Assert.False(pending.IsCompleted);
            Assert.Equal("system", Assert.IsType<TextContent>(Assert.Single(Assert.Single(chat.History).Contents)).Text);
            held.SetResult();
            await pending;
            Assert.Equal(new[] { "system", "help", "transient" },
                chat.History.Select(item => Assert.IsType<TextContent>(Assert.Single(item.Contents)).Text));
            Assert.Equal(new[] { AgentChatHistoryItem.DiagnosticChatRole, AgentChatHistoryItem.HelpChatRole,
                AgentChatHistoryItem.DiagnosticChatRole }, chat.History.Select(item => item.Role));
        }
        finally { held.TrySetResult(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublicNotes_FailedOrCancelledAdmission_IsOwnedWithoutAuthoritativeMutation(bool cancelled)
    {
        var chat = await CreateAsync(new DeterministicTestChatClient(), new FakeTimeProvider());
        var admission = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var capacity = chat.History.RegisterProjectionCapacity(() =>
        {
            entered.TrySetResult();
            return admission.Task;
        });
        var failure = new FormatException("exact capacity failure");
        chat.EnqueueTransientDiagnostic("must not mutate");
        await entered.Task;
        if (cancelled)
        {
            await chat.TerminateAsync();
            await chat.WaitForNotePublicationsAsync();
            Assert.False(admission.Task.IsCompleted);
        }
        else
        {
            admission.SetException(failure);
            Assert.Same(failure, await Assert.ThrowsAsync<FormatException>(chat.WaitForNotePublicationsAsync));
            var cleanup = await Assert.ThrowsAsync<AggregateException>(() => chat.DisposeAsync().AsTask());
            Assert.Contains(failure, cleanup.Flatten().InnerExceptions);
        }
        Assert.Empty(chat.History);
        admission.TrySetResult();
    }

    private static Task<AgentChat> CreateAsync(IChatClient client, TimeProvider disposalTime) =>
        AgentChat.CreateAsync(new InternalCreateAgentChatRequest
        {
            AgentDefinition = AgentDefinitionLoader.LoadAgentFromJson("""
                {"kind":"prompt","name":"echo","model":{"id":"echo","provider":"echo","apiType":"Echo"},"tools":[]}
                """),
            ConfiguredStore = new InMemoryAgentPersistenceStore(),
            ClientOverride = client,
            DisposalTimeProvider = disposalTime,
        });
}
