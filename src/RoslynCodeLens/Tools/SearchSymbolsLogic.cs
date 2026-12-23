using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;

namespace RoslynCodeLens.Tools;

public static class SearchSymbolsLogic
{
    private const int MinMetadataQueryLength = 3;

    /// <summary>A match with the symbol's own name, which its display string buries in parameters and type arguments.</summary>
    internal readonly record struct Match(string Name, SymbolLocation Location);

    /// <summary>
    /// Returns every match, sorted by match quality. Nothing is cut here: only the caller's limit, applied after the
    /// sort, may leave matches out, so that it drops the weakest ones and the total stays known.
    /// </summary>
    public static IReadOnlyList<SymbolLocation> Execute(
        SymbolResolver resolver, MetadataSymbolResolver metadata, string query)
    {
        var results = new List<Match>();

        SearchTypes(resolver, query, results);
        SearchMembers(resolver, query, results);

        if (query.Length >= MinMetadataQueryLength)
            SearchMetadata(resolver, metadata, query, sourceHitCount: results.Count, results);

        return SortByMatchQuality(query, results);
    }

    internal static IReadOnlyList<SymbolLocation> SortByMatchQuality(string query, IReadOnlyList<Match> matches)
        => matches
            .OrderBy(m => MatchRank(m.Name, query))
            .ThenBy(m => m.Location.FullName, StringComparer.Ordinal)
            .Select(m => m.Location)
            .ToList();

    private static int MatchRank(string symbolName, string query)
    {
        // An explicit interface implementation is named after its interface: "Demo.IRunner.Run".
        var name = symbolName[(symbolName.LastIndexOf('.') + 1)..];
        if (string.Equals(name, query, StringComparison.OrdinalIgnoreCase)) return 0;
        if (name.StartsWith(query, StringComparison.OrdinalIgnoreCase)) return 1;
        return 2;
    }

    private static void SearchTypes(SymbolResolver resolver, string query, List<Match> results)
    {
        foreach (var (simpleName, types) in resolver.TypesBySimpleName)
        {
            if (!simpleName.Contains(query, StringComparison.OrdinalIgnoreCase))
                continue;

            foreach (ref readonly var type in CollectionsMarshal.AsSpan(types))
            {
                var (file, line) = resolver.GetFileAndLine(type);
                if (string.IsNullOrEmpty(file))
                    continue;

                var kind = type.TypeKind switch
                {
                    TypeKind.Interface => "interface",
                    TypeKind.Struct => "struct",
                    TypeKind.Enum => "enum",
                    TypeKind.Delegate => "delegate",
                    _ => "class",
                };

                var project = resolver.GetProjectName(type);
                results.Add(new Match(type.Name, new SymbolLocation(
                    kind, type.ToDisplayString(), file, line, project,
                    IsGenerated: resolver.IsGenerated(file),
                    Origin: MetadataSymbolResolver.SourceOrigin,
                    GeneratedFrom: resolver.GetMarkupSource(file))));
            }
        }
    }

    private static void SearchMembers(SymbolResolver resolver, string query, List<Match> results)
    {
        foreach (var (memberName, members) in resolver.MembersBySimpleName)
        {
            if (!memberName.Contains(query, StringComparison.OrdinalIgnoreCase))
                continue;

            foreach (ref readonly var member in CollectionsMarshal.AsSpan(members))
            {
                var (file, line) = resolver.GetFileAndLine(member);
                if (string.IsNullOrEmpty(file))
                    continue;

                string? kind = member switch
                {
                    IMethodSymbol m when m.MethodKind == MethodKind.Constructor => "constructor",
                    IMethodSymbol => "method",
                    IPropertySymbol => "property",
                    IFieldSymbol => "field",
                    IEventSymbol => "event",
                    _ => null,
                };

                if (kind == null)
                    continue;

                var project = resolver.GetProjectName(member);
                results.Add(new Match(member.Name, new SymbolLocation(
                    kind, member.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                    file, line, project,
                    IsGenerated: resolver.IsGenerated(file),
                    Origin: MetadataSymbolResolver.SourceOrigin,
                    GeneratedFrom: resolver.GetMarkupSource(file))));
            }
        }
    }

    // A project is among the referenced assemblies of the projects that use it, as a project reference or as a DLL.
    // The source pass lists the types that a project declares, so neither copy of them is a metadata match.
    private static bool IsDeclaredByAProject(SymbolResolver resolver, INamedTypeSymbol type) =>
        resolver.TypesBySimpleName.TryGetValue(type.Name, out var sameName)
        && sameName.Exists(t => t.Locations.Any(l => l.IsInSource)
            && string.Equals(t.ContainingAssembly.Identity.Name, type.ContainingAssembly.Identity.Name, StringComparison.Ordinal)
            && string.Equals(t.ToDisplayString(), type.ToDisplayString(), StringComparison.Ordinal));

    private static void SearchMetadata(
        SymbolResolver resolver,
        MetadataSymbolResolver metadata,
        string query,
        int sourceHitCount,
        List<Match> results)
    {
        // Budget heuristic (token cost concern): walking every type in
        // System.Private.CoreLib or the Microsoft.Extensions.* graph is expensive
        // and usually irrelevant — callers who search for a short query rarely
        // want hits from mscorlib. Skip System./Microsoft.* assemblies UNLESS the
        // source pass produced zero hits, in which case the user almost certainly
        // IS looking for a framework type (e.g. "IServiceCollection" lives in
        // Microsoft.Extensions.DependencyInjection.Abstractions — see
        // SearchSymbolsToolTests.Search_MatchesMetadataSymbol for the canonical
        // example).
        var includeBcl = sourceHitCount == 0;

        foreach (var assembly in metadata.EnumerateMetadataAssemblies())
        {
            var name = assembly.Identity.Name;
            if (!includeBcl &&
                (name.StartsWith("System.", StringComparison.Ordinal) ||
                 name.StartsWith("Microsoft.", StringComparison.Ordinal)))
            {
                continue;
            }

            foreach (var type in SymbolResolver.GetAllTypes(assembly.GlobalNamespace))
            {
                if (type.DeclaredAccessibility != Accessibility.Public)
                    continue;

                if (!type.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (IsDeclaredByAProject(resolver, type))
                    continue;

                var kind = type.TypeKind switch
                {
                    TypeKind.Interface => "interface",
                    TypeKind.Struct => "struct",
                    TypeKind.Enum => "enum",
                    TypeKind.Delegate => "delegate",
                    _ => "class",
                };

                results.Add(new Match(type.Name, new SymbolLocation(
                    kind, type.ToDisplayString(),
                    File: "", Line: 0, Project: "",
                    IsGenerated: false,
                    Origin: MetadataSymbolResolver.ToOrigin(type))));
            }
        }
    }
}
