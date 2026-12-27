using Microsoft.CodeAnalysis;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;

namespace RoslynCodeLens.Tools;

public static class FindImplementationsLogic
{
    public static FindImplementationsResult Execute(
        LoadedSolution loaded, SymbolResolver source, MetadataSymbolResolver metadata, string symbol)
    {
        var targetTypes = source.FindNamedTypes(symbol);
        if (targetTypes.Count == 0)
        {
            // A parameter list names members only, and Resolve can find it ambiguous between the declared overloads where an
            // inherited one settles it.
            var query = SignatureQuery.Parse(symbol);
            if (query.HasSignature && !query.IsDocumentationId && FindMembers(source, metadata, symbol) is { Count: > 0 } overloads)
                return ForMembers(source, overloads);

            // Before the members: a nested type is also a member of its outer type, and "Outer.Inner" names the type.
            var resolved = metadata.Resolve(symbol);
            if (resolved?.Symbol is INamedTypeSymbol nt)
            {
                targetTypes = [nt];
            }
            else
            {
                var members = FindMembers(source, metadata, symbol);
                // The constructor of a compiled type that only its metadata name reaches, such as List`1..ctor.
                if (members.Count == 0 && resolved?.Symbol is IMethodSymbol { MethodKind: MethodKind.Constructor })
                    members = [new RequestedMember(resolved.Symbol.ContainingType, resolved.Symbol)];
                return members.Count > 0 ? ForMembers(source, members) : FindImplementationsResult.NotFound;
            }
        }

        var results = new List<SymbolLocation>();
        // By type identity, not by name: same-named types of different projects are different implementations.
        var seen = new HashSet<INamedTypeSymbol>(source.TypeComparer);

        foreach (var target in targetTypes)
        {
            IReadOnlyList<INamedTypeSymbol> candidates;

            if (target.TypeKind == TypeKind.Interface)
                candidates = source.GetInterfaceImplementors(target);
            else
                candidates = source.GetDerivedTypes(target);

            foreach (var candidate in candidates)
            {
                if (!seen.Add(candidate))
                    continue;

                var fullName = candidate.ToDisplayString();
                var (file, line) = source.GetFileAndLine(candidate);
                var project = source.GetProjectName(candidate);
                var kind = candidate.TypeKind switch
                {
                    TypeKind.Struct => "struct",
                    TypeKind.Interface => "interface",
                    _ => "class"
                };
                results.Add(new SymbolLocation(kind, fullName, file, line, project, IsGenerated(source, file)));
            }
        }

        return new FindImplementationsResult(true, results);
    }

    // A compiled symbol has no file, which SymbolResolver.IsGenerated takes for generated code.
    private static bool IsGenerated(SymbolResolver source, string file) => file.Length > 0 && source.IsGenerated(file);

    /// <summary>
    /// The members a name refers to. "Type.Type" and "Type..ctor" name constructors, which nothing implements, but which
    /// exist: the result is found and empty. They go first, because a type can inherit a method of its own name.
    /// </summary>
    private static IReadOnlyList<RequestedMember> FindMembers(SymbolResolver source, MetadataSymbolResolver metadata, string symbol)
    {
        var constructors = source.FindConstructors(SignatureQuery.Parse(symbol));
        return constructors.Count > 0
            ? constructors.Select(c => new RequestedMember(c.ContainingType, c)).ToList()
            : metadata.FindMembers(symbol);
    }

    private static FindImplementationsResult ForMembers(SymbolResolver source, IReadOnlyList<RequestedMember> targets)
    {
        var results = new List<SymbolLocation>();
        foreach (var member in MemberImplementations.Find(source, targets))
        {
            var (file, line) = source.GetFileAndLine(member);
            results.Add(new SymbolLocation(
                GoToDefinitionLogic.KindOf(member), member.ToDisplayString(), file, line,
                source.GetProjectName(member),
                IsGenerated: IsGenerated(source, file),
                Origin: MetadataSymbolResolver.ToOrigin(member)));
        }

        return new FindImplementationsResult(true, results);
    }
}
