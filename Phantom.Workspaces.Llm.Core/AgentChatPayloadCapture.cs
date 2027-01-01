using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;

namespace Phantom.Workspaces.Llm;

/// <summary>Copies changed payload storage without invoking JSON converters or property getters.</summary>
internal static class AgentChatPayloadCapture
{
    private static readonly MethodInfo CloneObject = typeof(object).GetMethod(
        "MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly ConcurrentDictionary<Type, FieldInfo[]> Fields = new();
    private static readonly ConditionalWeakTable<AIContent, CapturedToolPayload> ToolPayloads = new();
    private static readonly ConditionalWeakTable<AIContent, ImmutableToolInput> ImmutableToolInputs = new();
    private static long nextToolPayloadVersion;

    internal sealed record CapturedToolPayload(AIContent Value, long ByteEstimate, long Version);
    private sealed record ImmutableToolInput(AIContent Baseline, CapturedToolPayload Payload,
        string? CallId, string? Name, bool InformationalOnly, object? Body)
    {
        internal bool Matches(AIContent content) => content.AdditionalProperties is null && content.Annotations is null &&
            content.RawRepresentation is null &&
            (content switch
            {
                FunctionCallContent call => call.GetType() == typeof(FunctionCallContent) &&
                    call.CallId == this.CallId && call.Name == this.Name &&
                    call.InformationalOnly == this.InformationalOnly && ReferenceEquals(call.Arguments, this.Body),
                FunctionResultContent result => result.GetType() == typeof(FunctionResultContent) &&
                    result.CallId == this.CallId && ReferenceEquals(result.Result, this.Body),
                _ => false,
            });
    }

    private static bool IsImmutableBody(object? value) => value switch
    {
        null or string or bool or byte or sbyte or short or ushort or int or uint or long or ulong or
            char or float or double or decimal or Guid or DateTime or DateTimeOffset or TimeSpan or Enum or JsonElement => true,
        System.Collections.Immutable.ImmutableDictionary<string, object?> dictionary
            => dictionary.Values.All(IsImmutableBody),
        _ => false,
    };

    internal static CapturedToolPayload RequireCapturedToolPayload(AIContent content)
        => ToolPayloads.TryGetValue(content, out var captured) ? captured
            : throw new InvalidOperationException("The tool body has no immutable capture provenance.");

    internal static (T Value, long Bytes) Capture<T>(T value)
    {
        if (value is AIContent input && ImmutableToolInputs.TryGetValue(input, out var immutable))
        {
            if (immutable.Matches(input))
            {
                var copy = (AIContent)CloneObject.Invoke(immutable.Baseline, null)!;
                ToolPayloads.Add(copy, immutable.Payload with { Value = copy });
                ImmutableToolInputs.Add(copy, immutable with { Body = ToolBody(copy) });
                AgentLiveToolBody.Transfer(input, copy);
                return ((T)(object)copy, 0);
            }
            ImmutableToolInputs.Remove(input);
        }
        var capture = new CaptureState();
        var owned = (T)capture.Copy(value)!;
        if (owned is AIContent content && content is FunctionCallContent or FunctionResultContent)
        {
            var payload = new CapturedToolPayload(content, capture.Bytes, Interlocked.Increment(ref nextToolPayloadVersion));
            ToolPayloads.Add(content, payload);
            if (value is AIContent original && original.AdditionalProperties is null && original.Annotations is null &&
                original.RawRepresentation is null)
            {
                var body = ToolBody(original);
                if (IsImmutableBody(body) && original.GetType() == content.GetType())
                {
                    var baseline = (AIContent)CloneObject.Invoke(content, null)!;
                    var cache = new ImmutableToolInput(baseline, payload,
                        original is FunctionCallContent call ? call.CallId : ((FunctionResultContent)original).CallId,
                        (original as FunctionCallContent)?.Name,
                        (original as FunctionCallContent)?.InformationalOnly ?? false, body);
                    lock (ImmutableToolInputs)
                    {
                        ImmutableToolInputs.Remove(original);
                        ImmutableToolInputs.Add(original, cache);
                        ImmutableToolInputs.Add(content, cache with { Body = ToolBody(content) });
                    }
                }
            }
        }
        return (owned, capture.Bytes);
    }

    private static object? ToolBody(AIContent content) => content switch
    {
        FunctionCallContent call => call.Arguments,
        FunctionResultContent result => result.Result,
        _ => null,
    };

    internal static long Estimate(object? value)
    {
        var capture = new CaptureState(clone: false);
        capture.Copy(value);
        return capture.Bytes;
    }

    internal static bool SameCapturedToolPayload(AIContent previous, AIContent current)
    {
        if (previous.GetType() != current.GetType() ||
            previous.GetType() != typeof(FunctionCallContent) && previous.GetType() != typeof(FunctionResultContent) ||
            !SameCapturedValue(previous.AdditionalProperties, current.AdditionalProperties) ||
            !SameCapturedValue(previous.Annotations, current.Annotations) ||
            !ReferenceEquals(previous.RawRepresentation, current.RawRepresentation))
            return false;
        return (previous, current) switch
        {
            (FunctionCallContent left, FunctionCallContent right) => left.CallId == right.CallId &&
                left.Name == right.Name && left.InformationalOnly == right.InformationalOnly &&
                SameCapturedValue(left.Arguments, right.Arguments),
            (FunctionResultContent left, FunctionResultContent right) => left.CallId == right.CallId &&
                SameCapturedValue(left.Result, right.Result),
            _ => false,
        };
    }

    private static bool SameCapturedValue(object? previous, object? current)
    {
        Stack<(object? Previous, object? Current)> pending = new();
        Dictionary<object, object> compared = new(ReferenceEqualityComparer.Instance);
        pending.Push((previous, current));
        while (pending.TryPop(out var pair))
        {
            var (leftValue, rightValue) = pair;
            if (ReferenceEquals(leftValue, rightValue)) continue;
            if (leftValue is null || rightValue is null || leftValue.GetType() != rightValue.GetType()) return false;
            if (compared.TryGetValue(leftValue, out var seen))
            {
                if (!ReferenceEquals(seen, rightValue)) return false;
                continue;
            }
            if (leftValue is JsonNode && leftValue.GetType().Assembly != typeof(JsonNode).Assembly) return false;
            if (leftValue is JsonElement leftJson && rightValue is JsonElement rightJson)
            {
                if (leftJson.ValueKind != rightJson.ValueKind ||
                    leftJson.ValueKind != JsonValueKind.Undefined &&
                    !leftJson.GetRawText().Equals(rightJson.GetRawText(), StringComparison.Ordinal)) return false;
                continue;
            }
            if (leftValue is JsonObject leftObject && rightValue is JsonObject rightObject)
            {
                if (leftObject.Count != rightObject.Count) return false;
                compared.Add(leftValue, rightValue);
                using var left = leftObject.GetEnumerator();
                using var right = rightObject.GetEnumerator();
                while (left.MoveNext())
                {
                    if (!right.MoveNext() || left.Current.Key != right.Current.Key) return false;
                    pending.Push((left.Current.Value, right.Current.Value));
                }
                continue;
            }
            if (leftValue is JsonArray leftArray && rightValue is JsonArray rightArray)
            {
                if (leftArray.Count != rightArray.Count) return false;
                compared.Add(leftValue, rightValue);
                for (var index = 0; index < leftArray.Count; index++) pending.Push((leftArray[index], rightArray[index]));
                continue;
            }
            if (leftValue is JsonValue leftNode && rightValue is JsonValue rightNode &&
                leftNode.TryGetValue<object>(out var leftScalar) && rightNode.TryGetValue<object>(out var rightScalar))
            {
                pending.Push((leftScalar, rightScalar));
                continue;
            }
            if (leftValue is IDictionary<string, object?> leftDictionary &&
                rightValue is IDictionary<string, object?> rightDictionary &&
                (leftValue.GetType() == typeof(Dictionary<string, object?>) ||
                    leftValue.GetType().Assembly == typeof(AIContent).Assembly))
            {
                if (leftDictionary.Count != rightDictionary.Count) return false;
                compared.Add(leftValue, rightValue);
                using var left = leftDictionary.GetEnumerator();
                using var right = rightDictionary.GetEnumerator();
                while (left.MoveNext())
                {
                    if (!right.MoveNext() || left.Current.Key != right.Current.Key) return false;
                    pending.Push((left.Current.Value, right.Current.Value));
                }
                continue;
            }
            if (leftValue is System.Collections.IList leftList && rightValue is System.Collections.IList rightList &&
                (leftValue.GetType().IsArray || leftValue.GetType().IsGenericType &&
                    leftValue.GetType().GetGenericTypeDefinition() == typeof(List<>)))
            {
                if (leftList.Count != rightList.Count) return false;
                compared.Add(leftValue, rightValue);
                for (var index = 0; index < leftList.Count; index++) pending.Push((leftList[index], rightList[index]));
                continue;
            }
            var same = leftValue switch
            {
                string or bool or byte or sbyte or short or ushort or int or uint or long or ulong or char or Guid
                    => leftValue.Equals(rightValue),
                double left => BitConverter.DoubleToInt64Bits(left) == BitConverter.DoubleToInt64Bits((double)rightValue),
                float left => BitConverter.SingleToInt32Bits(left) == BitConverter.SingleToInt32Bits((float)rightValue),
                decimal left => decimal.GetBits(left).SequenceEqual(decimal.GetBits((decimal)rightValue)),
                DateTime left => left.ToBinary() == ((DateTime)rightValue).ToBinary(),
                DateTimeOffset left => left.Ticks == ((DateTimeOffset)rightValue).Ticks &&
                    left.Offset == ((DateTimeOffset)rightValue).Offset,
                TimeSpan left => left.Ticks == ((TimeSpan)rightValue).Ticks,
                Enum => leftValue.Equals(rightValue),
                _ => false,
            };
            if (!same) return false;
        }
        return true;
    }

    internal static (AgentChatHistoryItem Value, long Bytes) CaptureMessage(AgentChatHistoryItem item)
    {
        long bytes = 256 + ((long)(item.AssistantRunId?.Length ?? 0) + (item.Role.Value?.Length ?? 0) +
            (item.DocumentOrigin?.WorkingDirectory?.Length ?? 0) + (item.DocumentOrigin?.OwnerProfileId?.Length ?? 0) +
            (item.DocumentOrigin?.MachineName?.Length ?? 0)) * 6L;
        if (item.Contents is null) return (item with { }, bytes);
        var contents = new AIContent[item.Contents.Count];
        for (var index = 0; index < contents.Length; index++)
        {
            var content = item.Contents[index];
            if (content.Annotations is null && content.AdditionalProperties is null &&
                content.GetType() == typeof(TextContent))
            {
                var text = ((TextContent)content).Text;
                contents[index] = new TextContent(text);
                bytes += 128 + (text?.Length ?? 0) * 6L;
            }
            else if (content.Annotations is null && content.AdditionalProperties is null &&
                content.GetType() == typeof(TextReasoningContent))
            {
                var reasoning = (TextReasoningContent)content;
                contents[index] = new TextReasoningContent(reasoning.Text) { ProtectedData = reasoning.ProtectedData };
                bytes += 128 + ((long)(reasoning.Text?.Length ?? 0) + (reasoning.ProtectedData?.Length ?? 0)) * 6L;
            }
            else
            {
                var captured = Capture(content);
                contents[index] = captured.Value;
                bytes += captured.Bytes;
            }
        }
        return (item with { Contents = contents }, bytes);
    }

    private sealed class CaptureState(bool clone = true)
    {
        private readonly Dictionary<object, object> copies = new(ReferenceEqualityComparer.Instance);
        internal long Bytes { get; private set; }

        internal object? Copy(object? value)
        {
            if (value is null) return null;
            if (value is string text)
            {
                this.Bytes += 24L + text.Length * 6L;
                return text;
            }
            var type = value.GetType();
            this.Bytes += 32;
            if (type.IsPrimitive || type.IsEnum || value is decimal or DateTime or DateTimeOffset or
                TimeSpan or Guid or Uri or Version or Type or Delegate or JsonSerializerOptions or JsonTypeInfo)
                return value;
            if (value is JsonElement element)
            {
                if (element.ValueKind == JsonValueKind.Undefined) return element;
                this.Bytes += element.GetRawText().Length * 6L;
                return clone ? element.Clone() : element;
            }
            if (this.copies.TryGetValue(value, out var existing)) return existing;
            if (value is Array array)
            {
                var cloned = clone ? (Array)array.Clone() : array;
                this.copies.Add(value, cloned);
                var elementType = type.GetElementType()!;
                if (elementType.IsPrimitive || elementType.IsEnum)
                {
                    this.Bytes += array.LongLength * 32L;
                    return cloned;
                }
                var indexes = new int[array.Rank];
                this.CopyArray(array, cloned, indexes, 0);
                return cloned;
            }
            var copy = clone ? CloneObject.Invoke(value, null)! : value;
            this.copies.Add(value, copy);
            foreach (var field in Fields.GetOrAdd(type, GetFields))
            {
                // RawRepresentation is explicitly ignored by the AI JSON contracts. It can hold
                // an SDK response/transport rather than message data and is never read by output.
                if (field.DeclaringType == typeof(AIContent) &&
                    field.Name.Contains("RawRepresentation", StringComparison.OrdinalIgnoreCase)) continue;
                if (value is JsonNode && field.Name == "_parent")
                {
                    var parent = field.GetValue(value);
                    if (clone)
                        field.SetValue(copy, parent is not null && this.copies.TryGetValue(parent, out var owned)
                            ? owned : null);
                    continue;
                }
                var copied = this.Copy(field.GetValue(value));
                if (clone) field.SetValue(copy, copied);
            }
            if (clone && value is AIContent source && copy is AIContent projection)
                AgentLiveToolBody.Transfer(source, projection);
            return copy;
        }

        private void CopyArray(Array source, Array destination, int[] indexes, int dimension)
        {
            for (var index = source.GetLowerBound(dimension); index <= source.GetUpperBound(dimension); index++)
            {
                indexes[dimension] = index;
                if (dimension + 1 == source.Rank)
                {
                    var copied = this.Copy(source.GetValue(indexes));
                    if (clone) destination.SetValue(copied, indexes);
                }
                else this.CopyArray(source, destination, indexes, dimension + 1);
            }
        }
    }

    private static FieldInfo[] GetFields(Type type)
    {
        var fields = new List<FieldInfo>();
        for (var current = type; current is not null; current = current.BaseType)
            fields.AddRange(current.GetFields(BindingFlags.Instance | BindingFlags.Public |
                BindingFlags.NonPublic | BindingFlags.DeclaredOnly));
        return fields.ToArray();
    }
}
