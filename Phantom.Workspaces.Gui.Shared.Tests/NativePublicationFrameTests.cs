using System;
using System.Linq;
using System.Text;
using System.Text.Json;
using Phantom.Workspaces.Gui.Shared.Controls;
using Xunit;

namespace Phantom.Workspaces.Gui.Shared.Tests;

public sealed class NativePublicationFrameTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Frames_BoundActualEscapedScriptBytesAndPreserveEveryMessage(bool escapeHeavy)
    {
        var body = string.Concat(Enumerable.Repeat(escapeHeavy ? "\"\\\n\u2028\u2029\ud83d\ude00" : "ordinary", 128));
        var messages = Enumerable.Range(0, 257).Select(index => JsonSerializer.Serialize(new { index, body })).ToArray();
        var frames = ControllableWebViewControl.PartitionMessages(messages);
        Assert.True(frames.Count > 1);
        Assert.Equal(messages, frames.SelectMany(frame => frame));
        foreach (var frame in frames)
        {
            Assert.InRange(frame.Length, 1, 32);
            var script = ControllableWebViewControl.BuildPublicationScript(frame, long.MinValue, long.MinValue, true);
            Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(script), 1, 64 * 1024);
            Assert.Contains("renderComplete", script, StringComparison.Ordinal);
            Assert.Contains("renderFailed", script, StringComparison.Ordinal);
            Assert.Contains("publicationFailed(msgs)", script, StringComparison.Ordinal);
            Assert.Contains("publication retirement failed", script, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Frames_RejectAnIndivisibleEscapedMessageEvenWhenRawCharactersFit()
    {
        var message = new string('\\', 40_000);
        Assert.True(message.Length < 64 * 1024);
        Assert.Throws<InvalidOperationException>(() => ControllableWebViewControl.PartitionMessages([message]));
        Assert.Throws<InvalidOperationException>(() =>
            ControllableWebViewControl.PartitionMessages([new string('x', 64 * 1024 + 1)]));
    }
}
