namespace Phantom.Workspaces.Tests;

public abstract class MainGuiTest : IAsyncLifetime
{
    private readonly List<IAsyncDisposable> ownedServices = [];

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    internal static MainGuiTest CurrentOwner()
        => TestContext.Current.TestClassInstance as MainGuiTest
            ?? throw new InvalidOperationException(
                "Default GUI services require an executing MainGuiTest instance, not a constructor or shared fixture.");

    internal void Own(IAsyncDisposable services) => this.ownedServices.Add(services);

    public virtual async ValueTask DisposeAsync()
    {
        List<Exception> failures = [];
        foreach (var services in this.ownedServices.AsEnumerable().Reverse())
        {
            try
            {
                await services.DisposeAsync();
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }
        }
        this.ownedServices.Clear();
        if (failures.Count > 0)
            throw new AggregateException("Test-owned GUI service cleanup failed.", failures);
    }
}
