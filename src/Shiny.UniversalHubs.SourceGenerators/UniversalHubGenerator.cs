using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Shiny.UniversalHubs.SourceGenerators;

[Generator(LanguageNames.CSharp)]
public sealed class UniversalHubGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var references = context.CompilationProvider.Select(static (c, _) => new ReferenceInfo(
            c.GetTypeByMetadataName(ModelBuilder.ClientBaseName) != null,
            c.GetTypeByMetadataName(ModelBuilder.HubBaseName) != null,
            c.GetTypeByMetadataName(ModelBuilder.ClientBaseName) == null
                ? System.Array.Empty<ContractModel>()
                : ModelBuilder.FindReferencedContracts(c)
                    .Select(x => (Symbol: x, Model: ModelBuilder.BuildContract(x, false)))
                    // a contracts library gets its own proxies now that every project referencing the package can - use those
                    .Where(x => x.Symbol.ContainingAssembly.GetTypeByMetadataName(
                        (x.Model.Namespace == null ? "" : x.Model.Namespace + ".") + x.Model.ProxyName) == null)
                    .Select(x => x.Model)
                    .ToArray()
        ));

        var contracts = context.SyntaxProvider.ForAttributeWithMetadataName(
            ModelBuilder.AttributeName,
            static (node, _) => node is InterfaceDeclarationSyntax,
            static (ctx, _) => ModelBuilder.BuildContract((INamedTypeSymbol)ctx.TargetSymbol, true)
        );

        // [ExportHubContract] - the contract as one self-contained file, behind a guard the build target strips
        var exports = context.SyntaxProvider.ForAttributeWithMetadataName(
            ContractExporter.AttributeName,
            static (node, _) => node is InterfaceDeclarationSyntax,
            static (ctx, _) => ContractExporter.Export((INamedTypeSymbol)ctx.TargetSymbol, ctx.Attributes[0], ctx.SemanticModel.Compilation)
        );
        context.RegisterSourceOutput(exports, static (spc, export) =>
        {
            foreach (var d in export.Diagnostics)
                spc.ReportDiagnostic(d.ToDiagnostic());

            spc.AddSource(export.HintName, export.Source);
        });

        var hubs = context.SyntaxProvider.CreateSyntaxProvider(
            static (node, _) => node is ClassDeclarationSyntax { BaseList: not null },
            static (ctx, _) => ctx.SemanticModel.GetDeclaredSymbol((ClassDeclarationSyntax)ctx.Node) is INamedTypeSymbol symbol
                ? ModelBuilder.BuildHub(symbol, ctx.SemanticModel.Compilation)
                : null
        ).Where(static x => x != null);

        // local contracts - proxies (client referenced) and push senders (host referenced)
        context.RegisterSourceOutput(contracts.Combine(references), static (spc, pair) =>
        {
            var (contract, refs) = pair;
            foreach (var d in contract.Diagnostics)
                spc.ReportDiagnostic(d.ToDiagnostic());

            if (contract.Diagnostics.Count > 0)
                return;

            if (refs.HasClient)
                spc.AddSource(HintName(contract.Namespace, contract.ProxyName), Emitter.ClientProxy(contract));

            if (refs.HasHost)
                spc.AddSource(HintName(contract.Namespace, contract.PushExtensionsName), Emitter.PushExtensions(contract));
        });

        // contracts declared in referenced assemblies get internal proxies
        context.RegisterSourceOutput(references, static (spc, refs) =>
        {
            if (!refs.HasClient)
                return;

            foreach (var contract in refs.ExternalContracts.Where(x => x.Diagnostics.Count == 0))
                spc.AddSource(HintName(contract.Namespace, contract.ProxyName), Emitter.ClientProxy(contract));
        });

        // mesh contracts - what one node, and every node, can be called with
        var meshContracts = context.SyntaxProvider.ForAttributeWithMetadataName(
            ModelBuilder.MeshAttributeName,
            static (node, _) => node is InterfaceDeclarationSyntax,
            static (ctx, _) => ModelBuilder.BuildMeshContract((INamedTypeSymbol)ctx.TargetSymbol, true)
        );
        context.RegisterSourceOutput(meshContracts, static (spc, contract) =>
        {
            foreach (var d in contract.Diagnostics)
                spc.ReportDiagnostic(d.ToDiagnostic());

            if (contract.Diagnostics.Count == 0)
                spc.AddSource(HintName(contract.Namespace, contract.ProxyName), Emitter.MeshClient(contract));
        });

        // mesh nodes - dispatchers, and the proxies of a contract whose own assembly has none
        var meshNodes = context.SyntaxProvider.CreateSyntaxProvider(
            static (node, _) => node is ClassDeclarationSyntax { BaseList: not null },
            static (ctx, _) => ctx.SemanticModel.GetDeclaredSymbol((ClassDeclarationSyntax)ctx.Node) is INamedTypeSymbol symbol
                ? ModelBuilder.BuildMeshNode(symbol, ctx.SemanticModel.Compilation)
                : null
        ).Where(static x => x != null);
        context.RegisterSourceOutput(meshNodes.Collect(), static (spc, all) =>
        {
            var external = new HashSet<string>();
            foreach (var node in all.Distinct())
            {
                foreach (var d in node!.Diagnostics)
                    spc.ReportDiagnostic(d.ToDiagnostic());

                if (node.Diagnostics.Count == 0 && node.Contract.Diagnostics.Count == 0)
                {
                    spc.AddSource(HintName("Shiny.UniversalHubs.Generated", node.MetadataSafeName + "_MeshDispatcher"), Emitter.MeshDispatcher(node));
                    if (!node.Contract.IsLocal && !node.Contract.HasReferencedProxy && external.Add(node.Contract.FullName))
                        spc.AddSource(HintName(node.Contract.Namespace, node.Contract.ProxyName), Emitter.MeshClient(node.Contract));
                }
            }
        });

        // [HubRequires] where it would be ignored
        var requirements = context.SyntaxProvider.ForAttributeWithMetadataName(
            ModelBuilder.RequiresAttributeName,
            static (_, _) => true,
            static (ctx, ct) => ModelBuilder.CheckRequirement(ctx.TargetSymbol, ct)
        );
        context.RegisterSourceOutput(requirements, static (spc, diagnostics) =>
        {
            foreach (var d in diagnostics)
                spc.ReportDiagnostic(d.ToDiagnostic());
        });

        // hubs - dispatchers, IHubContext<THub>.Clients, and push senders for external contracts
        context.RegisterSourceOutput(hubs.Collect(), static (spc, all) =>
        {
            var externalPushes = new HashSet<string>();
            foreach (var hub in all.Distinct())
            {
                foreach (var d in hub!.Diagnostics)
                    spc.ReportDiagnostic(d.ToDiagnostic());

                if (hub.Diagnostics.Count == 0 && hub.Contract.Diagnostics.Count == 0)
                {
                    spc.AddSource(HintName("Shiny.UniversalHubs.Generated", hub.MetadataSafeName + "_HubDispatcher"), Emitter.HubDispatcher(hub));

                    // a contracts library that references the core ships its own public push extensions - a second internal copy makes every call ambiguous
                    if (!hub.Contract.IsLocal && !hub.Contract.HasReferencedPushExtensions && externalPushes.Add(hub.Contract.FullName))
                        spc.AddSource(HintName(hub.Contract.Namespace, hub.Contract.PushExtensionsName), Emitter.PushExtensions(hub.Contract));
                }
            }
        });
    }


    static string HintName(string? ns, string name) => $"{(ns == null ? "" : ns + ".")}{name}.g.cs";
}


sealed record ReferenceInfo(bool HasClient, bool HasHost, EquatableArray<ContractModel> ExternalContracts);
