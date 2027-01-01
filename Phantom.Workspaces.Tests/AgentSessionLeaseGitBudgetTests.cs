using System.Text.Json;
using System.Threading.Channels;
using Phantom.Workspaces.Data;
using Phantom.Workspaces.Data.Offline;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Tests;

public sealed partial class DataAccessAgentSessionRuntimeHostFactoryTests
{
    [Fact]
    public async Task OwnershipLease_DelayedGitAcknowledgement_RenewsAheadOfCompetingPublication()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new RestartTestTimeProvider();
        using var directory = Phantom.Workspaces.Testing.TempDirectory.ForGit("lease-renewal-budget");
        var git = new GitDataAccessLayer(directory.Path, time);
        var session = Entity();
        var values = session.Data!.Value.EnumerateObject()
            .ToDictionary(property => property.Name, property => (object?)property.Value.Clone());
        values["entity-id"] = session.EntityId.ToString();
        values["entity-types"] = new[] { "agent-session" };
        var seed = await git.UpdateAsync(new UpdateRequest
        {
            UpdateMetadata = new() { Comment = new() { Text = "Seed lease budget regression" } },
            Changes =
            [
                new() { EntityId = session.EntityId, EntityChangeMode = EntityChangeMode.Replace,
                    Data = JsonSerializer.SerializeToElement(values) },
                new() { EntityId = new EntityId(Owner), EntityChangeMode = EntityChangeMode.Replace,
                    Data = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
                    {
                        ["entity-id"] = Owner, ["entity-types"] = new[] { "user-computer-profile" },
                        ["user-entity-id"] = "55555555-5555-5555-5555-555555555555",
                    }) },
            ],
        }, ct);
        Assert.All(seed.EntityResults, result => Assert.Equal(UpdateState.Added, result.UpdateState));
        var scheduled = Channel.CreateUnbounded<TimeSpan>();
        time.TimerScheduled = delay =>
        {
            if (delay != TimeSpan.FromSeconds(15))
                scheduled.Writer.TryWrite(delay);
        };
        var consumeAcquisition = 1;
        git.BeforeCommit = () =>
        {
            if (Interlocked.Exchange(ref consumeAcquisition, 0) == 1)
                time.Advance(TimeSpan.FromSeconds(9));
        };
        await using var environment = new RestartEnvironment(timeProvider: time, durableDataAccessLayer: git);
        await using var viewer = await environment.AcquireAsync();
        var runtime = (await environment.Registry.TryGetAsync("session", 3, ct))!;
        await using var remote = await environment.AttachRemoteAsync();
        // The real acquisition's query/CAS/commit consumed nine seconds of authority.
        Assert.Equal(TimeSpan.FromSeconds(1), await scheduled.Reader.ReadAsync(ct));
        var epoch = runtime.Epoch;
        var renewalCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publicationCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publicationWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var renewalWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseRenewal = new ManualResetEventSlim();
        using var releasePublication = new ManualResetEventSlim();
        var publisher = new GitDataAccessLayer(directory.Path, time)
        {
            WaitingForSnapshot = () => publicationWaiting.TrySetResult(),
            BeforeCommit = () =>
            {
                publicationCommit.TrySetResult();
                releasePublication.Wait();
            },
        };
        git.BeforeCommit = () =>
        {
            renewalCommit.TrySetResult();
            releaseRenewal.Wait();
        };
        Task<UpdateResult>? publication = null;
        try
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await renewalCommit.Task.WaitAsync(ct);
            var child = new EntityId(Guid.NewGuid());
            publication = publisher.UpdateAsync(new UpdateRequest
            {
                UpdateMetadata = new() { Comment = new() { Text = "Competing child publication" } },
                Changes = [new() { EntityId = child, EntityChangeMode = EntityChangeMode.Replace,
                    Data = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
                    { ["entity-id"] = child.ToString(), ["display-name"] = "child" }) }],
            }, ct);
            await publicationWaiting.Task.WaitAsync(ct);
            time.Advance(TimeSpan.FromSeconds(4));
            releaseRenewal.Set();
            // Renewal is confirmed at t14 with expiry t40; its next delay is six.
            Assert.Equal(TimeSpan.FromSeconds(6), await scheduled.Reader.ReadAsync(ct));
            await publicationCommit.Task.WaitAsync(ct);
            git.WaitingForSnapshot = () => renewalWaiting.TrySetResult();
            time.Advance(TimeSpan.FromSeconds(6));
            await renewalWaiting.Task.WaitAsync(ct);
            await time.WaitForPendingTimersAsync(TimeSpan.FromSeconds(15), 2);
            time.Advance(TimeSpan.FromSeconds(5));
            // At the OLD t25 fence, the actual child transaction still owns Git's mutex.
            Assert.False(runtime.IsFenced);
            Assert.Equal(epoch, runtime.Epoch);
            var command = Guid.NewGuid();
            var pendingReply = remote.InputQueues.CreateQueueAsync(new()
            {
                CommandId = command, ExpectedRevision = remote.InputQueues.Snapshot.Revision,
                Configuration = new() { Name = "Parent still serves commands",
                    Immediacy = AgentInputQueueImmediacy.Held, Priority = 1 },
            }, ct);
            // Authorization still reads under Git's mutex; do not bypass it just
            // to make the client command finish while publication is held.
            releasePublication.Set();
            var reply = await pendingReply;
            Assert.Equal(command, reply.CommandId);
            Assert.Equal(AgentInputQueueCommandStatus.Applied, reply.Status);
            Assert.Equal(UpdateState.Added, Assert.Single((await publication).EntityResults).UpdateState);
            // The query waited five seconds before its authoritative sample;
            // conservative request accounting reserves that time on the next cycle.
            Assert.Equal(TimeSpan.FromSeconds(5), await scheduled.Reader.ReadAsync(ct));
            Assert.False(runtime.IsFenced);
        }
        finally
        {
            time.TimerScheduled = null;
            releaseRenewal.Set();
            releasePublication.Set();
            git.BeforeCommit = null;
            git.WaitingForSnapshot = null;
            if (publication is not null)
                await publication.WaitAsync(ct);
        }
    }
}
