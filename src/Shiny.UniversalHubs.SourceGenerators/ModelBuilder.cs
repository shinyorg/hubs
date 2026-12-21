using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Shiny.UniversalHubs.SourceGenerators;

static partial class ModelBuilder
{
    public const string AttributeName = "Shiny.UniversalHubs.UniversalHubContractAttribute";
    public const string DeliveryAttributeName = "Shiny.UniversalHubs.HubDeliveryAttribute";
    public const string HubBaseName = "Shiny.UniversalHubs.UniversalHub`1";
    public const string ClientBaseName = "Shiny.UniversalHubs.HubProxy";

    static readonly SymbolDisplayFormat TypeFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);


    public static ContractModel BuildContract(INamedTypeSymbol iface, bool isLocal)
    {
        var diagnostics = new List<DiagnosticInfo>();
        var methods = new List<MethodModel>();
        var events = new List<EventModel>();
        var clientCalls = new List<ClientCallModel>();
        var location = iface.Locations.FirstOrDefault();

        var members = new[] { iface }.Concat(iface.AllInterfaces).SelectMany(x => x.GetMembers()).ToList();

        if (IsGeneric(iface))
        {
            diagnostics.Add(DiagnosticInfo.Create(
                Diagnostics.GenericContract,
                location,
                $"'{iface.ToDisplayString()}' is generic - hub contracts must be non-generic interfaces (declared outside generic types)"
            ));
        }

        foreach (var property in members.OfType<IPropertySymbol>().Where(x => !x.IsStatic))
        {
            var model = BuildClientCall(property, iface, diagnostics);
            if (model != null)
                clientCalls.Add(model);
        }

        foreach (var method in members.OfType<IMethodSymbol>().Where(x => x.MethodKind == MethodKind.Ordinary && !x.IsStatic))
        {
            var model = BuildMethod(method, iface, diagnostics);
            if (model != null)
                methods.Add(model);
        }

        foreach (var group in methods.GroupBy(x => x.Name).Where(x => x.Count() > 1))
        {
            diagnostics.Add(DiagnosticInfo.Create(
                Diagnostics.OverloadedMethod,
                location,
                $"'{iface.Name}.{group.Key}' is overloaded - hub methods are called by name so each name must be unique"
            ));
        }

        foreach (var ev in members.OfType<IEventSymbol>().Where(x => !x.IsStatic))
        {
            var model = BuildEvent(ev, iface, diagnostics);
            if (model != null)
                events.Add(model);
        }

        foreach (var group in events.GroupBy(x => x.Name).Where(x => x.Count() > 1))
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.UnsupportedEvent, location, $"'{iface.Name}.{group.Key}' is declared more than once"));

        foreach (var group in clientCalls.GroupBy(x => x.Name).Where(x => x.Count() > 1))
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.UnsupportedClientCall, location, $"'{iface.Name}.{group.Key}' is declared more than once"));

        var baseName = iface.Name.Length > 1 && iface.Name[0] == 'I' && char.IsUpper(iface.Name[1])
            ? iface.Name.Substring(1)
            : iface.Name;

        var attr = iface.GetAttributes().FirstOrDefault(x => x.AttributeClass?.ToDisplayString() == AttributeName);
        var proxyName = attr?.NamedArguments.FirstOrDefault(x => x.Key == "ProxyName").Value.Value as string ?? baseName + "Client";
        var pushExtensionsName = baseName + "PushExtensions";

        // members the generated proxy declares or calls - a contract member with one of these names breaks the proxy
        var reserved = new[] { proxyName }.Concat(ReservedProxyMembers).ToList();
        foreach (var name in methods.Select(x => x.Name).Concat(events.Select(x => x.Name)).Concat(clientCalls.Select(x => x.Name)).Distinct().Where(x => reserved.Contains(x)))
        {
            diagnostics.Add(DiagnosticInfo.Create(
                Diagnostics.ReservedMemberName,
                location,
                $"'{iface.Name}.{name}' collides with a member of the generated proxy {proxyName} - rename it (reserved: {string.Join(", ", reserved)})"
            ));
        }

        foreach (var name in methods.Select(x => x.Name).Distinct().Where(x => events.Any(e => e.Name == x)))
        {
            diagnostics.Add(DiagnosticInfo.Create(
                Diagnostics.ReservedMemberName,
                location,
                $"'{iface.Name}.{name}' is declared as both a method and an event - each hub member name must be unique"
            ));
        }

        foreach (var name in clientCalls.Select(x => x.Name).Distinct().Where(x => methods.Any(m => m.Name == x) || events.Any(e => e.Name == x)))
        {
            diagnostics.Add(DiagnosticInfo.Create(
                Diagnostics.ReservedMemberName,
                location,
                $"'{iface.Name}.{name}' is declared as a client call and as a method or event - each hub member name must be unique"
            ));
        }

        var ns = iface.ContainingNamespace.IsGlobalNamespace ? null : iface.ContainingNamespace.ToDisplayString();
        var pushExtensions = isLocal ? null : iface.ContainingAssembly?.GetTypeByMetadataName((ns == null ? "" : ns + ".") + pushExtensionsName);

        return new ContractModel(
            iface.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            ns,
            iface.Name,
            proxyName,
            pushExtensionsName,
            IsEffectivelyPublic(iface),
            isLocal,
            pushExtensions?.DeclaredAccessibility == Accessibility.Public,
            methods.ToArray(),
            events.ToArray(),
            clientCalls.ToArray(),
            diagnostics.ToArray()
        );
    }


    /// <summary>
    /// A get/set property of a delegate type returning Task or Task&lt;T&gt; - the host calls it, the client answers
    /// </summary>
    static ClientCallModel? BuildClientCall(IPropertySymbol property, INamedTypeSymbol iface, List<DiagnosticInfo> diagnostics)
    {
        var location = property.Locations.FirstOrDefault() ?? iface.Locations.FirstOrDefault();
        var signature = $"{iface.Name}.{property.Name}";
        const string Rule = "a client call is a get/set property of a delegate type returning Task or Task<T> (eg. Func<string, Task<bool>>), with an optional trailing CancellationToken";

        if (property.IsIndexer)
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.UnsupportedContractMember, location, $"'{signature}' is an indexer - hub contracts can declare methods, Action events and client calls"));
            return null;
        }

        var invoke = (property.Type as INamedTypeSymbol)?.DelegateInvokeMethod;
        if (invoke == null)
        {
            diagnostics.Add(DiagnosticInfo.Create(
                Diagnostics.UnsupportedContractMember,
                location,
                $"'{signature}' is a {property.Type.ToDisplayString()} property - hub contracts can declare methods, Action events and client calls ({Rule})"
            ));
            return null;
        }

        if (property.GetMethod == null || property.SetMethod == null || property.SetMethod.IsInitOnly)
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.UnsupportedClientCall, location, $"'{signature}' needs a getter and a setter - {Rule}"));
            return null;
        }

        var returnType = invoke.ReturnType as INamedTypeSymbol;
        var original = returnType?.OriginalDefinition.ToDisplayString();
        ReturnKind kind;
        string? resultType = null;
        if (original == "System.Threading.Tasks.Task")
        {
            kind = ReturnKind.Task;
        }
        else if (original == "System.Threading.Tasks.Task<TResult>")
        {
            kind = ReturnKind.TaskOfT;
            resultType = returnType!.TypeArguments[0].ToDisplayString(TypeFormat);
        }
        else
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.UnsupportedClientCall, location, $"'{signature}' returns {invoke.ReturnType.ToDisplayString()} - {Rule}"));
            return null;
        }

        var parameters = invoke.Parameters;
        var hasToken = parameters.Length > 0 && IsCancellationToken(parameters[parameters.Length - 1].Type);
        var wire = hasToken ? parameters.Take(parameters.Length - 1).ToList() : parameters.ToList();
        var bad = wire.FirstOrDefault(x => x.RefKind != RefKind.None || IsCancellationToken(x.Type) || x.Type.TypeKind is TypeKind.Pointer or TypeKind.FunctionPointer);
        if (bad != null)
        {
            diagnostics.Add(DiagnosticInfo.Create(
                Diagnostics.UnsupportedClientCall,
                location,
                $"'{signature}' parameter '{bad.Name}' can't be sent - parameters are passed by value, and only the last may be a CancellationToken"
            ));
            return null;
        }
        if (wire.Count > 255)
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.UnsupportedClientCall, location, $"'{signature}' has more than 255 parameters"));
            return null;
        }

        var types = wire.Select(x => x.Type).ToList();
        var result = kind == ReturnKind.TaskOfT ? returnType!.TypeArguments[0] : null;
        var problem = types.Any(LaneTypes.IsStream)
            ? "takes a stream - only hub methods can"
            : LaneProblem(types, result);
        if (problem != null)
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidLane, location, $"'{signature}' {problem}"));
            return null;
        }

        var names = new List<string>();
        for (var i = 0; i < wire.Count; i++)
        {
            var name = wire[i].Name;
            if (name.Length == 0 || names.Contains(name) || name is "push" or "cancellationToken")
                name = "arg" + (i + 1);
            names.Add(EscapeIdentifier(name));
        }

        return new ClientCallModel(
            property.Name,
            property.Type.ToDisplayString(TypeFormat),
            kind,
            resultType,
            wire.Select(x => x.Type.ToDisplayString(TypeFormat)).ToArray(),
            names.ToArray(),
            hasToken
        );
    }


    static MethodModel? BuildMethod(IMethodSymbol method, INamedTypeSymbol iface, List<DiagnosticInfo> diagnostics)
    {
        var location = method.Locations.FirstOrDefault() ?? iface.Locations.FirstOrDefault();
        var signature = $"{iface.Name}.{method.Name}";

        if (method.IsGenericMethod)
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.UnsupportedParameter, location, $"'{signature}' is generic - hub methods must have concrete types"));
            return null;
        }

        // arrays, pointers, dynamic and type parameters are not named types - and not supported either
        var returnType = method.ReturnType as INamedTypeSymbol;
        ReturnKind kind;
        string? resultType = null;
        var original = returnType?.OriginalDefinition.ToDisplayString();

        if (returnType == null)
        {
            diagnostics.Add(DiagnosticInfo.Create(
                Diagnostics.UnsupportedReturnType,
                location,
                $"'{signature}' returns {method.ReturnType.ToDisplayString()} - hub methods must return Task, Task<T>, IAsyncEnumerable<T> or void (a one-way call)"
            ));
            return null;
        }
        else if (method.ReturnsVoid)
        {
            kind = ReturnKind.OneWay;
        }
        else if (original == "System.Threading.Tasks.Task")
        {
            kind = ReturnKind.Task;
        }
        else if (original == "System.Threading.Tasks.Task<TResult>")
        {
            kind = ReturnKind.TaskOfT;
            resultType = returnType.TypeArguments[0].ToDisplayString(TypeFormat);
        }
        else if (original == "System.Collections.Generic.IAsyncEnumerable<T>")
        {
            kind = ReturnKind.AsyncEnumerable;
            resultType = returnType.TypeArguments[0].ToDisplayString(TypeFormat);
        }
        else
        {
            diagnostics.Add(DiagnosticInfo.Create(
                Diagnostics.UnsupportedReturnType,
                location,
                $"'{signature}' returns {method.ReturnType.ToDisplayString()} - hub methods must return Task, Task<T>, IAsyncEnumerable<T> or void (a one-way call)"
            ));
            return null;
        }

        var parameters = new List<ParameterModel>();
        foreach (var p in method.Parameters)
        {
            if (p.RefKind != RefKind.None)
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.UnsupportedParameter, location, $"'{signature}' parameter '{p.Name}' is ref/out/in - hub parameters are passed by value"));
                return null;
            }
            if (p.Type.TypeKind is TypeKind.Pointer or TypeKind.FunctionPointer)
            {
                diagnostics.Add(DiagnosticInfo.Create(Diagnostics.UnsupportedParameter, location, $"'{signature}' parameter '{p.Name}' is a pointer - hub parameters must be serializable"));
                return null;
            }
            parameters.Add(new ParameterModel(
                EscapeIdentifier(p.Name),
                p.Type.ToDisplayString(TypeFormat),
                IsCancellationToken(p.Type)
            ));
        }

        if (parameters.Count(x => !x.IsCancellationToken) > 255)
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.UnsupportedParameter, location, $"'{signature}' has more than 255 parameters"));
            return null;
        }

        if (parameters.Count(x => x.IsCancellationToken) > 1)
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.UnsupportedParameter, location, $"'{signature}' has more than one CancellationToken parameter"));
            return null;
        }

        if (kind == ReturnKind.OneWay && parameters.Any(x => x.IsCancellationToken))
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.UnsupportedParameter, location, $"'{signature}' is a one-way call (void) with a CancellationToken - nobody waits for it, so there is nothing to cancel"));
            return null;
        }

        var wire = method.Parameters.Where(x => !IsCancellationToken(x.Type)).Select(x => x.Type).ToList();
        var problem = kind switch
        {
            ReturnKind.OneWay when wire.Any(x => LaneTypes.Find(x) != null) => "is a one-way call (void) with a file, media or stream - return Task, so the caller hears when it is through",
            ReturnKind.AsyncEnumerable when LaneTypes.Find(returnType.TypeArguments[0]) != null => "streams files or media - stream their ids, and get each with a call of its own",
            _ => LaneProblem(wire, kind == ReturnKind.TaskOfT ? returnType.TypeArguments[0] : null)
        };
        if (problem != null)
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidLane, location, $"'{signature}' {problem}"));
            return null;
        }

        var delivery = BuildDelivery(method, signature, location, wire, kind == ReturnKind.OneWay, diagnostics);
        return new MethodModel(method.Name, kind, method.ReturnType.ToDisplayString(TypeFormat), resultType, parameters.ToArray(), delivery);
    }


    /// <summary>
    /// What is wrong with the files, media and streams of a call - null when nothing is
    /// </summary>
    static string? LaneProblem(List<ITypeSymbol> arguments, ITypeSymbol? result)
    {
        if (arguments.Count(LaneTypes.IsFile) > 1)
            return "takes more than one HubFile - make a call for each, so one that fails doesn't take the others with it";
        if (arguments.Count(LaneTypes.IsStream) > 1)
            return "takes more than one stream - a method reads one";
        if (result != null && LaneTypes.IsStream(result))
            return "returns a stream inside a Task - return IAsyncEnumerable<T> itself";

        var streamed = arguments.Where(LaneTypes.IsStream).Select(x => LaneTypes.Find(((INamedTypeSymbol)x).TypeArguments[0]));
        var inside = arguments.Where(x => !LaneTypes.IsStream(x)).Concat(result == null ? [] : new[] { result }).Select(LaneTypes.FindInside);
        return streamed.Concat(inside).FirstOrDefault(x => x != null) is { } found
            ? $"has a {found.Name} inside another type - it has to be an argument or the result itself"
            : null;
    }


    /// <summary>
    /// What [HubDelivery] asks for - null for Reliable, which is what everything is without it
    /// </summary>
    static DeliveryModel? BuildDelivery(ISymbol member, string signature, Location? location, List<ITypeSymbol> arguments, bool isAllowed, List<DiagnosticInfo> diagnostics)
    {
        var attribute = member.GetAttributes().FirstOrDefault(x => x.AttributeClass?.ToDisplayString() == DeliveryAttributeName);
        if (attribute == null || attribute.ConstructorArguments.Length == 0)
            return null;

        if (!isAllowed)
        {
            diagnostics.Add(DiagnosticInfo.Create(
                Diagnostics.InvalidDelivery,
                location,
                $"'{signature}' has [HubDelivery], which is for one-way calls (void) and events - a call somebody waits for is always delivered in order"
            ));
            return null;
        }

        var mode = attribute.ConstructorArguments[0].Value switch
        {
            1 => "Latest",
            2 => "Unreliable",
            _ => null
        };
        var keyed = attribute.NamedArguments.Where(x => x.Key == "Key").Select(x => x.Value.Value as int?).FirstOrDefault();
        var problem = keyed switch
        {
            null => null,
            _ when mode == null => "has a Key, which only means something with HubDelivery.Latest or Unreliable",
            { } key when key < 0 || key >= arguments.Count => $"has Key = {key}, but its arguments go from 0 to {arguments.Count - 1}",
            { } key when !CanBeKey(arguments[key]) => $"has Key = {key}, a {arguments[key].ToDisplayString()} - a key is a number, string, enum or Guid",
            _ => null
        };
        if (problem != null)
        {
            diagnostics.Add(DiagnosticInfo.Create(Diagnostics.InvalidDelivery, location, $"'{signature}' {problem}"));
            return null;
        }
        return mode == null ? null : new DeliveryModel(mode, keyed ?? -1);
    }


    static bool CanBeKey(ITypeSymbol type) =>
        type.TypeKind == TypeKind.Enum
        || type.SpecialType is SpecialType.System_String or SpecialType.System_Boolean or SpecialType.System_Char
        || type.SpecialType is >= SpecialType.System_SByte and <= SpecialType.System_UInt64
        || type.ToDisplayString() == "System.Guid";


    static EventModel? BuildEvent(IEventSymbol ev, INamedTypeSymbol iface, List<DiagnosticInfo> diagnostics)
    {
        var location = ev.Locations.FirstOrDefault() ?? iface.Locations.FirstOrDefault();
        if (ev.Type is not INamedTypeSymbol type || type.ContainingNamespace?.ToDisplayString() != "System" || type.Name != "Action" || type.TypeArguments.Length > 4)
        {
            diagnostics.Add(DiagnosticInfo.Create(
                Diagnostics.UnsupportedEvent,
                location,
                $"'{iface.Name}.{ev.Name}' is a {ev.Type.ToDisplayString()} - hub events must be Action or Action<T1..T4>"
            ));
            return null;
        }

        if (type.TypeArguments.Select(LaneTypes.Find).FirstOrDefault(x => x != null) is { } lane)
        {
            diagnostics.Add(DiagnosticInfo.Create(
                Diagnostics.InvalidLane,
                location,
                $"'{iface.Name}.{ev.Name}' has a {lane.Name} - an event goes to many clients. Send an id clients can ask for, or use a client call."
            ));
            return null;
        }

        var args = type.TypeArguments.Select(x => x.ToDisplayString(TypeFormat)).ToArray();
        var names = new List<string>();
        for (var i = 0; i < type.TypeArguments.Length; i++)
        {
            var simple = type.TypeArguments[i].Name;
            var name = simple.Length == 0 ? "arg" + i : char.ToLowerInvariant(simple[0]) + simple.Substring(1);
            if (SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None || SyntaxFacts.GetContextualKeywordKind(name) != SyntaxKind.None || names.Contains(name) || name is "push" or "cancellationToken")
                name = "arg" + (i + 1);
            names.Add(name);
        }

        var delivery = BuildDelivery(ev, $"{iface.Name}.{ev.Name}", location, type.TypeArguments.ToList(), true, diagnostics);
        return new EventModel(ev.Name, ev.Type.ToDisplayString(TypeFormat), args, names.ToArray(), delivery);
    }


    public static HubModel? BuildHub(INamedTypeSymbol hub, Compilation compilation)
    {
        if (hub.IsAbstract || hub.IsGenericType || hub.TypeKind != TypeKind.Class)
            return null;

        INamedTypeSymbol? contract = null;
        for (var t = hub.BaseType; t != null; t = t.BaseType)
        {
            if (t.IsGenericType && t.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == "global::Shiny.UniversalHubs.UniversalHub<TContract>")
            {
                contract = t.TypeArguments[0] as INamedTypeSymbol;
                break;
            }
        }
        if (contract == null)
            return null;

        var location = hub.Locations.FirstOrDefault();
        var diagnostics = new List<DiagnosticInfo>();
        var hasAttribute = contract.GetAttributes().Any(x => x.AttributeClass?.ToDisplayString() == AttributeName);
        var isLocal = SymbolEqualityComparer.Default.Equals(contract.ContainingAssembly, compilation.Assembly);
        var contractModel = BuildContract(contract, isLocal);

        if (contract.TypeKind != TypeKind.Interface || !hasAttribute)
        {
            diagnostics.Add(DiagnosticInfo.Create(
                Diagnostics.ContractNotMarked,
                location,
                $"'{hub.Name}' derives from UniversalHub<{contract.Name}> but {contract.Name} is not an interface marked [UniversalHubContract]"
            ));
        }

        var bindings = Bind(hub, contract, diagnostics);
        var ns = hub.ContainingNamespace.IsGlobalNamespace ? null : hub.ContainingNamespace.ToDisplayString();
        return new HubModel(
            hub.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            ns,
            hub.Name,
            hub.ToDisplayString().Replace('.', '_').Replace('+', '_'),
            IsEffectivelyPublic(hub),
            contractModel,
            bindings.ToArray(),
            HubRequirements(hub),
            BuildConstructors(hub),
            diagnostics.ToArray()
        );
    }


    /// <summary>
    /// The public methods of <paramref name="type"/> that implement the contract's, with a diagnostic for each one missing
    /// </summary>
    static List<HubMethodBinding> Bind(INamedTypeSymbol type, INamedTypeSymbol contract, List<DiagnosticInfo> diagnostics)
    {
        var location = type.Locations.FirstOrDefault();
        var bindings = new List<HubMethodBinding>();
        var contractMethods = new[] { contract }.Concat(contract.AllInterfaces)
            .SelectMany(x => x.GetMembers())
            .OfType<IMethodSymbol>()
            .Where(x => x.MethodKind == MethodKind.Ordinary && !x.IsStatic)
            .ToList();

        foreach (var cm in contractMethods)
        {
            var wireParams = cm.Parameters.Where(x => !IsCancellationToken(x.Type)).Select(x => x.Type).ToList();
            var match = AllMembers(type)
                .OfType<IMethodSymbol>()
                .Where(x => x.Name == cm.Name && x.MethodKind == MethodKind.Ordinary && !x.IsStatic && !x.IsGenericMethod && x.DeclaredAccessibility == Accessibility.Public)
                .Select(x => (Method: x, PassToken: Matches(x, wireParams, cm.ReturnType)))
                .FirstOrDefault(x => x.PassToken != null);

            if (match.Method == null)
            {
                var sig = $"{cm.ReturnType.ToDisplayString()} {cm.Name}({string.Join(", ", wireParams.Select(x => x.ToDisplayString()))})";
                diagnostics.Add(DiagnosticInfo.Create(
                    Diagnostics.HubMethodMismatch,
                    location,
                    $"'{type.Name}' does not implement '{sig}' from {contract.Name} (a trailing CancellationToken parameter is optional{(cm.ReturnsVoid ? ", and it may return Task" : "")})"
                ));
            }
            else
            {
                bindings.Add(new HubMethodBinding(cm.Name, match.PassToken!.Value, !match.Method.ReturnsVoid, MethodRequirements(type, cm.Name)));
            }
        }
        return bindings;
    }


    /// <summary>
    /// The public constructors, the way the container picks between them: the most parameters first
    /// </summary>
    public static EquatableArray<ConstructorModel> BuildConstructors(INamedTypeSymbol type) => type.InstanceConstructors
        .Where(x => x.DeclaredAccessibility == Accessibility.Public && x.Parameters.All(p => p.RefKind == RefKind.None))
        .OrderByDescending(x => x.Parameters.Length)
        .Select(x => new ConstructorModel(x.Parameters.Select(BuildConstructorParameter).ToArray()))
        .ToArray();


    static ConstructorParameterModel BuildConstructorParameter(IParameterSymbol parameter)
    {
        var type = parameter.Type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var keyed = parameter.GetAttributes().FirstOrDefault(x => x.AttributeClass?.ToDisplayString() == "Microsoft.Extensions.DependencyInjection.FromKeyedServicesAttribute");
        var key = keyed is { ConstructorArguments.Length: > 0 } ? keyed.ConstructorArguments[0].ToCSharpString() : null;

        string? fallback = null;
        if (parameter.HasExplicitDefaultValue)
        {
            fallback = parameter.ExplicitDefaultValue == null
                ? $"default({type})"
                : $"({type})({SymbolDisplay.FormatPrimitive(parameter.ExplicitDefaultValue, true, false)})";
        }
        return new ConstructorParameterModel(type, key, fallback);
    }


    /// <summary>
    /// Returns whether to pass the invocation token (null = no match)
    /// </summary>
    static bool? Matches(IMethodSymbol candidate, List<ITypeSymbol> wireParams, ITypeSymbol returnType)
    {
        // a one-way call may do asynchronous work: async void would lose its failures
        var isAwaitedOneWay = returnType.SpecialType == SpecialType.System_Void && candidate.ReturnType.ToDisplayString() == "System.Threading.Tasks.Task";
        if (!isAwaitedOneWay && !SymbolEqualityComparer.Default.Equals(candidate.ReturnType, returnType))
            return null;

        var ps = candidate.Parameters;
        var passToken = ps.Length > 0 && IsCancellationToken(ps[ps.Length - 1].Type);
        var wire = passToken ? ps.Take(ps.Length - 1).ToList() : ps.ToList();

        if (wire.Count != wireParams.Count || wire.Any(x => x.RefKind != RefKind.None || IsCancellationToken(x.Type)))
            return null;

        for (var i = 0; i < wire.Count; i++)
        {
            if (!SymbolEqualityComparer.Default.Equals(wire[i].Type, wireParams[i]))
                return null;
        }
        return passToken;
    }


    static IEnumerable<ISymbol> AllMembers(INamedTypeSymbol type)
    {
        for (var t = type; t != null && t.SpecialType != SpecialType.System_Object; t = t.BaseType)
            foreach (var m in t.GetMembers())
                yield return m;
    }


    // declared by the generated proxy (Hub, OnPush, RegisterHubProxy) or called on HubProxy by its generated members
    static readonly string[] ReservedProxyMembers = ["Hub", "OnPush", "RegisterHubProxy", "CreateArguments", "InvokeCore", "InvokeFileCore", "InvokeMediaCore", "InvokeVoidCore", "SendCore", "StreamCore", "OnUnknownPush", "OnClientCall", "SerializeClientResult", "MissingClientHandler", "UnknownClientCall"];


    static bool IsGeneric(INamedTypeSymbol type)
    {
        for (var t = type; t != null; t = t.ContainingType)
        {
            if (t.IsGenericType)
                return true;
        }
        return false;
    }


    static bool IsCancellationToken(ITypeSymbol type) => type.ToDisplayString() == "System.Threading.CancellationToken";


    static bool IsEffectivelyPublic(ISymbol symbol)
    {
        for (var s = symbol; s != null && s is not INamespaceSymbol; s = s.ContainingSymbol)
        {
            if (s.DeclaredAccessibility != Accessibility.Public)
                return false;
        }
        return true;
    }


    static string EscapeIdentifier(string name)
        => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;


    /// <summary>
    /// Finds [UniversalHubContract] interfaces in referenced assemblies that themselves reference Shiny.UniversalHubs (keeps the scan cheap)
    /// </summary>
    public static IEnumerable<INamedTypeSymbol> FindReferencedContracts(Compilation compilation)
    {
        var attribute = compilation.GetTypeByMetadataName(AttributeName);
        if (attribute == null)
            yield break;

        var candidates = compilation.SourceModule.ReferencedAssemblySymbols
            .Where(a => a.Modules.Any(m => m.ReferencedAssemblies.Any(r => r.Name == "Shiny.UniversalHubs")));

        foreach (var assembly in candidates)
        {
            foreach (var type in GetTypes(assembly.GlobalNamespace))
            {
                if (type.TypeKind == TypeKind.Interface
                    && IsEffectivelyPublic(type)
                    && type.GetAttributes().Any(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, attribute)))
                    yield return type;
            }
        }
    }


    static IEnumerable<INamedTypeSymbol> GetTypes(INamespaceSymbol ns)
    {
        foreach (var type in ns.GetTypeMembers())
        {
            yield return type;
            foreach (var nested in type.GetTypeMembers())
                yield return nested;
        }
        foreach (var child in ns.GetNamespaceMembers())
            foreach (var type in GetTypes(child))
                yield return type;
    }
}
