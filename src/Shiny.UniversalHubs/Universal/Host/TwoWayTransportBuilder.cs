namespace Shiny.UniversalHubs;

/// <summary>
/// Something that hosts a hub and connects to others' over the same transports - a mesh. Each transport package has one
/// call that covers both (<c>mesh.UseHttp().UseBluetoothLE()</c>), written as an extension of this:
/// <code>
/// public static T UseCarrierPigeon&lt;T&gt;(this T builder) where T : class, ITwoWayTransportBuilder
/// {
///     builder.AddTransport(hub => hub.UseCarrierPigeon(), client => client.UseCarrierPigeon());
///     return builder;
/// }
/// </code>
/// </summary>
public interface ITwoWayTransportBuilder
{
    /// <summary>
    /// What a transport names itself after, unless told otherwise: its mDNS service type, its UUIDs
    /// </summary>
    string Name { get; }

    /// <summary>
    /// For what a transport sets up once for every hub
    /// </summary>
    UniversalServerBuilder Server { get; }

    /// <summary>
    /// Adds both halves of a transport. The order they are added in is the order they are tried in.
    /// </summary>
    void AddTransport(Action<UniversalHubBuilder> host, Action<UniversalHubClientOptions> client);
}
