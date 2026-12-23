using System.Text.Json;
using Microsoft.Extensions.AI;
using Phantom.Workspaces.Agent.Gui.ViewModels.DocumentModels;
using Phantom.Workspaces.Gui.Shared.Controls;
using Phantom.Workspaces.Llm;

namespace Phantom.Workspaces.Agent.Gui.WebViewTests;

public sealed partial class ChatOutputBrowserIntegrationTests
{
    private sealed record StructuralSourceCost(long Capture, long Metadata, long Native,
        long Classifications, long GroupVisits, long OrdinalVisits, long Disclosure);

    private async Task<StructuralSourceCost> ExerciseAcknowledgedStructuralSourceAsync(
        AgentChat chat, ChatOutputHtmlModel model, ControllableWebViewControl browser,
        int first, int count, int size)
    {
        var token = TestContext.Current.CancellationToken;
        var source = Assert.IsType<AgentChatPresentationSource>(chat.PresentationSource);
        var models = model.HistorySlots.Select(slot => slot.Model).ToArray();
        var groups = model.HistorySlots.Select(slot => slot.Group).ToArray();
        var graph = model.GraphRetirement;
        var index = first + (count - 2) * 2;
        var original = Assert.IsType<FunctionCallContent>(chat.History[index].Contents[0]);
        var owner = Assert.Single(model.HistorySlots, slot => slot.Model.SourceIndex == index);
        var neighbors = models.Where(model => !ReferenceEquals(model, owner.Model)).ToArray();
        var neighborRenders = neighbors.Sum(model => model.RenderPasses);
        var group = Assert.IsType<ToolCallGroupHtmlModel>(owner.Group);
        var before = source.CapturedSourceByteEstimate;
        var metadata = model.CapturedDisplayAppendByteEstimate;
        var classifications = model.HistoryMetadataVisits;
        var groupVisits = model.HistorySourceGroupMutationVisits;
        var ordinalVisits = model.HistorySourceOrdinalMutationVisits;
        async Task<long> NativeBytesAsync()
            => JsonSerializer.Deserialize<long>(Assert.IsType<string>(await browser.InvokeScript("providerWork.bytes")));
        var native = await NativeBytesAsync();
        await browser.InvokeScript("""
            providerWork.closed = true;
            document.querySelectorAll('.chat-tool-call, .chat-tool-result').forEach(node => node.open = false);
            """);
        var renamed = new FunctionCallContent(original.CallId, "source-renamed", original.Arguments);
        var extra = new FunctionCallContent("source-extra", "source-extra",
            new Dictionary<string, object?> { ["complete"] = new string('a', size) });
        foreach (var contents in new AIContent[][] { [renamed], [renamed, extra], [renamed] })
        {
            await chat.History.WaitForProjectionCapacityAsync().WaitAsync(token);
            chat.History.Replace(index, chat.History[index] with { Contents = contents });
            await model.DrainHistoryAsync();
            Assert.Equal(models, model.HistorySlots.Select(slot => slot.Model));
            Assert.Equal(groups, model.HistorySlots.Select(slot => slot.Group));
            Assert.Equal(neighborRenders, neighbors.Sum(model => model.RenderPasses));
            Assert.Equal(count + contents.Length - 1, group.CallCount);
            Assert.Contains("source-renamed", group.DistinctToolNames);
            Assert.Equal("true", await browser.InvokeScript($$"""
                document.getElementById('{{group.GroupId}}-summary').textContent.includes('source-renamed')
                """));
            await AssertOwnersAsync();
        }
        var captureBeforeMove = source.CapturedSourceByteEstimate;
        var rowCapturesBeforeMove = source.CapturedSourceRows;
        var renders = models.Sum(model => model.RenderPasses);
        var lastCall = first + (count - 1) * 2;
        await chat.History.WaitForProjectionCapacityAsync().WaitAsync(token);
        chat.History.Move(lastCall, index);
        await model.DrainHistoryAsync();
        Assert.Equal(models[..^2].Concat(new[] { models[^1], models[^2] }),
            model.HistorySlots.Select(slot => slot.Model));
        Assert.Equal(renders, models.Sum(model => model.RenderPasses));
        Assert.Equal(captureBeforeMove, source.CapturedSourceByteEstimate);
        Assert.Equal(rowCapturesBeforeMove, source.CapturedSourceRows);
        await AssertOwnersAsync();
        await using (var current = await source.SubscribeAsync(_ => { }, token))
        {
            var occurrences = new List<(string Occurrence, long Revision)>();
            Phantom.Workspaces.Llm.Interfaces.AgentDisplayHistoryPosition? beforePosition = null;
            do
            {
                var page = await current.ReadDisplayHistoryAsync(new()
                    { Snapshot = current.Snapshot, Before = beforePosition }, token);
                occurrences.InsertRange(0, page.Messages.Select(row => (row.Position.Occurrence, row.Revision)));
                beforePosition = page.Continuation;
            } while (beforePosition is not null);
            Assert.Equal(source.CaptureOccurrences().Select(row => (row.Occurrence, row.Revision)), occurrences);
        }
        Assert.Same(graph, model.GraphRetirement);
        Assert.False(graph.IsCompleted);
        var cost = new StructuralSourceCost(source.CapturedSourceByteEstimate - before,
            model.CapturedDisplayAppendByteEstimate - metadata, await NativeBytesAsync() - native,
            model.HistoryMetadataVisits - classifications,
            model.HistorySourceGroupMutationVisits - groupVisits,
            model.HistorySourceOrdinalMutationVisits - ordinalVisits, 0);
        Assert.InRange(cost.Classifications, 1, 12);
        Assert.Equal(0, source.PrivateToolPayloadOwnership.Records);
        await browser.InvokeScript("providerWork.closed = false");
        var disclosureStart = await NativeBytesAsync();
        var target = JsonSerializer.Deserialize<string>(Assert.IsType<string>(await browser.InvokeScript(
            $"document.getElementById('{owner.Model.ElementId}').querySelector('.chat-tool-call').id")))!;
        await browser.InvokeScript($$"""
            for (let node = document.getElementById('{{target}}'); node; node = node.parentElement?.closest('details'))
              node.open = true;
            """);
        var options = new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" };
        await WaitForNativeHistoryConditionAsync(browser,
            $"ChatDomStream.read(document.getElementById('{target}'), 'data-details-target') === " +
            JsonSerializer.Serialize(JsonSerializer.Serialize<AIContent>(renamed, options)));
        await AssertNativeToolPayloadAsync(browser, target, renamed, "complete: " + new string('a', size));
        await browser.InvokeScript($$"""
            providerCopy = undefined;
            document.getElementById('{{target}}').querySelector('.copy-gutter-btn').click();
            """);
        await WaitForNativeHistoryConditionAsync(browser, "providerCopy !== undefined");
        Assert.Equal("true", await browser.InvokeScript($$"""
            (() => {
              const complete = document.getElementById('{{target}}').cloneNode(true);
              complete.querySelectorAll('.copy-gutter-btn').forEach(button => button.remove());
              return providerCopy === complete.innerText &&
                providerCopy.includes({{JsonSerializer.Serialize("complete: " + new string('a', size))}});
            })()
            """));
        cost = cost with { Disclosure = await NativeBytesAsync() - disclosureStart };
        this.output.WriteLine($"SOURCE-STRUCTURAL count={count}; body={size}; capture-estimate={cost.Capture}; " +
            $"GUI-metadata-estimate={cost.Metadata}; native-UTF8={cost.Native}; classified={cost.Classifications}; " +
            $"group-reindex-rows={cost.GroupVisits}; ordinal-rows={cost.OrdinalVisits}; " +
            $"intentional-complete-disclosure-UTF8={cost.Disclosure}; " +
            "move-source-captures=0; move-model-renders=0; actual-cut-occurrence/revision order exact; all original owners retained.");
        return cost;

        async Task AssertOwnersAsync()
        {
            this.output.WriteLine("STRUCTURAL owner observation=" + await browser.InvokeScript($$"""
                JSON.stringify({
                  lostCalls: sourceOwners.calls.filter(node => !node.isConnected || node !== document.getElementById(node.id)).map(node => node.id),
                  lostResults: sourceOwners.results.filter(node => !node.isConnected || node !== document.getElementById(node.id)).map(node => node.id),
                  document: sourceOwners.document === document,
                  group: sourceOwners.group === document.getElementById('{{group.GroupId}}'),
                  focus: document.activeElement === providerOwners.focus,
                  selection: window.getSelection().toString() === providerSelection,
                  closedBodyMessages: providerWork.exposedBodies
                })
                """));
            Assert.Equal("true", await browser.InvokeScript($$"""
                sourceOwners.document === document &&
                sourceOwners.group === document.getElementById('{{group.GroupId}}') &&
                sourceOwners.calls.every(node => node.isConnected && node === document.getElementById(node.id)) &&
                sourceOwners.results.every(node => node.isConnected && node === document.getElementById(node.id)) &&
                document.activeElement === providerOwners.focus &&
                window.getSelection().toString() === providerSelection &&
                providerWork.exposedBodies === 0
                """));
        }
    }
}
