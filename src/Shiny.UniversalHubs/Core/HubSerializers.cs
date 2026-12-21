using System.Collections.Frozen;

namespace Shiny.UniversalHubs;

/// <summary>
/// The serializers one side can use on each transport, best first: the transport's own, then the hub's, the app's and JSON.
/// The client offers its list in the handshake and the host picks the first it has too, so JSON is what two sides that
/// share nothing else end up with.
/// </summary>
internal sealed class HubSerializers
{
    readonly IReadOnlyList<IHubSerializer> shared;
    readonly FrozenDictionary<Type, IReadOnlyList<IHubSerializer>> byTransport;


    public HubSerializers(IEnumerable<IHubSerializer?> shared, IReadOnlyDictionary<Type, IHubSerializer>? byTransport = null)
    {
        this.shared = Distinct(shared);
        this.byTransport = (byTransport ?? new Dictionary<Type, IHubSerializer>())
            .ToFrozenDictionary(x => x.Key, x => Distinct([x.Value, .. this.shared]));
    }


    /// <summary>
    /// What a transport may use, best first - null is a channel outside the universal host
    /// </summary>
    public IReadOnlyList<IHubSerializer> For(Type? transport)
        => transport != null && this.byTransport.TryGetValue(transport, out var own) ? own : this.shared;


    public static IHubSerializer? Find(IReadOnlyList<IHubSerializer> serializers, string name)
        => serializers.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));


    // a name is a format: two with the same name read each other, so the first is enough
    static IReadOnlyList<IHubSerializer> Distinct(IEnumerable<IHubSerializer?> serializers)
        => serializers.OfType<IHubSerializer>().DistinctBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
}
