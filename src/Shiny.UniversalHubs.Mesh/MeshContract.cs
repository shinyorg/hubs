namespace Shiny.UniversalHubs;

/// <summary>
/// Marks a mesh contract: what every node of a mesh can call on any other. There is no host or client side.
/// <code>
/// [MeshContract]
/// public interface IChat
/// {
///     Task Post(string text);
///     [MeshDirect] Task Note(string text);
///     Task&lt;Pong&gt; Ping();
///     Task Photo(HubFile photo);
/// }
/// </code>
/// Methods return Task or Task&lt;T&gt;. One that returns a value, or takes a <see cref="HubFile"/> or <see cref="HubMedia"/>, goes
/// to one node; the others can also be broadcast (<c>mesh.All&lt;IChat&gt;().Post("Hi")</c>). Methods travel by name, so
/// renaming one breaks nodes with an older version of the app.
/// The source generator reads this; nothing does at runtime.
/// </summary>
[AttributeUsage(AttributeTargets.Interface, Inherited = false)]
public sealed class MeshContractAttribute : Attribute;


/// <summary>
/// This method only goes to one node: broadcasting it doesn't compile, and a node ignores a broadcast of it. What goes to one
/// node is encrypted, a broadcast isn't.
/// </summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class MeshDirectAttribute : Attribute;


/// <summary>
/// How a method travels when it is broadcast. A method with one of these settings changed keeps its own order, apart from the
/// author's other broadcasts.
/// </summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class MeshBroadcastAttribute : Attribute
{
    /// <summary>
    /// How many links it may cross, 1 to 255 - <see cref="MeshOptions.DefaultTtl"/> unless set
    /// </summary>
    public int MaxHops { get; set; }

    /// <summary>
    /// Whether nodes that link up later still get it. Turn it off for what is only true for a moment ("typing"): then no node
    /// stores it.
    /// </summary>
    public bool CatchUp { get; set; } = true;
}
