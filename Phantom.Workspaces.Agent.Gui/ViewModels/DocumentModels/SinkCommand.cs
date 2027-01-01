namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

/// <summary>
/// Captures a single <see cref="IChatOutputHtmlSink"/> call for deferred replay.
/// Typed retained operations take precedence over ordinary update/remove fields.
/// </summary>
internal readonly record struct SinkCommand(
    string Path,
    ChatOutputUpdateLocation? Location,
    string? Content,
    ChatOutputToolContentPatch? ToolPatch = null,
    ChatOutputContentMove? Move = null,
    ChatOutputActivityPatch? Activity = null)
{
    internal long EstimatedBytes => this.Activity?.EstimatedBytes ?? this.ToolPatch?.EstimatedBytes ?? this.Move?.EstimatedBytes ??
        ((long)this.Path.Length + (this.Content?.Length ?? 0)) * 6L;

    internal Action Prepare(IChatOutputHtmlSink sink)
        => this.Activity is { } activity ? sink.PrepareActivity(activity)
            : this.ToolPatch is { } patch ? sink.PreparePatchToolContent(patch)
            : this.Move is { } move ? sink.PrepareMoveContent(move)
            : this.Location is { } location ? sink.PrepareUpdateContent(this.Path, location, this.Content!)
            : sink.PrepareRemoveContent(this.Path);

    internal IEnumerable<ChatOutputPreparedMutation> PrepareParts(IChatOutputHtmlSink sink)
        => this.Activity is { } activity ? sink.PrepareActivityParts(activity)
            : this.ToolPatch is { } patch ? sink.PreparePatchParts(patch)
            : this.Move is null && this.Location is { } location
            ? sink.PrepareUpdateParts(this.Path, location, this.Content!)
            : [new(this.Prepare(sink), this.EstimatedBytes)];
}
