using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Phantom.Workspaces.Testing;

public sealed class StorageTestFramework(IMessageSink diagnosticMessageSink) : XunitTestFramework(diagnosticMessageSink)
{
    protected override ITestFrameworkExecutor CreateExecutor(AssemblyName assemblyName) =>
        new StorageExecutor(assemblyName, SourceInformationProvider, DiagnosticMessageSink);

    private sealed class StorageExecutor(AssemblyName assemblyName, ISourceInformationProvider source,
        IMessageSink diagnostics) : XunitTestFrameworkExecutor(assemblyName, source, diagnostics)
    {
        protected override async void RunTestCases(IEnumerable<IXunitTestCase> cases, IMessageSink sink,
            ITestFrameworkExecutionOptions options)
        {
            using var runner = new StorageAssemblyRunner(TestAssembly, cases, DiagnosticMessageSink, sink, options);
            await runner.RunAsync();
        }
    }

    private sealed class StorageAssemblyRunner(ITestAssembly assembly, IEnumerable<IXunitTestCase> cases,
        IMessageSink diagnostics, IMessageSink sink, ITestFrameworkExecutionOptions options)
        : XunitTestAssemblyRunner(assembly, cases, diagnostics, sink, options)
    {
        // Friend test assemblies can expose another linked copy; this runner needs its local bus.
#pragma warning disable CS0436
        private StorageMessageBus? storageBus;
        protected override IMessageBus CreateMessageBus() =>
            this.storageBus = new StorageMessageBus(base.CreateMessageBus());
#pragma warning restore CS0436

        protected override Task<RunSummary> RunTestCollectionsAsync(IMessageBus messageBus,
            CancellationTokenSource cancellationTokenSource)
        {
            this.storageBus!.CancellationToken = cancellationTokenSource.Token;
            return base.RunTestCollectionsAsync(messageBus, cancellationTokenSource);
        }
    }
}

internal sealed class StorageMessageBus(IMessageBus inner, CancellationToken cancellationToken = default) : IMessageBus
{
    public CancellationToken CancellationToken { private get; set; } = cancellationToken;
    private readonly Dictionary<string, int> addedFailures = [];
    private readonly Dictionary<string, int> convertedSkips = [];
    private readonly object gate = new();

    public bool QueueMessage(IMessageSinkMessage message)
    {
        lock (this.gate)
        {
            if (message is ITestCollectionStarting collectionStarting)
                TestStorageCollectionLifetime.Starting(collectionStarting.TestCollection.UniqueID.ToString(),
                    collectionStarting.TestCollection.DisplayName);
            if (message is ITestCollectionCleanupFailure collectionFailure)
                TestStorageCollectionLifetime.RecordOutcome(collectionFailure.TestCollection.UniqueID.ToString(), false);
            if (message is ITestClassCleanupFailure classFailure)
                TestStorageCollectionLifetime.RecordOutcome(classFailure.TestClass.TestCollection.UniqueID.ToString(), false);
            if (message is ITestStarting starting)
                TestStorageTestLifetime.Starting(starting.Test,
                    $"{starting.Test.DisplayName} [{starting.Test.TestCase.UniqueID}]");
            if (message is ITestResultMessage result)
            {
                var completion = TestStorageTestLifetime.Finished(result.Test,
                    result is ITestPassed && !this.CancellationToken.IsCancellationRequested);
                var sharedOutput = TestStorageCollectionLifetime.RecordOutcome(
                    result.Test.TestCase.TestMethod.TestClass.TestCollection.UniqueID.ToString(),
                    result is ITestPassed && !this.CancellationToken.IsCancellationRequested && completion.Failure is null);
                completion.Output = string.Join(Environment.NewLine,
                    new[] { completion.Output, sharedOutput }.Where(value => value.Length != 0));
                if (completion.Output.Length == 0 && completion.Failure is null)
                    return inner.QueueMessage(message);
                var output = result.Output + Environment.NewLine + completion.Output;
                if (result is not ITestFailed && completion.Failure is not null)
                {
                    var key = result.Test.TestCase.UniqueID;
                    this.addedFailures[key] = this.addedFailures.GetValueOrDefault(key) + 1;
                    if (result is ITestSkipped)
                        this.convertedSkips[key] = this.convertedSkips.GetValueOrDefault(key) + 1;
                    message = new TestFailed(result.Test, result.ExecutionTime, output, completion.Failure);
                }
                else if (result is ITestFailed failed)
                {
                    var extra = completion.Failure is null ? null :
                        new TestFailed(result.Test, result.ExecutionTime, output, completion.Failure);
                    message = new TestFailed(result.Test, result.ExecutionTime, output,
                        failed.ExceptionTypes.Concat(extra?.ExceptionTypes ?? []).ToArray(),
                        failed.Messages.Concat(extra?.Messages ?? []).ToArray(),
                        failed.StackTraces.Concat(extra?.StackTraces ?? []).ToArray(),
                        failed.ExceptionParentIndices.Concat((extra?.ExceptionParentIndices ?? [])
                            .Select(parent => parent < 0 ? parent : parent + failed.ExceptionTypes.Length)).ToArray());
                }
                else if (result is ITestPassed) message = new TestPassed(result.Test, result.ExecutionTime, output);
                else if (result is ITestSkipped)
                {
                    if (!inner.QueueMessage(new TestOutput(result.Test, completion.Output))) return false;
                }
            }
            if (message is ITestCollectionFinished collectionFinished)
            {
                var completion = TestStorageCollectionLifetime.Finished(
                    collectionFinished.TestCollection.UniqueID.ToString(),
                    collectionFinished.TestsFailed == 0 && collectionFinished.TestsSkipped == 0 &&
                    !this.CancellationToken.IsCancellationRequested);
                if (completion.Output.Length != 0)
                    inner.QueueMessage(new DiagnosticMessage(completion.Output));
                if (completion.Failure is not null)
                    inner.QueueMessage(new TestCollectionCleanupFailure(collectionFinished.TestCases,
                        collectionFinished.TestCollection, completion.Failure));
            }
            message = message switch
            {
                ITestCaseFinished value => new TestCaseFinished(value.TestCase, value.ExecutionTime, value.TestsRun,
                    value.TestsFailed + this.Count([value.TestCase]), value.TestsSkipped - this.Skips([value.TestCase])),
                ITestMethodFinished value => new TestMethodFinished(value.TestCases, value.TestMethod,
                    value.ExecutionTime, value.TestsRun, value.TestsFailed + this.Count(value.TestCases),
                    value.TestsSkipped - this.Skips(value.TestCases)),
                ITestClassFinished value => new TestClassFinished(value.TestCases, value.TestClass,
                    value.ExecutionTime, value.TestsRun, value.TestsFailed + this.Count(value.TestCases),
                    value.TestsSkipped - this.Skips(value.TestCases)),
                ITestCollectionFinished value => new TestCollectionFinished(value.TestCases, value.TestCollection,
                    value.ExecutionTime, value.TestsRun, value.TestsFailed + this.Count(value.TestCases),
                    value.TestsSkipped - this.Skips(value.TestCases)),
                ITestAssemblyFinished value => new TestAssemblyFinished(value.TestCases, value.TestAssembly,
                    value.ExecutionTime, value.TestsRun, value.TestsFailed + this.Count(value.TestCases),
                    value.TestsSkipped - this.Skips(value.TestCases)),
                _ => message,
            };
            return inner.QueueMessage(message);
        }
    }

    private int Count(IEnumerable<ITestCase> cases) =>
        cases.Select(testCase => testCase.UniqueID).Distinct().Sum(id => this.addedFailures.GetValueOrDefault(id));

    private int Skips(IEnumerable<ITestCase> cases) =>
        cases.Select(testCase => testCase.UniqueID).Distinct().Sum(id => this.convertedSkips.GetValueOrDefault(id));

    public void Dispose() => inner.Dispose();
}
