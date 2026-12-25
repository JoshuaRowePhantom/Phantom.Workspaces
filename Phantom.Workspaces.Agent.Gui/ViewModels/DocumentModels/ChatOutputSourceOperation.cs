namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

public enum ChatOutputSourceOperationKind { Open, Attribute, Attach, Text, Close }

/// <summary>A lazy canonical tree operation; text borrows immutable source rather than derived HTML.</summary>
public sealed record ChatOutputSourceOperation(ChatOutputSourceOperationKind Kind, string? Name = null, string? Value = null)
{
    public int? Length { get; init; }
}

internal interface IChatOutputSourceSink
{
    void UpdateSource(string path, ChatOutputUpdateLocation location, IEnumerable<ChatOutputSourceOperation> source);
}
