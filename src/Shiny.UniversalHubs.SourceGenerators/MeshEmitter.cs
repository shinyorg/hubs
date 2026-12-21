using System.Linq;
using System.Text;

namespace Shiny.UniversalHubs.SourceGenerators;

static partial class Emitter
{
    /// <summary>
    /// A contract's proxy for one node, and what can be called on every node
    /// </summary>
    public static string MeshClient(MeshContractModel c)
    {
        var access = c.IsPublic && c.IsLocal ? "public" : "internal";
        var see = c.FullName.Replace("global::", "");
        var sb = new StringBuilder(Header);
        OpenNamespace(sb, c.Namespace);

        sb.AppendLine($"/// <summary>Generated proxy that calls <see cref=\"{see}\"/> on one node - mesh.Node&lt;{c.Name}&gt;(nodeId)</summary>");
        sb.AppendLine(GeneratedCode);
        sb.AppendLine($"{access} sealed class {c.ProxyName} : global::Shiny.UniversalHubs.MeshProxy, {c.FullName}");
        sb.AppendLine("{");
        sb.AppendLine($"    public {c.ProxyName}(global::Shiny.UniversalHubs.MeshTarget target) : base(target) {{ }}");
        sb.AppendLine();
        foreach (var x in c.Methods)
        {
            var m = x.Method;
            var parameters = string.Join(", ", m.Parameters.Select(p => $"{p.Type} {p.Name}"));
            var call = m.ReturnKind == ReturnKind.TaskOfT
                ? LaneTypes.Call(m.ResultType!, "Call", "Core")
                : x.IsCall ? "CallVoidCore" : "SendCore";
            sb.AppendLine($"    public {m.ReturnType} {Escape(m.Name)}({parameters})");
            sb.AppendLine($"        => this.{call}(\"{m.Name}\", {MeshArguments("this", m)}, {Token(m)});");
            sb.AppendLine();
        }
        sb.AppendLine("    [global::System.Runtime.CompilerServices.ModuleInitializer]");
        sb.AppendLine($"    internal static void RegisterMeshProxy() => global::Shiny.UniversalHubs.MeshProxies.Register<{c.FullName}>(static target => new {c.ProxyName}(target));");
        sb.AppendLine("}");
        sb.AppendLine();

        sb.AppendLine($"/// <summary>What of <see cref=\"{see}\"/> can be called on every node at once - mesh.All&lt;{c.Name}&gt;()</summary>");
        sb.AppendLine(GeneratedCode);
        sb.AppendLine($"{access} static class {c.ExtensionsName}");
        sb.AppendLine("{");
        foreach (var x in c.Methods.Where(x => x.CanBroadcast))
        {
            var m = x.Method;
            var parameters = string.Concat(m.Parameters.Select(p => $", {p.Type} {p.Name}"));
            sb.AppendLine($"    public static global::System.Threading.Tasks.Task {Escape(m.Name)}(this global::Shiny.UniversalHubs.MeshAll<{c.FullName}> all{parameters})");
            sb.AppendLine($"        => all.SendCore(\"{m.Name}\", {MeshArguments("all", m)}, {x.MaxHops}, {(x.CatchUp ? "true" : "false")}, {Token(m)});");
            sb.AppendLine();
        }
        sb.AppendLine("}");
        CloseNamespace(sb, c.Namespace);
        return sb.ToString();
    }


    static string Token(MethodModel m) => m.Parameters.FirstOrDefault(p => p.IsCancellationToken)?.Name ?? "default";

    static string MeshArguments(string on, MethodModel m)
        => $"{on}.CreateArguments()" + string.Concat(m.Parameters.Where(p => !p.IsCancellationToken).Select(p => LaneTypes.Write(p.Type, p.Name)));


    public static string MeshDispatcher(MeshNodeModel n)
    {
        var c = n.Contract;
        var className = n.MetadataSafeName + "_MeshDispatcher";
        var sb = new StringBuilder(Header);
        sb.AppendLine("namespace Shiny.UniversalHubs.Generated");
        sb.AppendLine("{");
        sb.AppendLine(GeneratedCode);
        sb.AppendLine($"internal sealed class {className} : global::Shiny.UniversalHubs.MeshDispatcher<{n.FullName}, {c.FullName}>");
        sb.AppendLine("{");
        ConstructorCall(sb, n.FullName, n.Constructors);

        var broadcasts = c.Methods.Where(x => x.CanBroadcast).Select(x => $"\"{x.Method.Name}\"").ToList();
        sb.AppendLine($"    public override bool CanBroadcast(string method) => {(broadcasts.Count == 0 ? "false" : "method is " + string.Join(" or ", broadcasts))};");
        sb.AppendLine();

        sb.AppendLine($"    public override async global::System.Threading.Tasks.Task<byte[]?> Invoke({n.FullName} node, string method, global::Shiny.UniversalHubs.HubArgumentReader args, global::Shiny.UniversalHubs.IHubSerializer serializer, global::System.Threading.CancellationToken cancellationToken)");
        sb.AppendLine("    {");
        if (c.Methods.Count > 0)
        {
            sb.AppendLine("        switch (method)");
            sb.AppendLine("        {");
            foreach (var m in c.Methods.Select(x => x.Method))
            {
                sb.AppendLine($"            case \"{m.Name}\":");
                sb.AppendLine("            {");
                var call = ReadArgsAndCall(sb, m, n.Bindings, "node");
                if (m.ReturnKind == ReturnKind.TaskOfT)
                {
                    sb.AppendLine($"                var result = await {call}.ConfigureAwait(false);");
                    sb.AppendLine($"                return {LaneTypes.Answer(m.ResultType!, "result", "serializer.Serialize")};");
                }
                else
                {
                    sb.AppendLine($"                await {call}.ConfigureAwait(false);");
                    sb.AppendLine("                return null;");
                }
                sb.AppendLine("            }");
            }
            sb.AppendLine("        }");
        }
        sb.AppendLine("        await global::System.Threading.Tasks.Task.CompletedTask.ConfigureAwait(false);");
        sb.AppendLine("        throw this.MethodNotFound(method);");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    [global::System.Runtime.CompilerServices.ModuleInitializer]");
        sb.AppendLine($"    internal static void RegisterNode() => global::Shiny.UniversalHubs.MeshDispatchers.Register(new {className}());");
        sb.AppendLine("}");
        sb.AppendLine("}");
        return sb.ToString();
    }
}
