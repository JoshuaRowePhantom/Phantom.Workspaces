namespace Phantom.Workspaces.Llm.Remote;

internal sealed class CanonicalRecoveryInterruptedException(Exception inner)
    : IOException("The attachment-bound canonical recovery was interrupted.", inner);
