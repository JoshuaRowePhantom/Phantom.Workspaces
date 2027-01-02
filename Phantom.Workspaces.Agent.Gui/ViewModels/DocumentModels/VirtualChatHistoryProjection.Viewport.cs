using System.Text.Json;

namespace Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;

internal sealed partial class VirtualChatHistoryProjection
{
    private readonly Dictionary<long, Entry> viewportPins = [];
    private long viewportRequest;
    private long lastViewportRequest;
    private long rejectedViewportRequest;
    private string viewportCatalogue = Guid.NewGuid().ToString("N");
    private string publishedViewportCatalogue = "";
    internal string ViewportCatalogue => Volatile.Read(ref this.publishedViewportCatalogue);
    private Entry? viewportOriginAnchor;
    private int viewportAnchorCoordinate;
    private int viewportOrdinalOrigin;

    private void UpdateViewportOrigin()
    {
        var anchor = this.viewportOriginAnchor;
        this.viewportOrdinalOrigin = anchor is not null &&
            this.entries.TryGet(anchor.Position, out var current) && ReferenceEquals(current, anchor) &&
            this.visiblePositions.BinarySearch(anchor.Position) is var rank && rank >= 0
                ? rank - this.viewportAnchorCoordinate : this.visiblePositions.Count;
        this.viewportOriginAnchor = this.visiblePositions.Count == 0 ? null :
            this.entries[this.visiblePositions[^1]];
        this.viewportAnchorCoordinate = this.visiblePositions.Count - 1 - this.viewportOrdinalOrigin;
    }

    internal Task<int> ViewportAsync(int ordinal, long request, string[] retained, string catalogue)
    {
        if (ordinal < 0 || request <= 0 || retained.Length > 3 || retained.Any(string.IsNullOrWhiteSpace) ||
            string.IsNullOrWhiteSpace(catalogue))
            throw new ArgumentOutOfRangeException(nameof(ordinal), "A viewport requires a valid rank, request and bounded retained owners.");
        return this.Queue(new(ordinal, null, 0, NewResult(), Viewport: true,
            ViewportRequest: request, Retained: [.. retained], ViewportCatalogue: catalogue));
    }

    private Entry? ResolveViewportEntry(Request request)
        => request.ViewportCatalogue == this.viewportCatalogue && this.visiblePositions.Count != 0
            ? this.entries[this.visiblePositions[Math.Clamp(request.Index!.Value, 0, this.visiblePositions.Count - 1)]]
            : null;

    private int ApplyViewportRequest(Request request)
    {
        this.viewportRequest = request.ViewportRequest;
        this.lastViewportRequest = request.ViewportRequest;
        this.rejectedViewportRequest = 0;
        var target = request.ViewportEntry;
        var ordinal = target is null ? -1 : this.visiblePositions.BinarySearch(target.Position);
        if (target is null || !this.entries.TryGet(target.Position, out var currentTarget) ||
            !ReferenceEquals(target, currentTarget) || !target.Visible || ordinal < 0)
        {
            this.rejectedViewportRequest = request.ViewportRequest;
            return -1;
        }
        this.viewportPins.Clear();
        foreach (var address in request.Retained ?? [])
        {
            var retained = this.window.Values.FirstOrDefault(model => model.Slot.Model.OwnsElement(address));
            if (retained is not null && this.entries.TryGet(retained.Entry.Position, out var current) &&
                ReferenceEquals(current, retained.Entry) && current.Visible)
                this.viewportPins.TryAdd(current.Identity, current);
        }
        var size = ChatOutputHtmlModel.HistoryChunkSize - this.viewportPins.Count;
        var start = Math.Clamp(ordinal - size / 2, 0,
            Math.Max(0, this.visiblePositions.Count - size));
        this.requestedIndex = start == Math.Max(0, this.visiblePositions.Count - size)
            ? -1 : this.visiblePositions[start];
        this.focusIndex = -1;
        return target.Position;
    }

    private IEnumerable<int> ViewportPositions(int start, int end)
        => Enumerable.Range(start, end - start).Select(index => this.visiblePositions[index])
            .Concat(this.viewportPins.Values.Where(entry => entry.Visible &&
                this.entries.TryGet(entry.Position, out var current) && ReferenceEquals(current, entry))
                .Select(entry => entry.Position)).Distinct().Order();

    private string ViewportMetadata(Entry entry, int start, int end, bool groupAuthority = true)
    {
        var ordinal = this.visiblePositions.BinarySearch(entry.Position);
        var first = ordinal;
        var last = ordinal + 1;
        if (groupAuthority && entry.Group is { } group)
        {
            first = this.visiblePositions.BinarySearch(group.Earliest.Position);
            last = first + (this.sourceMode ? group.SourceMemberCount : group.EntryCount);
        }
        var pinned = ordinal < start || ordinal >= end ? 1 : 0;
        return JsonSerializer.Serialize(first == ordinal && last == ordinal + 1
            ? pinned == 0 ? new[] { entry.Position, ordinal - this.viewportOrdinalOrigin }
                : [entry.Position, ordinal - this.viewportOrdinalOrigin, pinned]
            : [entry.Position, ordinal - this.viewportOrdinalOrigin,
                first - this.viewportOrdinalOrigin, last - this.viewportOrdinalOrigin, pinned]);
    }
}
