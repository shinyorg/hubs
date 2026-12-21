using System;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Shiny.UniversalHubs.SourceGenerators;

enum ReturnKind
{
    Task,
    TaskOfT,
    AsyncEnumerable,
    OneWay          // void: nobody waits for it
}


/// <summary>
/// [HubDelivery] on a one-way call or event. <paramref name="Mode"/> is the enum member's name, <paramref name="Key"/> the
/// argument that tells one state from another, -1 for none.
/// </summary>
sealed record DeliveryModel(string Mode, int Key) : IEquatable<DeliveryModel>;


sealed record ParameterModel(string Name, string Type, bool IsCancellationToken) : IEquatable<ParameterModel>;

sealed record MethodModel(
    string Name,
    ReturnKind ReturnKind,
    string ReturnType,       // full return type as declared (Task<X>, IAsyncEnumerable<X>...)
    string? ResultType,      // X for Task<X> / IAsyncEnumerable<X>
    EquatableArray<ParameterModel> Parameters,
    DeliveryModel? Delivery  // null for Reliable
) : IEquatable<MethodModel>;

sealed record EventModel(
    string Name,
    string DelegateType,
    EquatableArray<string> ArgumentTypes,
    EquatableArray<string> ArgumentNames,
    DeliveryModel? Delivery
) : IEquatable<EventModel>;

/// <summary>
/// A host to client call with a result: a get/set delegate property on the contract (eg. Func&lt;string, Task&lt;bool&gt;&gt;)
/// that the client assigns and the host calls
/// </summary>
sealed record ClientCallModel(
    string Name,
    string DelegateType,
    ReturnKind ReturnKind,     // Task or TaskOfT
    string? ResultType,
    EquatableArray<string> ArgumentTypes,
    EquatableArray<string> ArgumentNames,
    bool HasCancellationToken  // the delegate's last parameter is a CancellationToken
) : IEquatable<ClientCallModel>;

sealed record ContractModel(
    string FullName,          // global::Ns.IGameHub
    string? Namespace,
    string Name,              // IGameHub
    string ProxyName,         // GameHubClient
    string PushExtensionsName,// GameHubPushExtensions
    bool IsPublic,
    bool IsLocal,
    bool HasReferencedPushExtensions, // an external contract whose own assembly already ships its public push extensions
    EquatableArray<MethodModel> Methods,
    EquatableArray<EventModel> Events,
    EquatableArray<ClientCallModel> ClientCalls,
    EquatableArray<DiagnosticInfo> Diagnostics
) : IEquatable<ContractModel>;

/// <param name="ReturnsTask">A one-way call's method is a Task the host awaits, rather than void</param>
/// <param name="Requires">What the method itself asks of its caller</param>
sealed record HubMethodBinding(string Name, bool PassCancellationToken, bool ReturnsTask, EquatableArray<RequirementModel> Requires) : IEquatable<HubMethodBinding>;

/// <summary>
/// A [HubRequires]
/// </summary>
sealed record RequirementModel(string? Permission, string? Role) : IEquatable<RequirementModel>;

/// <summary>
/// One constructor parameter, filled from the container. <paramref name="Default"/> is the expression to use when the
/// service isn't registered - null for a required one. <paramref name="Key"/> is a keyed service's key expression.
/// </summary>
sealed record ConstructorParameterModel(string Type, string? Key, string? Default) : IEquatable<ConstructorParameterModel>;

sealed record ConstructorModel(EquatableArray<ConstructorParameterModel> Parameters) : IEquatable<ConstructorModel>;

sealed record HubModel(
    string FullName,          // global::Ns.GameHub
    string? Namespace,
    string Name,
    string MetadataSafeName,  // Ns_GameHub
    bool IsPublic,
    ContractModel Contract,
    EquatableArray<HubMethodBinding> Bindings,
    EquatableArray<RequirementModel> Requires,       // of every method
    EquatableArray<ConstructorModel> Constructors,   // public ones, the most parameters first
    EquatableArray<DiagnosticInfo> Diagnostics
) : IEquatable<HubModel>;


/// <summary>
/// Locations are not equatable across compilations - capture what is needed to rebuild one
/// </summary>
sealed record DiagnosticInfo(
    string Id,
    string Message,
    string? FilePath,
    TextSpan Span,
    LinePositionSpan LineSpan
) : IEquatable<DiagnosticInfo>
{
    public static DiagnosticInfo Create(DiagnosticDescriptor descriptor, Location? location, params object[] args)
    {
        var message = string.Format(descriptor.MessageFormat.ToString(), args);
        var lineSpan = location?.GetLineSpan();
        return new DiagnosticInfo(
            descriptor.Id,
            message,
            location?.IsInSource == true ? location.SourceTree?.FilePath : null,
            location?.SourceSpan ?? default,
            lineSpan?.Span ?? default
        );
    }

    public Diagnostic ToDiagnostic()
    {
        var descriptor = Diagnostics.ById(this.Id);
        var location = this.FilePath == null ? Location.None : Location.Create(this.FilePath, this.Span, this.LineSpan);
        return Diagnostic.Create(descriptor, location, this.Message);
    }
}
