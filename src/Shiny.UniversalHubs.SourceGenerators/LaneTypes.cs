using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace Shiny.UniversalHubs.SourceGenerators;

/// <summary>
/// The contract types that travel beside a call instead of in it: HubFile, HubMedia and, as an argument, IAsyncEnumerable
/// </summary>
static class LaneTypes
{
    const string FileName = "Shiny.UniversalHubs.HubFile";
    const string MediaName = "Shiny.UniversalHubs.HubMedia";
    const string StreamName = "System.Collections.Generic.IAsyncEnumerable<T>";
    const string FileType = "global::" + FileName;
    const string MediaType = "global::" + MediaName;
    const string StreamType = "global::System.Collections.Generic.IAsyncEnumerable<";


    // ---- symbols ----

    public static bool IsFile(ITypeSymbol type) => Name(type) == FileName;
    public static bool IsMedia(ITypeSymbol type) => Name(type) == MediaName;
    public static bool IsStream(ITypeSymbol type) => Name(type) == StreamName;

    static string Name(ITypeSymbol type) => type.OriginalDefinition.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString();


    /// <summary>
    /// A file, media or stream inside <paramref name="type"/>, where it would have to be serialized - null when there is none
    /// </summary>
    public static ITypeSymbol? FindInside(ITypeSymbol type) => Find(type, true, new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default));

    /// <summary>
    /// <paramref name="type"/> itself, or one inside it
    /// </summary>
    public static ITypeSymbol? Find(ITypeSymbol type) => Find(type, false, new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default));


    static ITypeSymbol? Find(ITypeSymbol type, bool isTop, HashSet<ITypeSymbol> seen)
    {
        if (!seen.Add(type))
            return null;
        if (IsFile(type) || IsMedia(type))
            return isTop ? null : type;
        if (IsStream(type) && !isTop)
            return type;

        var inner = type switch
        {
            IArrayTypeSymbol array => [array.ElementType],
            INamedTypeSymbol named => named.TypeArguments.Concat(Properties(named)),
            _ => Enumerable.Empty<ITypeSymbol>()
        };
        return inner.Select(x => Find(x, false, seen)).FirstOrDefault(x => x != null);
    }


    // the app's own data types: a library's never hold these
    static IEnumerable<ITypeSymbol> Properties(INamedTypeSymbol type) => type.Locations.Any(x => x.IsInSource)
        ? type.GetMembers().OfType<IPropertySymbol>().Where(x => x.DeclaredAccessibility == Accessibility.Public && !x.IsStatic).Select(x => x.Type)
        : [];


    // ---- emitted code, from the types' names ----

    static bool IsNullable(string type) => type.EndsWith("?", System.StringComparison.Ordinal);
    static string Plain(string type) => IsNullable(type) ? type.Substring(0, type.Length - 1) : type;

    public static bool IsStream(string type) => type.StartsWith(StreamType, System.StringComparison.Ordinal);
    public static bool IsLane(string type) => Plain(type) is FileType or MediaType || IsStream(type);
    static string Item(string type) => Plain(type).Substring(StreamType.Length, Plain(type).Length - StreamType.Length - 1);


    /// <summary>
    /// The call on an argument writer that adds <paramref name="value"/>
    /// </summary>
    public static string Write(string type, string value) => Plain(type) switch
    {
        FileType => $".WriteFile({value})",
        MediaType => $".WriteMedia({value})",
        var x when IsStream(x) => $".WriteStream<{Item(type)}>({value})",
        _ => $".Write<{type}>({value})"
    };


    /// <summary>
    /// The call on an argument reader that takes the next one
    /// </summary>
    public static string Read(string type) => Plain(type) switch
    {
        FileType => "args.ReadFile()" + (IsNullable(type) ? "" : "!"),
        MediaType => "args.ReadMedia()" + (IsNullable(type) ? "" : "!"),
        var x when IsStream(x) => $"args.ReadStream<{Item(type)}>()",
        _ => $"args.Read<{type}>()"
    };


    /// <summary>
    /// What the side that answers a call returns for <paramref name="value"/>
    /// </summary>
    public static string Answer(string type, string value, string serialize) => Plain(type) switch
    {
        FileType => $"args.SendFile({value})",
        MediaType => $"args.SendMedia({value})",
        _ => $"{serialize}<{type}>({value})"
    };


    /// <summary>
    /// The method that makes a call and reads its result: <paramref name="prefix"/> + Core, FileCore or MediaCore
    /// </summary>
    public static string Call(string type, string prefix, string suffix) => Plain(type) switch
    {
        FileType => $"{prefix}File{suffix}",
        MediaType => $"{prefix}Media{suffix}",
        _ => $"{prefix}{suffix}<{type}>"
    };
}
