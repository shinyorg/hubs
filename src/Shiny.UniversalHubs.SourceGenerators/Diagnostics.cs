using Microsoft.CodeAnalysis;

namespace Shiny.UniversalHubs.SourceGenerators;

static class Diagnostics
{
    const string Category = "Shiny.UniversalHubs";

    // every descriptor takes the fully formatted message as {0} so DiagnosticInfo can rebuild it
    public static readonly DiagnosticDescriptor HubMethodMismatch = new(
        "SUH001", "Hub does not implement contract method", "{0}", Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor UnsupportedReturnType = new(
        "SUH002", "Unsupported hub method return type", "{0}", Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor OverloadedMethod = new(
        "SUH003", "Hub methods cannot be overloaded", "{0}", Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor UnsupportedEvent = new(
        "SUH004", "Unsupported hub event", "{0}", Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor ContractNotMarked = new(
        "SUH005", "Hub contract is not marked [UniversalHubContract]", "{0}", Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor UnsupportedParameter = new(
        "SUH006", "Unsupported hub method signature", "{0}", Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor UnsupportedContractMember = new(
        "SUH007", "Unsupported hub contract member", "{0}", Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor GenericContract = new(
        "SUH008", "Hub contracts cannot be generic", "{0}", Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor ReservedMemberName = new(
        "SUH009", "Hub contract member name collides with the generated proxy", "{0}", Category, DiagnosticSeverity.Error, true);


    public static readonly DiagnosticDescriptor UnsupportedClientCall = new(
        "SUH010", "Unsupported client call", "{0}", Category, DiagnosticSeverity.Error, true);


    public static readonly DiagnosticDescriptor ContractTypeNotExported = new(
        "SUH011", "Type left out of the exported contract", "{0}", Category, DiagnosticSeverity.Warning, true);


    public static readonly DiagnosticDescriptor InvalidDelivery = new(
        "SUH012", "[HubDelivery] can't be used like this", "{0}", Category, DiagnosticSeverity.Error, true);


    public static readonly DiagnosticDescriptor InvalidLane = new(
        "SUH013", "Files, media and streams can't be used like this", "{0}", Category, DiagnosticSeverity.Error, true);


    public static readonly DiagnosticDescriptor UnsupportedMeshMember = new(
        "SUH014", "Unsupported in a mesh contract", "{0}", Category, DiagnosticSeverity.Error, true);


    public static readonly DiagnosticDescriptor InvalidMeshBroadcast = new(
        "SUH015", "[MeshBroadcast] can't be used like this", "{0}", Category, DiagnosticSeverity.Error, true);


    public static readonly DiagnosticDescriptor InvalidRequirement = new(
        "SUH016", "[HubRequires] has no effect here", "{0}", Category, DiagnosticSeverity.Error, true);


    public static DiagnosticDescriptor ById(string id) => id switch
    {
        "SUH001" => HubMethodMismatch,
        "SUH002" => UnsupportedReturnType,
        "SUH003" => OverloadedMethod,
        "SUH004" => UnsupportedEvent,
        "SUH005" => ContractNotMarked,
        "SUH007" => UnsupportedContractMember,
        "SUH008" => GenericContract,
        "SUH009" => ReservedMemberName,
        "SUH010" => UnsupportedClientCall,
        "SUH011" => ContractTypeNotExported,
        "SUH012" => InvalidDelivery,
        "SUH013" => InvalidLane,
        "SUH014" => UnsupportedMeshMember,
        "SUH015" => InvalidMeshBroadcast,
        "SUH016" => InvalidRequirement,
        _ => UnsupportedParameter
    };
}
