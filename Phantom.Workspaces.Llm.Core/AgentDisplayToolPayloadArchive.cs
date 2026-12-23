using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using System.Globalization;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Llm;

// Process-private immutable bodies; this is not an ordinary-history order or a durable store.
internal sealed class AgentDisplayToolPayloadArchive : IAsyncDisposable
{
    internal readonly record struct Identity(
        Guid OwnerId, MessageOccurrence Message, ContentOccurrence Content, long Revision, long CaptureVersion = 0);

    internal sealed class Entry(
        Identity identity, int contentIndex, AIContent content, IDisposable ownership)
    {
        internal readonly Identity Identity = identity;
        internal readonly int ContentIndex = contentIndex;
        internal readonly AIContent Content = content;
        internal readonly IDisposable Ownership = ownership;
        internal readonly Dictionary<(string Scope, int ContentIndex), Binding> Bindings = [];
        internal int Publications;
        internal int Readers;
    }

    internal sealed class Binding(string scope, AgentDisplayToolPayloadReference reference, IDisposable ownership)
    {
        internal readonly string Scope = scope;
        internal readonly AgentDisplayToolPayloadReference Reference = reference;
        internal readonly IDisposable Ownership = ownership;
        internal int Publications;
    }

    private const string ReferencePrefix = "private-tool:";
    private readonly string referenceNamespace = ReferencePrefix + Guid.NewGuid().ToString("N") + ":";
    private readonly byte[] referenceKey = RandomNumberGenerator.GetBytes(32);
    private readonly object gate = new();
    private readonly Dictionary<Identity, Entry> entries = [];
    private readonly Dictionary<AgentDisplayToolPayloadReference, (Entry Entry, Binding Binding)> references = [];
    private readonly ProjectionOwnershipAccounting ownership = new();
    private readonly ProjectionOwnershipAccounting leaseOwnership = new();
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool retired;
    private long captures;

    internal ProjectionOwnershipSnapshot Ownership => this.ownership.Snapshot;
    internal ProjectionOwnershipSnapshot LeaseOwnership => this.leaseOwnership.Snapshot;
    internal long Captures { get { lock (this.gate) return this.captures; } }

    internal static bool IsPrivateReference(AgentDisplayToolPayloadReference reference)
        => reference.Occurrence.StartsWith(ReferencePrefix, StringComparison.Ordinal);

    internal Lease Retain(Identity identity, int contentIndex, AIContent content, string scope)
        => this.Retain(identity, contentIndex, content, scope, captured: null);

    internal Lease RetainCaptured(
        Identity identity, int contentIndex, AIContent content, string scope)
        => this.Retain(identity, contentIndex, content, scope,
            AgentChatPayloadCapture.RequireCapturedToolPayload(content));

    private Lease Retain(Identity identity, int contentIndex, AIContent content, string scope,
        AgentChatPayloadCapture.CapturedToolPayload? captured)
    {
        ArgumentException.ThrowIfNullOrEmpty(scope);
        if (identity.OwnerId == Guid.Empty || identity.Message.Value <= 0 || identity.Content.Value <= 0 ||
            identity.Revision < 0)
            throw new ArgumentException("A private tool body requires its admitted owner and versioned content identity.", nameof(identity));
        ArgumentOutOfRangeException.ThrowIfNegative(contentIndex);
        if (content is not (FunctionCallContent or FunctionResultContent))
            throw new ArgumentException("Only a tool argument or result body can be retained.", nameof(content));
        lock (this.gate)
        {
            ObjectDisposedException.ThrowIf(this.retired, this);
            if (this.entries.TryGetValue(identity, out var entry))
            {
                if (captured is null && entry.ContentIndex != contentIndex)
                    throw new InvalidDataException("A private tool revision changed its admitted content position.");
            }
            else
            {
                var owned = captured is null ? AgentChatPayloadCapture.Capture(content)
                    : (Value: captured.Value, Bytes: captured.ByteEstimate);
                entry = new Entry(identity, contentIndex, owned.Value, this.ownership.Rent(1, owned.Bytes));
                this.entries.Add(identity, entry);
                if (captured is null) this.captures++;
            }
            var bindingKey = (scope, contentIndex);
            if (!entry.Bindings.TryGetValue(bindingKey, out var binding))
            {
                var nonce = Guid.NewGuid().ToString("N");
                var signature = this.SignReference(nonce, scope, contentIndex, identity.Revision);
                var reference = new AgentDisplayToolPayloadReference
                {
                    Occurrence = this.referenceNamespace + nonce + ":" + Convert.ToHexString(signature),
                    Revision = identity.Revision,
                    ContentIndex = contentIndex,
                    OriginId = scope,
                };
                var bytes = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(reference)) + Encoding.UTF8.GetByteCount(scope);
                binding = new Binding(scope, reference, this.leaseOwnership.Rent(1, bytes));
                entry.Bindings.Add(bindingKey, binding);
                this.references.Add(reference, (entry, binding));
            }

            entry.Publications++;
            binding.Publications++;
            return new(this, entry, binding, this.leaseOwnership.Rent(1, 0));
        }
    }

    private byte[] SignReference(string nonce, string scope, int contentIndex, long revision)
    {
        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(nonce);
            writer.Write(scope);
            writer.Write(contentIndex);
            writer.Write(revision);
        }
        return HMACSHA256.HashData(this.referenceKey, buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length)));
    }

    internal bool AuthenticatesReference(AgentDisplayToolPayloadReference reference, string scope)
    {
        // Exact issued references remain provable after body reclamation, without tombstones.
        if (reference.OriginId != scope || reference.Occurrence is not { } occurrence ||
            occurrence.Length != this.referenceNamespace.Length + 32 + 1 + 64 ||
            !occurrence.StartsWith(this.referenceNamespace, StringComparison.Ordinal))
            return false;
        var nonce = occurrence.Substring(this.referenceNamespace.Length, 32);
        if (!Guid.TryParseExact(nonce, "N", out _) || occurrence[this.referenceNamespace.Length + 32] != ':')
            return false;
        Span<byte> signature = stackalloc byte[32];
        var encoded = occurrence.AsSpan(this.referenceNamespace.Length + 33);
        for (var index = 0; index < signature.Length; index++)
            if (!byte.TryParse(encoded.Slice(index * 2, 2), NumberStyles.HexNumber,
                CultureInfo.InvariantCulture, out signature[index])) return false;
        return CryptographicOperations.FixedTimeEquals(signature,
            this.SignReference(nonce, scope, reference.ContentIndex, reference.Revision));
    }

    internal ReadLease AcquireRead(AgentDisplayToolPayloadReference reference, string scope)
    {
        lock (this.gate)
        {
            ObjectDisposedException.ThrowIf(this.retired, this);
            if (!this.references.TryGetValue(reference, out var retained) ||
                !string.Equals(retained.Binding.Scope, scope, StringComparison.Ordinal))
                throw new KeyNotFoundException("The private tool body is not retained by an admitted owner.");
            retained.Entry.Readers++;
            return new(this, retained.Entry, this.leaseOwnership.Rent(1, 0));
        }
    }

    private void Release(Entry entry, Binding? binding, IDisposable lease)
    {
        lock (this.gate)
        {
            if (binding is null) entry.Readers--;
            else
            {
                entry.Publications--;
                if (--binding.Publications == 0)
                {
                    entry.Bindings.Remove((binding.Scope, binding.Reference.ContentIndex));
                    this.references.Remove(binding.Reference);
                    binding.Ownership.Dispose();
                }
            }
            lease.Dispose();
            if (entry.Readers != 0 || entry.Publications != 0) return;
            this.entries.Remove(entry.Identity);
            entry.Ownership.Dispose();
            if (this.retired && this.entries.Count == 0) this.drained.TrySetResult();
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (this.gate)
        {
            this.retired = true;
            if (this.entries.Count == 0) this.drained.TrySetResult();
            return new(this.drained.Task);
        }
    }

    internal sealed class Lease(
        AgentDisplayToolPayloadArchive owner, Entry entry, Binding binding, IDisposable ownership) : IDisposable
    {
        private readonly object gate = new();
        private Entry? retained = entry;
        internal AgentDisplayToolPayloadReference Reference { get; } = binding.Reference;

        internal AIContent CreateProjection(bool live = false)
        {
            lock (this.gate)
            {
                ObjectDisposedException.ThrowIf(this.retained is null, this);
                var content = this.retained.Content;
                AIContent projected = content switch
                {
                    FunctionCallContent call => new FunctionCallContent(call.CallId, call.Name, null)
                    {
                        InformationalOnly = call.InformationalOnly,
                    },
                    FunctionResultContent result => new FunctionResultContent(result.CallId, null),
                    _ => throw new InvalidDataException("The retained private body is not a tool payload."),
                };
                projected.AdditionalProperties = AgentChatPayloadCapture.Capture(content.AdditionalProperties).Value;
                projected.Annotations = AgentChatPayloadCapture.Capture(content.Annotations).Value;
                AgentDisplayHistorySerialization.MarkLazyPayload(projected, this.Reference);
                if (live)
                    AgentLiveToolBody.Bind(projected, this.Reference, content, this.retained.Identity.CaptureVersion);
                return projected;
            }
        }

        public void Dispose()
        {
            lock (this.gate)
            {
                if (this.retained is not { } retained) return;
                this.retained = null;
                owner.Release(retained, binding, ownership);
            }
        }
    }

    internal sealed class ReadLease(
        AgentDisplayToolPayloadArchive owner, Entry entry, IDisposable ownership) : IDisposable
    {
        private readonly object gate = new();
        private Entry? retained = entry;

        internal AIContent Capture(CancellationToken cancellationToken = default)
        {
            lock (this.gate)
            {
                ObjectDisposedException.ThrowIf(this.retained is null, this);
                cancellationToken.ThrowIfCancellationRequested();
                // Demand copying holds only this read's lease, never the archive's admission gate.
                var captured = AgentChatPayloadCapture.Capture(this.retained.Content).Value;
                cancellationToken.ThrowIfCancellationRequested();
                return captured;
            }
        }

        public void Dispose()
        {
            lock (this.gate)
            {
                if (this.retained is not { } retained) return;
                this.retained = null;
                owner.Release(retained, binding: null, ownership);
            }
        }
    }
}
