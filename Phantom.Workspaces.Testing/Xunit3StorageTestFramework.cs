using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using Xunit.Sdk;
using Xunit.v3;

[assembly: TestFramework(typeof(Phantom.Workspaces.Testing.Xunit3.StorageTestFramework))]

namespace Phantom.Workspaces.Testing.Xunit3;

public sealed class StorageTestFramework : XunitTestFramework
{
    protected override ITestFrameworkExecutor CreateExecutor(Assembly assembly) =>
        new StorageExecutor(new XunitTestAssembly(assembly, null, assembly.GetName().Version));

    private sealed class StorageExecutor(IXunitTestAssembly assembly) : XunitTestFrameworkExecutor(assembly)
    {
        public override ValueTask RunTestCases(IReadOnlyCollection<IXunitTestCase> cases, IMessageSink sink,
            ITestFrameworkExecutionOptions options, CancellationToken cancellationToken)
        {
            TestStorageTestLifetime.CurrentTest = () => TestContext.Current.Test?.UniqueID;
            TestStorageTestLifetime.CurrentScenario = () => TestContext.Current.Test is { } test
                ? $"{test.TestDisplayName} [{test.UniqueID}]" : null;
            options.SetValue(TestOptionsNames.Execution.SynchronousMessageReporting, true);
            return base.RunTestCases(cases, new StorageExecutionSink(sink, cancellationToken,
                options.GetValue<bool?>(TestOptionsNames.Execution.StopOnFail) ?? false), options, cancellationToken);
        }
    }
}

public sealed class StorageExecutionSink(IMessageSink inner, CancellationToken cancellationToken,
    bool stopOnTestFailure = false) : IMessageSink
{
    private readonly Dictionary<string, int> addedFailures = [];
    private readonly Dictionary<string, int> convertedSkips = [];
    private readonly Dictionary<string, int> convertedNotRun = [];
    private readonly object gate = new();

    public bool OnMessage(IMessageSinkMessage message)
    {
        lock (this.gate)
        {
            if (message is ITestCollectionStarting collectionStarting)
                TestStorageCollectionLifetime.Starting(collectionStarting.TestCollectionUniqueID,
                    collectionStarting.TestCollectionDisplayName);
            if (message is ITestCollectionCleanupFailure collectionFailure)
                TestStorageCollectionLifetime.RecordOutcome(collectionFailure.TestCollectionUniqueID, false);
            if (message is ITestClassCleanupFailure classFailure)
                TestStorageCollectionLifetime.RecordOutcome(classFailure.TestCollectionUniqueID, false);
            var convertedFailure = false;
            if (message is ITestResultMessage result && message is not ITestFinished)
            {
                var completion = TestStorageTestLifetime.Finished(result.TestUniqueID,
                    result is ITestPassed && !cancellationToken.IsCancellationRequested);
                var sharedOutput = TestStorageCollectionLifetime.RecordOutcome(result.TestCollectionUniqueID,
                    result is ITestPassed && !cancellationToken.IsCancellationRequested && completion.Failure is null);
                completion.Output = string.Join(Environment.NewLine,
                    System.Linq.Enumerable.Where(new[] { completion.Output, sharedOutput }, value => value.Length != 0));
                if (completion.Output.Length == 0 && completion.Failure is null)
                    return inner.OnMessage(message);
                var output = result.Output + Environment.NewLine + completion.Output;
                if (completion.Failure is not null && result is not ITestFailed)
                {
                    foreach (var id in new[] { result.AssemblyUniqueID, result.TestCollectionUniqueID,
                        result.TestClassUniqueID, result.TestMethodUniqueID, result.TestCaseUniqueID })
                        if (id is not null)
                        {
                            this.addedFailures[id] = this.addedFailures.GetValueOrDefault(id) + 1;
                            if (result is ITestSkipped)
                                this.convertedSkips[id] = this.convertedSkips.GetValueOrDefault(id) + 1;
                            if (result is ITestNotRun)
                                this.convertedNotRun[id] = this.convertedNotRun.GetValueOrDefault(id) + 1;
                        }
                    message = TestFailed.FromException(completion.Failure, result.AssemblyUniqueID,
                        result.TestCollectionUniqueID, result.TestClassUniqueID, result.TestMethodUniqueID,
                        result.TestCaseUniqueID, result.TestUniqueID, result.ExecutionTime, output,
                        result.Warnings, result.FinishTime);
                    convertedFailure = true;
                }
                else if (result is TestResultMessage mutable)
                {
                    mutable.Output = output;
                    if (completion.Failure is not null && mutable is TestFailed failed)
                    {
                        var extra = ExceptionUtility.ExtractMetadata(completion.Failure);
                        var offset = failed.ExceptionTypes.Length;
                        failed.ExceptionTypes = [.. failed.ExceptionTypes, .. extra.ExceptionTypes];
                        failed.Messages = [.. failed.Messages, .. extra.Messages];
                        failed.StackTraces = [.. failed.StackTraces, .. extra.StackTraces];
                        failed.ExceptionParentIndices = [.. failed.ExceptionParentIndices,
                            .. System.Linq.Enumerable.Select(extra.ExceptionParentIndices,
                                parent => parent < 0 ? parent : parent + offset)];
                    }
                }
            }
            if (message is ITestCollectionFinished collectionFinished)
            {
                var completion = TestStorageCollectionLifetime.Finished(collectionFinished.TestCollectionUniqueID,
                    collectionFinished.TestsFailed == 0 && collectionFinished.TestsSkipped == 0 &&
                    collectionFinished.TestsNotRun == 0 && !cancellationToken.IsCancellationRequested,
                    $"failed={collectionFinished.TestsFailed}, skipped={collectionFinished.TestsSkipped}, " +
                    $"notRun={collectionFinished.TestsNotRun}, canceled={cancellationToken.IsCancellationRequested}");
                if (completion.Output.Length != 0)
                    inner.OnMessage(new DiagnosticMessage { Message = completion.Output });
                if (completion.Failure is not null)
                    inner.OnMessage(TestCollectionCleanupFailure.FromException(completion.Failure,
                        collectionFinished.AssemblyUniqueID, collectionFinished.TestCollectionUniqueID));
            }
            switch (message)
            {
                case TestCaseFinished value:
                    (value.TestsFailed, value.TestsSkipped, value.TestsNotRun) = this.Counts(value, value.TestCaseUniqueID); break;
                case TestMethodFinished value:
                    (value.TestsFailed, value.TestsSkipped, value.TestsNotRun) = this.Counts(value, value.TestMethodUniqueID); break;
                case TestClassFinished value:
                    (value.TestsFailed, value.TestsSkipped, value.TestsNotRun) = this.Counts(value, value.TestClassUniqueID); break;
                case TestCollectionFinished value:
                    (value.TestsFailed, value.TestsSkipped, value.TestsNotRun) = this.Counts(value, value.TestCollectionUniqueID); break;
                case TestAssemblyFinished value:
                    (value.TestsFailed, value.TestsSkipped, value.TestsNotRun) = this.Counts(value, value.AssemblyUniqueID); break;
            }
            var continueRun = inner.OnMessage(message);
            return continueRun && !(convertedFailure && stopOnTestFailure);
        }
    }

    private (int Failed, int Skipped, int NotRun) Counts(IExecutionSummaryMetadata value, string? id) =>
        id is null ? (value.TestsFailed, value.TestsSkipped, value.TestsNotRun) :
        (value.TestsFailed + this.addedFailures.GetValueOrDefault(id),
            value.TestsSkipped - this.convertedSkips.GetValueOrDefault(id),
            value.TestsNotRun - this.convertedNotRun.GetValueOrDefault(id));
}
