using System.Threading.Channels;
using Phantom.Workspaces.ProcessAcceptance;

namespace Phantom.Workspaces.Tests;

public sealed class SplitRoleCommandTests
{
    [Fact]
    public async Task StopCancelsActiveOperationAndJoinsItsCleanupWithoutAnotherCommandRead()
    {
        var input = new CommandReader();
        var active = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new List<string>();
        var role = SplitRoleCommands.RunAsync(input, output.Add, async (commands, token) =>
        {
            Assert.Equal("RUN", await commands.ReadLineAsync(token));
            active.SetResult();
            try { await new TaskCompletionSource().Task.WaitAsync(token); }
            finally
            {
                cleanupEntered.SetResult();
                await cleanupRelease.Task;
            }
        }, TestContext.Current.CancellationToken);
        input.Send("RUN");
        await active.Task.WaitAsync(TestContext.Current.CancellationToken);
        input.Send("STOP");
        await cleanupEntered.Task.WaitAsync(TestContext.Current.CancellationToken);
        Assert.False(role.IsCompleted);
        cleanupRelease.SetResult();
        await role.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(["STOP accepted"], output);
        Assert.Equal(2, input.Reads);
    }

    [Fact]
    public async Task NormalCompletionWaitsForStopAndDoesNotLeaveAReaderBehind()
    {
        var input = new CommandReader();
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var role = SplitRoleCommands.RunAsync(input, _ => { }, (_, _) =>
        {
            completed.SetResult();
            return Task.CompletedTask;
        }, TestContext.Current.CancellationToken);
        await completed.Task;
        Assert.False(role.IsCompleted);
        input.Send("STOP");
        await role.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, input.Reads);
    }

    [Fact]
    public async Task OperationFailureNotifiesParentAndSurvivesStopAndReaderJoin()
    {
        var input = new CommandReader();
        var failure = new IOException("owned operation");
        var reported = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var role = SplitRoleCommands.RunAsync(input, line => reported.TrySetResult(line),
            (_, _) => Task.FromException(failure), TestContext.Current.CancellationToken);
        Assert.Equal("FAIL role-operation IOException",
            await reported.Task.WaitAsync(TestContext.Current.CancellationToken));
        Assert.False(role.IsCompleted);
        input.Send("STOP");
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => role));
    }

    [Fact]
    public async Task EndOfInputCancelsOperationButCannotBecomeSuccessfulStop()
    {
        var input = new CommandReader();
        var active = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var role = SplitRoleCommands.RunAsync(input, _ => { }, async (_, token) =>
        {
            active.SetResult();
            await new TaskCompletionSource().Task.WaitAsync(token);
        }, TestContext.Current.CancellationToken);
        await active.Task;
        input.Send(null);
        var failure = await Assert.ThrowsAsync<AggregateException>(() => role);
        Assert.Contains(failure.InnerExceptions, error => error is OperationCanceledException);
        Assert.Contains(failure.InnerExceptions, error => error is EndOfStreamException);
    }

    [Fact]
    public async Task CleanupFailureAfterStopIsNotSuppressedAsExpectedCancellation()
    {
        var input = new CommandReader();
        var active = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new IOException("owned cleanup");
        var role = SplitRoleCommands.RunAsync(input, _ => { }, async (_, token) =>
        {
            active.SetResult();
            try { await new TaskCompletionSource().Task.WaitAsync(token); }
            finally { throw failure; }
        }, TestContext.Current.CancellationToken);
        await active.Task;
        input.Send("STOP");
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => role));
    }

    [Fact]
    public async Task StopDoesNotSuppressAnUnrelatedCancellationFailure()
    {
        var input = new CommandReader();
        using var unrelated = new CancellationTokenSource();
        unrelated.Cancel();
        var failure = new OperationCanceledException(unrelated.Token);
        var active = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var role = SplitRoleCommands.RunAsync(input, _ => { }, async (_, token) =>
        {
            active.SetResult();
            try { await new TaskCompletionSource().Task.WaitAsync(token); }
            finally { throw failure; }
        }, TestContext.Current.CancellationToken);
        await active.Task;
        input.Send("STOP");
        Assert.Same(failure, await Assert.ThrowsAsync<OperationCanceledException>(() => role));
    }

    [Fact]
    public async Task OrdinaryCommandsKeepTheirOrderBeforeTheStopHandshake()
    {
        var input = new CommandReader();
        var consumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var values = new List<string?>();
        var role = SplitRoleCommands.RunAsync(input, _ => { }, async (commands, token) =>
        {
            values.Add(await commands.ReadLineAsync(token));
            values.Add(await commands.ReadLineAsync(token));
            consumed.SetResult();
        }, TestContext.Current.CancellationToken);
        input.Send("RUN");
        input.Send("CANCEL");
        await consumed.Task.WaitAsync(TestContext.Current.CancellationToken);
        input.Send("STOP");
        await role.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(["RUN", "CANCEL"], values);
    }

    [Fact]
    public async Task ExcessCommandAdmissionCancelsTheOperationAndPreservesTheReaderFailure()
    {
        var input = new CommandReader();
        var active = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var role = SplitRoleCommands.RunAsync(input, _ => { }, async (_, token) =>
        {
            active.SetResult();
            await new TaskCompletionSource().Task.WaitAsync(token);
        }, TestContext.Current.CancellationToken);
        await active.Task;
        for (var index = 0; index < 9; index++)
            input.Send("RUN");
        var failure = await Assert.ThrowsAsync<AggregateException>(() => role);
        Assert.Contains(failure.InnerExceptions, error => error is OperationCanceledException);
        Assert.Contains(failure.InnerExceptions, error => error is InvalidDataException);
    }

    [Fact]
    public async Task StopAfterExternalCancellationCannotTurnTheFailureIntoSuccess()
    {
        var input = new CommandReader();
        using var external = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var active = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var role = SplitRoleCommands.RunAsync(input, line =>
        {
            if (line == "STOP accepted") stopped.TrySetResult();
        }, async (_, token) =>
        {
            active.SetResult();
            try { await new TaskCompletionSource().Task.WaitAsync(token); }
            catch (OperationCanceledException)
            {
                cancelled.SetResult();
                await release.Task;
                throw;
            }
        }, external.Token);
        await active.Task;
        external.Cancel();
        await cancelled.Task.WaitAsync(TestContext.Current.CancellationToken);
        input.Send("STOP");
        await stopped.Task.WaitAsync(TestContext.Current.CancellationToken);
        release.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => role);
    }

    private sealed class CommandReader : TextReader
    {
        private readonly Channel<string?> lines = Channel.CreateUnbounded<string?>();
        internal int Reads;
        internal void Send(string? line) => Assert.True(this.lines.Writer.TryWrite(line));
        public override Task<string?> ReadLineAsync()
        {
            Interlocked.Increment(ref this.Reads);
            return this.lines.Reader.ReadAsync().AsTask();
        }
    }
}
