using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;

namespace Phantom.Workspaces.Llm;

/// <summary>Owns provider content before the next pull can mutate it, without invoking serializers or getters.</summary>
internal static class AgentChatPayloadCapture
{
    private static readonly MethodInfo CloneObject = typeof(object).GetMethod(
        "MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly ConcurrentDictionary<Type, FieldInfo[]> Fields = new();

    internal static T Capture<T>(T value) => (T)new CaptureState().Copy(value)!;

    private sealed class CaptureState
    {
        private readonly Dictionary<object, object> copies = new(ReferenceEqualityComparer.Instance);

        internal object? Copy(object? value)
        {
            if (value is null or string) return value;
            var type = value.GetType();
            if (type.IsPrimitive || type.IsEnum || value is decimal or DateTime or DateTimeOffset or
                TimeSpan or Guid or Uri or Version or Type or Delegate or JsonSerializerOptions or JsonTypeInfo)
                return value;
            if (value is JsonElement element)
                return element.ValueKind == JsonValueKind.Undefined ? element : element.Clone();
            if (this.copies.TryGetValue(value, out var existing)) return existing;
            if (value is Array array)
            {
                var clone = (Array)array.Clone();
                this.copies.Add(value, clone);
                var elementType = type.GetElementType()!;
                if (!elementType.IsPrimitive && !elementType.IsEnum)
                    this.CopyArray(array, clone, new int[array.Rank], 0);
                return clone;
            }

            var copy = CloneObject.Invoke(value, null)!;
            this.copies.Add(value, copy);
            foreach (var field in Fields.GetOrAdd(type, GetFields))
            {
                // RawRepresentation is not rendered and may own SDK transport state.
                if (field.DeclaringType == typeof(AIContent) &&
                    field.Name.Contains("RawRepresentation", StringComparison.OrdinalIgnoreCase)) continue;
                if (value is JsonNode && field.Name == "_parent")
                {
                    var parent = field.GetValue(value);
                    field.SetValue(copy, parent is not null && this.copies.TryGetValue(parent, out var owned)
                        ? owned : null);
                    continue;
                }
                field.SetValue(copy, this.Copy(field.GetValue(value)));
            }
            return copy;
        }

        private void CopyArray(Array source, Array target, int[] indices, int dimension)
        {
            for (var i = source.GetLowerBound(dimension); i <= source.GetUpperBound(dimension); i++)
            {
                indices[dimension] = i;
                if (dimension + 1 == source.Rank)
                    target.SetValue(this.Copy(source.GetValue(indices)), indices);
                else
                    this.CopyArray(source, target, indices, dimension + 1);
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
