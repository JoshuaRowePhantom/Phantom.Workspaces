using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Llm.Interfaces;

namespace Phantom.Workspaces.Llm;

// Availability belongs to a delivered presentation occurrence, not its persistence bucket.
// Weak keys let the existing document/model owners release bodies without a history cache.
internal static class AgentLiveToolBody
{
    internal sealed record Body(AgentDisplayToolPayloadReference Reference, AIContent Content, long Version);
    private static readonly ConditionalWeakTable<AIContent, Body> bodies = new();

    internal static Body? Available(AIContent content)
        => content is FunctionCallContent or FunctionResultContent &&
           bodies.TryGetValue(content, out var body) ? body : null;

    internal static AIContent Resolve(AIContent content) => Available(content)?.Content ?? content;

    internal static void Bind(AIContent projection, AgentDisplayToolPayloadReference reference,
        AIContent frozen, long version)
    {
        if (version <= 0 || projection.GetType() != frozen.GetType() ||
            ((projection, frozen) switch
            {
                (FunctionCallContent left, FunctionCallContent right) => left.CallId != right.CallId || left.Name != right.Name,
                (FunctionResultContent left, FunctionResultContent right) => left.CallId != right.CallId,
                _ => true,
            }))
            throw new InvalidDataException("Live body delivery crossed its exact invocation or frozen version.");
        lock (bodies)
        {
            bodies.Remove(projection);
            bodies.Add(projection, new(reference, frozen, version));
        }
    }

    internal static void Transfer(AIContent source, AIContent target,
        AgentDisplayToolPayloadReference? reference = null)
    {
        if (Available(source) is { } body)
            Bind(target, reference ?? body.Reference, body.Content, body.Version);
    }
}
