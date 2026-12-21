using Microsoft.Extensions.DependencyInjection;
using Shiny.UniversalHubs;

namespace Shiny.UniversalHubs.Tests;

[UniversalHubContract]
public interface IBuiltHub
{
    Task<string> Describe();
}

public sealed class BuiltDependency(string name)
{
    public string Name => name;
}

public class BuiltHub : UniversalHub<IBuiltHub>
{
    readonly string description;

    public BuiltHub(BuiltDependency dependency, [FromKeyedServices("k")] BuiltDependency keyed, IEnumerable<BuiltDependency> all, Uri? missing = null, int size = 7)
        => this.description = $"{dependency.Name},{keyed.Name},{all.Count()},{missing?.ToString() ?? "none"},{size}";

    public BuiltHub(BuiltDependency dependency, Uri notRegistered, Version alsoNot, Random orThis, TimeProvider norThis, IBuiltHub never) => this.description = "wrong";

    public BuiltHub() => this.description = "empty";

    public Task<string> Describe() => Task.FromResult(this.description);
}

/// <summary>
/// Hubs are constructed by their generated dispatcher, not by the container
/// </summary>
public class HubConstructionTests
{
    [Fact]
    public async Task TheLongestConstructorTheContainerCanFillIsUsed()
    {
        await using var services = new ServiceCollection()
            .AddSingleton(new BuiltDependency("a"))
            .AddKeyedSingleton("k", new BuiltDependency("b"))
            .BuildServiceProvider();

        Assert.Equal("a,b,1,none,7", await HubDispatchers.Create<BuiltHub>(services).Describe());
    }


    [Fact]
    public async Task WithNothingRegisteredTheEmptyConstructorIsUsed()
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        Assert.Equal("empty", await HubDispatchers.Create<BuiltHub>(services).Describe());
    }


    [Fact]
    public void AddHubRegistersTheGeneratedConstructorCall()
    {
        var registered = new ServiceCollection().AddUniversalServer(s => s.AddHub<BuiltHub>("built", h => h.UseHttp()));
        var hub = registered.Single(x => x.ServiceType == typeof(BuiltHub));
        Assert.NotNull(hub.ImplementationFactory);
        Assert.Null(hub.ImplementationType);
    }

}
