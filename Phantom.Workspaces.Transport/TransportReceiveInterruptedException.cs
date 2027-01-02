namespace Phantom.Workspaces.Transport;

public sealed class TransportReceiveInterruptedException : TransportException
{
    public TransportReceiveInterruptedException(OperationCanceledException error)
        : base("The physical transport receive was interrupted.", error) { }

    public TransportReceiveInterruptedException(EndOfStreamException error)
        : base("The physical transport receive ended.", error) { }

    public TransportReceiveInterruptedException(ObjectDisposedException error)
        : base("The ended physical transport receive was disposed.", error) { }
}
