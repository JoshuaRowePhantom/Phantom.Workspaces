using System.Runtime.ExceptionServices;
using System.Threading.Channels;

namespace Phantom.Workspaces.ProcessAcceptance;

public sealed class SplitRoleCommands
{
    private readonly Channel<string> commands = Channel.CreateBounded<string>(8);
    private readonly CancellationTokenSource cancellation;
    private bool stopRequested;

    private SplitRoleCommands(CancellationTokenSource cancellation)
        => this.cancellation = cancellation;

    public async Task<string?> ReadLineAsync(CancellationToken cancellationToken)
        => await this.commands.Reader.ReadAsync(cancellationToken);

    internal void CancelOperation() => this.cancellation.Cancel();

    public static async Task RunAsync(
        TextReader input, Action<string> output,
        Func<SplitRoleCommands, CancellationToken, Task> operation,
        CancellationToken cancellationToken = default)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var owner = new SplitRoleCommands(cancellation);
        // Console's synchronized reader need not support cancelling an admitted native read.
        // The parent sends STOP on normal exit and also closes its pipe during failed cleanup.
        var reader = Task.Run(() => owner.ReadCommandsAsync(input, output));
        Exception? failure = null;
        try
        {
            await operation(owner, cancellation.Token);
        }
        catch (OperationCanceledException error) when (Volatile.Read(ref owner.stopRequested)
            && error.CancellationToken == cancellation.Token && cancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            failure = error;
            // Let the parent leave a pending protocol wait and enter its owned STOP cleanup.
            try { output("FAIL role-operation " + error.GetType().Name); }
            catch (Exception notificationFailure)
            {
                failure = new AggregateException("Role failure notification failed.", error, notificationFailure);
            }
        }
        try { await reader; }
        catch (Exception error)
        {
            failure = failure is null ? error
                : new AggregateException("Role operation and command reader failed.", failure, error);
        }
        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private async Task ReadCommandsAsync(TextReader input, Action<string> output)
    {
        Exception? failure = null;
        try
        {
            while (true)
            {
                var command = await input.ReadLineAsync();
                if (command is null)
                    throw new EndOfStreamException("Role command stream ended before STOP.");
                if (command == "STOP")
                {
                    Volatile.Write(ref this.stopRequested, !this.cancellation.IsCancellationRequested);
                    output("STOP accepted");
                    this.cancellation.Cancel();
                    return;
                }
                if (!this.commands.Writer.TryWrite(command))
                    throw new InvalidDataException("Role command admission capacity was exceeded.");
            }
        }
        catch (Exception error)
        {
            failure = error;
            this.cancellation.Cancel();
            throw;
        }
        finally
        {
            this.commands.Writer.TryComplete(failure);
        }
    }
}
