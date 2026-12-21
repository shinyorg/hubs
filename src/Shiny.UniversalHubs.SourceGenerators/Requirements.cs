using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;

namespace Shiny.UniversalHubs.SourceGenerators;

/// <summary>
/// [HubRequires]: what a hub and its methods ask of their callers. One that would do nothing is an error, as whoever wrote it
/// counts on it.
/// </summary>
static partial class ModelBuilder
{
    public const string RequiresAttributeName = "Shiny.UniversalHubs.HubRequiresAttribute";
    const string HubBase = "global::Shiny.UniversalHubs.UniversalHub<TContract>";


    static IEnumerable<RequirementModel> Requirements(ISymbol symbol) => symbol
        .GetAttributes()
        .Where(x => x.AttributeClass?.ToDisplayString() == RequiresAttributeName)
        .Select(x => new RequirementModel(
            x.ConstructorArguments.FirstOrDefault().Value as string,
            x.NamedArguments.Where(n => n.Key == "Role").Select(n => n.Value.Value as string).FirstOrDefault()
        ));


    static EquatableArray<RequirementModel> HubRequirements(INamedTypeSymbol hub) => Bases(hub).SelectMany(Requirements).Distinct().ToArray();

    /// <summary>
    /// Those of every method of that name, overridden and overloaded ones too: what a client calls is never more open than
    /// what someone marked
    /// </summary>
    static EquatableArray<RequirementModel> MethodRequirements(INamedTypeSymbol hub, string method)
        => Bases(hub).SelectMany(x => x.GetMembers(method)).SelectMany(Requirements).Distinct().ToArray();


    static IEnumerable<INamedTypeSymbol> Bases(INamedTypeSymbol type)
    {
        for (var t = type; t != null; t = t.BaseType)
            yield return t;
    }


    public static EquatableArray<DiagnosticInfo> CheckRequirement(ISymbol symbol, CancellationToken cancellationToken)
    {
        var type = symbol as INamedTypeSymbol ?? symbol.ContainingType;
        var name = symbol is INamedTypeSymbol ? type.Name : $"{type.Name}.{symbol.Name}";
        var contract = Bases(type)
            .Where(x => x.IsGenericType && x.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == HubBase)
            .Select(x => x.TypeArguments[0])
            .FirstOrDefault();

        string? problem = null;
        if (type.TypeKind == TypeKind.Interface)
            problem = "is a contract, which clients have too - put [HubRequires] on the hub class or its method";
        else if (contract == null)
            problem = "isn't part of a UniversalHub<TContract>, so nothing checks its [HubRequires]";
        else if (symbol is IMethodSymbol method && !IsCalledByClients(method, contract))
            problem = $"isn't a public method of {contract.Name}, so no client calls it and nothing checks its [HubRequires]";
        else if (Requirements(symbol).Any(x => string.IsNullOrWhiteSpace(x.Permission) && string.IsNullOrWhiteSpace(x.Role)))
            problem = "has a [HubRequires] that doesn't say what is required - give it a permission or a Role";

        cancellationToken.ThrowIfCancellationRequested();
        return problem == null
            ? new EquatableArray<DiagnosticInfo>([])
            : new[] { DiagnosticInfo.Create(Diagnostics.InvalidRequirement, symbol.Locations.FirstOrDefault(), $"'{name}' {problem}") };
    }


    // the contract of an abstract base may still be open: whether the method is in it shows in the hub that closes it
    static bool IsCalledByClients(IMethodSymbol method, ITypeSymbol contract)
        => method.DeclaredAccessibility == Accessibility.Public
           && (contract.TypeKind == TypeKind.TypeParameter || new[] { contract }.Concat(contract.AllInterfaces).Any(x => x.GetMembers(method.Name).OfType<IMethodSymbol>().Any()));
}
