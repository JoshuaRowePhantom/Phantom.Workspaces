using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;

namespace Phantom.Workspaces.Tests;

public sealed class FaultCapture1792Tests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TextSnapshot_OwnedObserversPreserveFrozenPairs(bool useLogger) =>
        this.CheckOwnedRenderingAsync(adversarialVirtualRendering: false, useLogger: useLogger);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TextSnapshot_AdversarialVirtualRenderingPreservesFrozenPairs(bool useLogger) =>
        this.CheckOwnedRenderingAsync(adversarialVirtualRendering: true, useLogger: useLogger);

    private async Task CheckOwnedRenderingAsync(bool adversarialVirtualRendering, bool useLogger)
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowSecondOwner = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task firstOwner = Task.CompletedTask;
        Task secondOwner = Task.CompletedTask;
        Exception? firstObserved = null;
        Exception? secondObserved = null;
        string? initialText = null;
        byte[]? initialExpected = null;
        string? initialLoggedText = null;
        byte[]? initialLoggedBytes = null;
        Exception? initialLoggedError = null;
        bool? firstOwnerCompletedAtInitialComparison = null;
        Exception? failure = null;
        var capture = new FaultCapture1792();
        var primary = new RenderingBoundaryException(adversarialVirtualRendering, useLogger,
            () => secondOwner.IsCompleted,
            () =>
            {
                allowSecondOwner.TrySetResult();
                // The second observer never enters capture and uses ConfigureAwait(false),
                // so this join needs neither Record's held lock nor the calling context.
                secondOwner.GetAwaiter().GetResult();
            });

        async Task ObserveFirstAsync()
        {
            try { await source.Task.ConfigureAwait(false); }
            catch (Exception error) { firstObserved = error; }
            if (useLogger)
                capture.Log(Microsoft.Extensions.Logging.LogLevel.Error, default,
                    "control/owned-first/capture", firstObserved, static (state, _) => state);
            else
                capture.Record("control/owned-first/capture", owner: primary, error: firstObserved,
                    receipt: firstOwner);
            var sentinel = capture.TextSentinels[0];
            initialText = sentinel.Text;
            initialExpected = sentinel.Expected?.ToArray();
            initialLoggedText = capture.LastLoggedText;
            initialLoggedBytes = initialLoggedText is null ? null : Encoding.UTF8.GetBytes(initialLoggedText);
            initialLoggedError = capture.LastLoggedError;
            firstOwnerCompletedAtInitialComparison = firstOwner.IsCompleted;
        }

        async Task ObserveSecondAsync()
        {
            await allowSecondOwner.Task.ConfigureAwait(false);
            try { await source.Task.ConfigureAwait(false); }
            catch (Exception error) { secondObserved = error; }
        }

        try
        {
            // Both owners are parked before faulting the shared task with the same exception object.
            firstOwner = ObserveFirstAsync();
            secondOwner = ObserveSecondAsync();
            source.SetException(primary);
            await firstOwner.WaitAsync(TestContext.Current.CancellationToken);
            await secondOwner.WaitAsync(TestContext.Current.CancellationToken);

            var sentinel = Assert.Single(capture.TextSentinels);
            var liveRecord = Assert.Single(capture.Records);
            var renders = primary.Renderings;
            capture.Record("control/owned-first/completed", owner: primary, receipt: firstOwner,
                context: JsonSerializer.Serialize(new
                {
                    AdversarialVirtualRendering = adversarialVirtualRendering,
                    UseLogger = useLogger,
                    FirstOwnerCompletedAtInitialComparison = firstOwnerCompletedAtInitialComparison,
                    SourceCompleted = source.Task.IsCompleted,
                    FirstOwnerCompleted = firstOwner.IsCompletedSuccessfully,
                    SecondOwnerCompleted = secondOwner.IsCompletedSuccessfully,
                    primary.FrozenPairMatchedBeforeSecondCompletion,
                    primary.FrozenText,
                    primary.FrozenBytes,
                    primary.FrozenBytesBaseline,
                    Renderings = renders.Select(render => new
                    {
                        render.Boundary, render.Text, render.Bytes, render.SecondOwnerCompleted,
                    }).ToArray(),
                    InitialText = initialText,
                    InitialExpected = initialExpected,
                    AfterCompletionText = sentinel.Text,
                    AfterCompletionExpected = sentinel.Expected,
                    InitialLoggedText = initialLoggedText,
                    InitialLoggedBytes = initialLoggedBytes,
                    AfterCompletionLoggedText = capture.LastLoggedText,
                    AfterCompletionLoggedBytes = capture.LastLoggedText is null ? null
                        : Encoding.UTF8.GetBytes(capture.LastLoggedText),
                }));
            capture.Record("control/owned-second/completed", owner: primary, receipt: secondOwner);
            foreach (var record in capture.Records)
                output.WriteLine(record);

            Assert.Same(primary, firstObserved);
            Assert.Same(primary, secondObserved);
            Assert.Same(primary, Assert.Single(source.Task.Exception!.InnerExceptions));
            Assert.NotSame(firstOwner, secondOwner);
            Assert.True(firstOwner.IsCompletedSuccessfully);
            Assert.True(secondOwner.IsCompletedSuccessfully);
            Assert.False(firstOwnerCompletedAtInitialComparison);
            Assert.Equal(useLogger ? 3 : 2, renders.Count);
            var recordRender = useLogger ? 1 : 0;
            var graphRender = recordRender + 1;
            Assert.Equal(useLogger ? "Log/frozen-pair" : "Record/frozen-pair", renders[0].Boundary);
            Assert.Equal("Record/frozen-pair", renders[recordRender].Boundary);
            Assert.Equal("Record/exception-graph", renders[graphRender].Boundary);
            Assert.False(renders[0].SecondOwnerCompleted);
            Assert.True(renders[1].SecondOwnerCompleted);
            Assert.True(renders[graphRender].SecondOwnerCompleted);

            // A one-render frozen pair has its own baseline, independent of live render equality.
            Assert.True(primary.FrozenPairMatchedBeforeSecondCompletion);
            Assert.Same(renders[0].Text, primary.FrozenText);
            Assert.Equal(primary.FrozenBytesBaseline, primary.FrozenBytes);
            Assert.Equal(primary.FrozenBytes, Encoding.UTF8.GetBytes(primary.FrozenText!));
            Assert.Equal(renders[recordRender].Bytes, sentinel.Expected);
            Assert.Equal(renders[recordRender].Text, sentinel.Text);
            Assert.Equal(sentinel.Expected, Encoding.UTF8.GetBytes(sentinel.Text!));
            Assert.Equal(initialExpected, sentinel.Expected);
            Assert.Equal(initialText, sentinel.Text);
            Assert.Equal(initialLoggedText, capture.LastLoggedText);
            Assert.Equal(initialLoggedBytes, capture.LastLoggedText is null ? null
                : Encoding.UTF8.GetBytes(capture.LastLoggedText));
            Assert.Same(initialLoggedError, capture.LastLoggedError);
            if (useLogger)
            {
                Assert.Same(primary, initialLoggedError);
                Assert.Same(primary, capture.LastLoggedError);
                Assert.Same(renders[0].Text, capture.LastLoggedText);
                Assert.Equal(renders[0].Bytes, initialLoggedBytes);
            }
            else
            {
                Assert.Null(initialLoggedError);
                Assert.Null(capture.LastLoggedError);
                Assert.Null(capture.LastLoggedText);
            }

            using var json = JsonDocument.Parse(liveRecord);
            var root = json.RootElement;
            Assert.Equal(useLogger ? "listener-logger" : "control/owned-first/capture",
                root.GetProperty("Boundary").GetString());
            if (useLogger)
            {
                Assert.Equal(JsonValueKind.Null, root.GetProperty("Owner").ValueKind);
                Assert.Equal(JsonValueKind.Null, root.GetProperty("Receipt").ValueKind);
                Assert.Equal("control/owned-first/capture", root.GetProperty("Context").GetString());
            }
            else
                Assert.Equal(root.GetProperty("Owner").GetInt32(), root.GetProperty("Error").GetInt32());
            Assert.Equal(renders[recordRender].Text, root.GetProperty("ExpectedFullError").GetString());
            Assert.Equal(renders[recordRender].Text, root.GetProperty("FullError").GetString());
            Assert.Equal(renders[graphRender].Text,
                root.GetProperty("ErrorGraph").GetProperty("FullError").GetString());
            Assert.Equal(root.GetProperty("Error").GetInt32(),
                root.GetProperty("ErrorGraph").GetProperty("Identity").GetInt32());
            Assert.Empty(root.GetProperty("ErrorGraph").GetProperty("Inners").EnumerateArray());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("InnerError").ValueKind);
            using var firstCompletion = JsonDocument.Parse(capture.Records[1]);
            using var secondCompletion = JsonDocument.Parse(capture.Records[2]);
            if (!useLogger)
                Assert.Equal(root.GetProperty("Receipt").GetInt32(),
                    firstCompletion.RootElement.GetProperty("Receipt").GetInt32());
            Assert.NotEqual(firstCompletion.RootElement.GetProperty("Receipt").GetInt32(),
                secondCompletion.RootElement.GetProperty("Receipt").GetInt32());
            Assert.Equal("control/owned-first/completed",
                firstCompletion.RootElement.GetProperty("Boundary").GetString());
            Assert.Equal("control/owned-second/completed",
                secondCompletion.RootElement.GetProperty("Boundary").GetString());
            foreach (var completion in new[] { firstCompletion.RootElement, secondCompletion.RootElement })
            {
                Assert.Equal(root.GetProperty("Error").GetInt32(), completion.GetProperty("Owner").GetInt32());
                Assert.Equal(root.GetProperty("CaptureId").GetGuid(), completion.GetProperty("CaptureId").GetGuid());
                Assert.Equal(nameof(TaskStatus.RanToCompletion), completion.GetProperty("ReceiptStatus").GetString());
            }

            capture.AssertImmutableTexts();
        }
        catch (Exception error)
        {
            failure = error;
        }
        finally
        {
            // Release every gate even on cancellation/assertion failure, and join both owned tasks.
            allowSecondOwner.TrySetResult();
            source.TrySetException(primary);
            try { await Task.WhenAll(firstOwner, secondOwner); }
            catch (Exception error)
            {
                failure = failure is null ? error : ReferenceEquals(failure, error)
                    ? failure : new AggregateException(failure, error);
            }
            try { capture.Dispose(); }
            catch (Exception error)
            {
                failure = failure is null ? error : new AggregateException(failure, error);
            }
        }

        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private sealed class RenderingBoundaryException(
        bool adversarialVirtualRendering,
        bool useLogger,
        Func<bool> secondOwnerCompleted,
        Action completeSecondOwner) : Exception("owned-render-control")
    {
        internal List<(string Boundary, string Text, byte[] Bytes, bool SecondOwnerCompleted)> Renderings { get; } = [];
        internal string? FrozenText { get; private set; }
        internal byte[]? FrozenBytes { get; private set; }
        internal byte[]? FrozenBytesBaseline { get; private set; }
        internal bool FrozenPairMatchedBeforeSecondCompletion { get; private set; }

        public override string ToString()
        {
            var ordinal = this.Renderings.Count;
            var text = base.ToString();
            // Deliberately legal virtual behavior, NOT a reconstruction of the original occurrence.
            if (adversarialVirtualRendering)
                text += $"\n[adversarial virtual rendering {ordinal + 1}]";
            var bytes = Encoding.UTF8.GetBytes(text);
            var boundary = ordinal switch
            {
                0 when useLogger => "Log/frozen-pair",
                0 => "Record/frozen-pair",
                1 when useLogger => "Record/frozen-pair",
                _ => "Record/exception-graph",
            };
            this.Renderings.Add((boundary, text, bytes, secondOwnerCompleted()));
            if (ordinal == 0)
            {
                this.FrozenText = text;
                this.FrozenBytes = bytes;
                this.FrozenBytesBaseline = bytes.ToArray();
                this.FrozenPairMatchedBeforeSecondCompletion = bytes.SequenceEqual(
                    Encoding.UTF8.GetBytes(text));
                // The first complete rendering precedes the second real observer's unwind/join.
                completeSecondOwner();
            }
            return text;
        }
    }
}
