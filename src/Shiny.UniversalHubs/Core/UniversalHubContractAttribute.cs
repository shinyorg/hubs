namespace Shiny.UniversalHubs;

/// <summary>
/// Marks a hub contract. Methods (Task, Task&lt;T&gt;, IAsyncEnumerable&lt;T&gt;) are called by clients and run on the host.
/// Events (Action or Action&lt;T1..T4&gt;) are pushed by the host to clients. Client calls - get/set properties of a
/// delegate type returning Task or Task&lt;T&gt;, eg. <c>Func&lt;string, Task&lt;bool&gt;&gt; Confirm { get; set; }</c> - are
/// called by the host and answered by the client's handler. The source generator emits the client proxy, and typed pushes
/// and client calls for hubs.
/// </summary>
[AttributeUsage(AttributeTargets.Interface, Inherited = false)]
public sealed class UniversalHubContractAttribute : Attribute
{
    /// <summary>
    /// Name of the generated client proxy class. Defaults to the interface name without its leading I, plus "Client".
    /// </summary>
    public string? ProxyName { get; set; }
}


/// <summary>
/// Writes this contract as one self-contained C# file - the interface, every data type it mentions (records, classes,
/// structs and enums declared in this project) and a JsonSerializerContext for them - for a client that can't reference
/// a shared contracts assembly (another repo, another team). Set the MSBuild property
/// <c>UniversalHubsContractsOutputPath</c> in the project and each build copies the file there,
/// <c>{Contract}.Contract.g.cs</c>; the client compiles it as is and gets its proxy from the generator. Types from
/// other assemblies (the BCL, packages) are referenced, not copied.
/// </summary>
[AttributeUsage(AttributeTargets.Interface, Inherited = false)]
public sealed class ExportHubContractAttribute : Attribute
{
    /// <summary>
    /// The namespace of the exported file - the contract's own unless set
    /// </summary>
    public string? Namespace { get; set; }
}
