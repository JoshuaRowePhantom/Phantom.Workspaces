using System.Collections.Concurrent;
using System.Diagnostics;
using Phantom.Workspaces.Data;
using Phantom.Workspaces.Data.Offline;

namespace Phantom.Workspaces.Tests;

public sealed class RepositoryStartupDiagnosticsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SchemaPopulation_EmitsNestedStageTimingsWithoutEntityPayloads(bool foreignPopulation)
    {
        using var observation = new StartupObservation();

        if (foreignPopulation) await EmitForeignPopulationAsync();
        var errors = await new SchemaPopulator(new InMemoryDataAccessLayer()).Populate();

        Assert.Empty(errors);
        var activities = observation.Stopped;
        var population = Assert.Single(activities, activity => activity.OperationName == "schema-population");
        foreach (var stage in new[] { "schema-load-embedded-resources", "schema-read-concurrency-tags", "schema-update" })
        {
            var activity = Assert.Single(activities, activity => activity.OperationName == stage);
            Assert.Equal(population.SpanId, activity.ParentSpanId);
            Assert.True(activity.Duration >= TimeSpan.Zero);
            Assert.Empty(activity.Tags);
            Assert.True(activities.IndexOf(activity) < activities.IndexOf(population));
        }
    }

    [Fact]
    public void UnsubscribedStartupTracing_DoesNotChangeExistingActivityContext()
    {
        using var parent = new Activity("test-parent").Start();
        var previous = Activity.Current;
        using (RepositoryStartupDiagnostics.Start("repository-initialization"))
        {
            Assert.Same(previous, Activity.Current);
        }
        Assert.Same(previous, Activity.Current);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SchemaValidation_EmitsCountsAndNestedStageTimingsWithoutEntityPayloads(bool foreignPopulation)
    {
        using var observation = new StartupObservation();

        if (foreignPopulation) await EmitForeignPopulationAsync();
        var errors = await new SchemaPopulator(
            new SchemaValidatingDataAccessLayer(new InMemoryDataAccessLayer())).Populate();

        Assert.Empty(errors);
        var activities = observation.Stopped;
        var validation = Assert.Single(activities, activity => activity.OperationName == "schema-validation");
        Assert.Equal(Assert.Single(activities, activity => activity.OperationName == "schema-update").SpanId,
            validation.ParentSpanId);
        var allowedTags = new[]
        {
            "schema.composition.build_count", "schema.composition.cache_hit_count", "schema.evaluation.count",
        };
        Assert.Equal(allowedTags.Order(), validation.TagObjects.Select(tag => tag.Key).Order());
        Assert.All(validation.TagObjects, tag => Assert.True(Assert.IsType<int>(tag.Value) > 0));
        var stages = activities.Where(activity =>
            activity.OperationName is "schema-composition-build" or "schema-evaluation").ToArray();
        Assert.NotEmpty(stages);
        Assert.All(stages, activity =>
        {
            Assert.Equal(validation.SpanId, activity.ParentSpanId);
            Assert.True(activity.Duration >= TimeSpan.Zero);
            Assert.Empty(activity.TagObjects);
            Assert.Empty(activity.Events);
            Assert.Empty(activity.Baggage);
        });
        Assert.All(activities.Where(activity => activity != validation),
            activity => Assert.Empty(activity.TagObjects));
    }

    private static async Task EmitForeignPopulationAsync()
    {
        using var foreign = StartTrace("foreign-schema-test");
        Assert.Empty(await new SchemaPopulator(
            new SchemaValidatingDataAccessLayer(new InMemoryDataAccessLayer())).Populate());
    }

    private static Activity StartTrace(string name)
        => new Activity(name)
            .SetIdFormat(ActivityIdFormat.W3C)
            .SetParentId(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.None)
            .Start();

    private sealed class StartupObservation : IDisposable
    {
        private readonly Activity root = StartTrace("owned-schema-test");
        private readonly ConcurrentQueue<Activity> stopped = new();
        private readonly ActivityListener listener;

        internal StartupObservation()
        {
            this.listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == RepositoryStartupDiagnostics.SourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = activity =>
                {
                    if (activity.TraceId == this.root.TraceId) this.stopped.Enqueue(activity);
                },
            };
            ActivitySource.AddActivityListener(this.listener);
        }

        internal List<Activity> Stopped => this.stopped.ToList();

        public void Dispose()
        {
            this.listener.Dispose();
            this.root.Dispose();
        }
    }
}
