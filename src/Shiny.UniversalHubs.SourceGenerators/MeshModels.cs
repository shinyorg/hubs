using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace Shiny.UniversalHubs.SourceGenerators;

/// <param name="Method">Its name, parameters and result</param>
/// <param name="CanBroadcast">Not [MeshDirect], and nothing only one node can take or answer</param>
/// <param name="MaxHops">0 for the mesh's own limit</param>
/// <param name="CatchUp">Kept for nodes that link up later</param>
sealed record MeshMethodModel(MethodModel Method, bool CanBroadcast, int MaxHops, bool CatchUp) : IEquatable<MeshMethodModel>
{
    /// <summary>
    /// It carries a file or media, or answers, so the caller waits for the method rather than for the message's arrival
    /// </summary>
    public bool IsCall => this.Method.ReturnKind == ReturnKind.TaskOfT || this.Method.Parameters.Any(x => LaneTypes.IsLane(x.Type));
}

sealed record MeshContractModel(
    string FullName,          // global::Ns.IChat
    string? Namespace,
    string Name,              // IChat
    string ProxyName,         // ChatMeshClient
    string ExtensionsName,    // ChatMeshExtensions
    bool IsPublic,
    bool IsLocal,
    bool HasReferencedProxy,  // an external contract whose own assembly already has these
    EquatableArray<MeshMethodModel> Methods,
    EquatableArray<DiagnosticInfo> Diagnostics
) : IEquatable<MeshContractModel>;

sealed record MeshNodeModel(
    string FullName,          // global::Ns.ChatNode
    string MetadataSafeName,  // Ns_ChatNode
    MeshContractModel Contract,
    EquatableArray<HubMethodBinding> Bindings,
    EquatableArray<ConstructorModel> Constructors,
    EquatableArray<DiagnosticInfo> Diagnostics
) : IEquatable<MeshNodeModel>;


static partial class ModelBuilder
{
    public const string MeshAttributeName = "Shiny.UniversalHubs.MeshContractAttribute";
    const string MeshDirectName = "Shiny.UniversalHubs.MeshDirectAttribute";
    const string MeshBroadcastName = "Shiny.UniversalHubs.MeshBroadcastAttribute";
    const string MeshNodeBase = "global::Shiny.UniversalHubs.MeshNode<TContract>";

    // members the generated proxies and extensions call, or MeshNode<T> has
    static readonly string[] ReservedMeshMembers = ["CreateArguments", "SendCore", "CallCore", "CallVoidCore", "CallFileCore", "CallMediaCore", "RegisterMeshProxy", "Context", "Mesh", "Sender", "All", "Node"];


    public static MeshContractModel BuildMeshContract(INamedTypeSymbol iface, bool isLocal)
    {
        var diagnostics = new List<DiagnosticInfo>();
        var methods = new List<MeshMethodModel>();
        var location = iface.Locations.FirstOrDefault();
        var members = new[] { iface }.Concat(iface.AllInterfaces).SelectMany(x => x.GetMembers()).Where(x => !x.IsStatic).ToList();

        if (IsGeneric(iface))
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.GenericContract, location, $"'{iface.ToDisplayString()}' is generic - mesh contracts must be non-generic interfaces (declared outside generic types)"));

        foreach (var other in members.Where(x => x is IPropertySymbol or IEventSymbol))
        {
            diagnostics.Add(DiagnosticInfo.Create(
                Diagnostics.UnsupportedMeshMember,
                other.Locations.FirstOrDefault() ?? location,
                $"'{iface.Name}.{other.Name}' isn't a method - a mesh has no host or client side, so every node calls the others' methods and there are no events or client calls"
            ));
        }

        foreach (var method in members.OfType<IMethodSymbol>().Where(x => x.MethodKind == MethodKind.Ordinary))
        {
            var model = BuildMeshMethod(method, iface, diagnostics);
            if (model != null)
                methods.Add(model);
        }

        foreach (var group in methods.GroupBy(x => x.Method.Name).Where(x => x.Count() > 1))
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.OverloadedMethod, location, $"'{iface.Name}.{group.Key}' is overloaded - mesh methods are called by name so each name must be unique"));

        var baseName = iface.Name.Length > 1 && iface.Name[0] == 'I' && char.IsUpper(iface.Name[1]) ? iface.Name.Substring(1) : iface.Name;
        var proxyName = baseName + "MeshClient";
        var reserved = new[] { proxyName }.Concat(ReservedMeshMembers).ToList();
        foreach (var name in methods.Select(x => x.Method.Name).Distinct().Where(x => reserved.Contains(x)))
        {
            diagnostics.Add(DiagnosticInfo.Create(
                Diagnostics.ReservedMemberName,
                location,
                $"'{iface.Name}.{name}' collides with a member of MeshNode or the generated proxy {proxyName} - rename it (reserved: {string.Join(", ", reserved)})"
            ));
        }

        var ns = iface.ContainingNamespace.IsGlobalNamespace ? null : iface.ContainingNamespace.ToDisplayString();
        var known = isLocal ? null : iface.ContainingAssembly?.GetTypeByMetadataName((ns == null ? "" : ns + ".") + proxyName);
        return new MeshContractModel(
            iface.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            ns,
            iface.Name,
            proxyName,
            baseName + "MeshExtensions",
            IsEffectivelyPublic(iface),
            isLocal,
            known?.DeclaredAccessibility == Accessibility.Public,
            methods.ToArray(),
            diagnostics.ToArray()
        );
    }


    static MeshMethodModel? BuildMeshMethod(IMethodSymbol method, INamedTypeSymbol iface, List<DiagnosticInfo> diagnostics)
    {
        var location = method.Locations.FirstOrDefault() ?? iface.Locations.FirstOrDefault();
        var signature = $"{iface.Name}.{method.Name}";
        var attributes = method.GetAttributes();

        var before = diagnostics.Count;
        var model = BuildMethod(method, iface, diagnostics);
        if (model == null || diagnostics.Count > before)
            return null;

        var problem = 0 switch
        {
            _ when model.ReturnKind is ReturnKind.OneWay => "returns void - return Task: it is done once the node has the message, or a broadcast is on its way",
            _ when model.ReturnKind is ReturnKind.AsyncEnumerable => "returns a stream, which a mesh doesn't carry - return a HubFile or HubMedia, or send the items as messages",
            _ when method.Parameters.Any(x => LaneTypes.IsStream(x.Type)) => "takes a stream, which a mesh doesn't carry - send a HubFile or HubMedia, or the items as messages",
            _ => null
        };
        if (problem != null)
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.UnsupportedMeshMember, location, $"'{signature}' {problem}"));
            return null;
        }

        var isDirect = attributes.Any(x => x.AttributeClass?.ToDisplayString() == MeshDirectName);
        var result = new MeshMethodModel(model, true, 0, true);
        result = result with { CanBroadcast = !isDirect && !result.IsCall };

        var broadcast = attributes.FirstOrDefault(x => x.AttributeClass?.ToDisplayString() == MeshBroadcastName);
        if (broadcast == null)
            return result;

        var hops = broadcast.NamedArguments.Where(x => x.Key == "MaxHops").Select(x => x.Value.Value as int?).FirstOrDefault();
        var catchUp = broadcast.NamedArguments.Where(x => x.Key == "CatchUp").Select(x => x.Value.Value as bool?).FirstOrDefault() ?? true;
        var misuse = 0 switch
        {
            _ when isDirect => "is [MeshDirect], so it is never broadcast - take one of the two away",
            _ when !result.CanBroadcast => "returns a value or carries a file or media, so it only goes to one node - take [MeshBroadcast] away",
            _ when hops is < 1 or > 255 => $"has MaxHops = {hops} - it goes from 1 to 255",
            _ => null
        };
        if (misuse != null)
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidMeshBroadcast, location, $"'{signature}' {misuse}"));
            return null;
        }
        return result with { MaxHops = hops ?? 0, CatchUp = catchUp };
    }


    /// <summary>
    /// A class derived from MeshNode&lt;TContract&gt; - null for any other
    /// </summary>
    public static MeshNodeModel? BuildMeshNode(INamedTypeSymbol node, Compilation compilation)
    {
        if (node.IsAbstract || node.IsGenericType || node.TypeKind != TypeKind.Class)
            return null;

        INamedTypeSymbol? contract = null;
        for (var t = node.BaseType; t != null && contract == null; t = t.BaseType)
        {
            if (t.IsGenericType && t.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == MeshNodeBase)
                contract = t.TypeArguments[0] as INamedTypeSymbol;
        }
        if (contract == null)
            return null;

        var diagnostics = new List<DiagnosticInfo>();
        if (contract.TypeKind != TypeKind.Interface || !contract.GetAttributes().Any(x => x.AttributeClass?.ToDisplayString() == MeshAttributeName))
        {
            diagnostics.Add(DiagnosticInfo.Create(
                Diagnostics.ContractNotMarked,
                node.Locations.FirstOrDefault(),
                $"'{node.Name}' derives from MeshNode<{contract.Name}> but {contract.Name} is not an interface marked [MeshContract]"
            ));
        }

        var isLocal = SymbolEqualityComparer.Default.Equals(contract.ContainingAssembly, compilation.Assembly);
        return new MeshNodeModel(
            node.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            node.ToDisplayString().Replace('.', '_').Replace('+', '_'),
            BuildMeshContract(contract, isLocal),
            Bind(node, contract, diagnostics).ToArray(),
            BuildConstructors(node),
            diagnostics.ToArray()
        );
    }
}
