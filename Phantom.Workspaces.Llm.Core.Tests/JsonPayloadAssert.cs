using System.Text.Json;

namespace Phantom.Workspaces.Llm.Tests;

internal static class JsonPayloadAssert
{
    internal static void Equal(string expectedJson, JsonElement actual)
    {
        using var expected = JsonDocument.Parse(expectedJson);
        Assert.True(JsonElement.DeepEquals(expected.RootElement, actual),
            $"Expected complete JSON:\n{expectedJson}\nActual complete JSON:\n{actual.GetRawText()}");
    }
}
