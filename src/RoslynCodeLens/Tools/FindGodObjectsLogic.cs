using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoslynCodeLens.Analysis;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.TestDiscovery;

namespace RoslynCodeLens.Tools;

public static class FindGodObjectsLogic
{
    private static bool IsBclNamespace(string ns)
        => ns == "System"
           || ns == "Microsoft"
           || ns.StartsWith("System.", StringComparison.Ordinal)
           || ns.StartsWith("Microsoft.", StringComparison.Ordinal);

    public static GodObjectsResult Execute(
        LoadedSolution loaded,
        SymbolResolver resolver,
        string? project,
        int minLines,
        int minMembers,
        int minFields,
        int minIncomingNamespaces,
        int minOutgoingNamespaces)
    {
        var filter = ProjectSelector.Create(loaded.Solution, project);
        var testProjectIds = TestProjectDetector.GetTestProjectIds(loaded.Solution);

        // Pass 1 — collect size-suspects (cheap).
        var suspects = new List<SizeSuspect>();
        foreach (var (type, logicalType) in resolver.InstancesIn(filter).SelectMany(instances => instances.Select(i => (i, instances[0]))))
        {
            if (!IsCandidate(type, testProjectIds, resolver))
                continue;

            var lineCount = TypeSizeMetrics.CountLines(type);
            var memberCount = TypeSizeMetrics.CountMembers(type);
            var fieldCount = type.GetMembers().OfType<IFieldSymbol>().Count(f => !f.IsImplicitlyDeclared);

            var sizeAxes =
                (lineCount >= minLines ? 1 : 0)
                + (memberCount >= minMembers ? 1 : 0)
                + (fieldCount >= minFields ? 1 : 0);

            // All three size axes must be exceeded for the type to be a god-object suspect.
            if (sizeAxes < 3) continue;

            suspects.Add(new SizeSuspect(type, logicalType, lineCount, memberCount, fieldCount, sizeAxes));
        }

        if (suspects.Count == 0)
            return new GodObjectsResult([]);

        // Pass 2 — compute incoming-namespace coupling for each suspect with one solution-wide walk.
        var incomingByType = ComputeIncomingNamespaces(loaded, resolver, suspects);

        // Pass 3 — compute outgoing-namespace coupling per suspect.
        var results = new List<(INamedTypeSymbol LogicalType, GodObjectInfo Info)>();
        foreach (var s in suspects)
        {
            var ownNamespace = s.Type.ContainingNamespace?.ToDisplayString() ?? string.Empty;

            // ComputeIncomingNamespaces pre-populates an entry for every suspect, so this lookup
            // always succeeds — the indexer is safe.
            var incoming = incomingByType[s.LogicalType];
            var outgoing = ComputeOutgoingNamespaces(loaded, s.Type, ownNamespace);

            var couplingAxes =
                (incoming.Count >= minIncomingNamespaces ? 1 : 0)
                + (outgoing.Count >= minOutgoingNamespaces ? 1 : 0);

            if (couplingAxes == 0) continue;

            // IsCandidate leaves only types with a handwritten declaration.
            var location = GeneratedCodeDetector.HandwrittenLocation(s.Type)!.GetLineSpan();
            results.Add((s.LogicalType, new GodObjectInfo(
                TypeName: s.Type.ToDisplayString(),
                LineCount: s.LineCount,
                MemberCount: s.MemberCount,
                FieldCount: s.FieldCount,
                IncomingNamespaces: incoming.Count,
                OutgoingNamespaces: outgoing.Count,
                SampleIncoming: incoming.OrderBy(x => x, StringComparer.Ordinal).Take(5).ToList(),
                SampleOutgoing: outgoing.OrderBy(x => x, StringComparer.Ordinal).Take(5).ToList(),
                FilePath: location.Path,
                Line: location.StartLinePosition.Line + 1,
                Project: resolver.GetProjectName(s.Type),
                SizeAxesExceeded: s.SizeAxes,
                CouplingAxesExceeded: couplingAxes)));
        }

        // One row per type. The target frameworks of a project can compile it differently, and each version was
        // measured, so the largest one gives the row, as in find_large_classes.
        return new GodObjectsResult(results
            .GroupBy(r => r.LogicalType, r => r.Info, (IEqualityComparer<INamedTypeSymbol>)SymbolEqualityComparer.Default)
            .Select(versions => versions.MaxBy(v => (v.MemberCount, v.LineCount))!)
            .OrderByDescending(r => r.SizeAxesExceeded + r.CouplingAxesExceeded)
            .ThenByDescending(r => r.LineCount)
            .ToList());
    }

    private record SizeSuspect(INamedTypeSymbol Type, INamedTypeSymbol LogicalType, int LineCount, int MemberCount, int FieldCount, int SizeAxes);

    private static bool IsCandidate(
        INamedTypeSymbol type,
        ImmutableHashSet<ProjectId> testProjectIds,
        SymbolResolver resolver)
    {
        // Records report as Class/Struct in Roslyn, so this filter covers class/struct/record-class/record-struct.
        if (type.TypeKind != TypeKind.Class && type.TypeKind != TypeKind.Struct) return false;
        if (type.ContainingType is not null) return false; // skip nested
        if (type.IsImplicitlyDeclared) return false;
        if (!type.Locations.Any(l => l.IsInSource)) return false;

        if (GeneratedCodeDetector.IsGenerated(type)) return false;

        return resolver.GetProject(type) is not { } project || !testProjectIds.Contains(project.Id);
    }

    private static Dictionary<INamedTypeSymbol, HashSet<string>> ComputeIncomingNamespaces(
        LoadedSolution loaded, SymbolResolver resolver, List<SizeSuspect> suspects)
    {
        var byType = new Dictionary<INamedTypeSymbol, HashSet<string>>(SymbolEqualityComparer.Default);
        foreach (var s in suspects)
            byType[s.LogicalType] = new HashSet<string>(StringComparer.Ordinal);

        // A reference can bind to any target framework's instance of a suspect, or to a compiled copy of it, so it is
        // looked up by name. That also finds the types of unrelated projects with the same assembly name, which only
        // the project tells apart.
        var suspectsByName = suspects
            .Select(s => s.LogicalType)
            .Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default)
            .ToLookup(t => t, resolver.TypeComparer);

        foreach (var (_, compilation) in loaded.Compilations)
        {
            foreach (var tree in compilation.SyntaxTrees)
            {
                if (GeneratedCodeDetector.IsGenerated(tree)) continue;

                var semanticModel = compilation.GetSemanticModel(tree);
                var root = tree.GetRoot();

                foreach (var node in root.DescendantNodes())
                {
                    var symbol = semanticModel.GetSymbolInfo(node).Symbol;
                    if (symbol is null) continue;

                    INamedTypeSymbol? containingType = null;
                    if (symbol is INamedTypeSymbol nts)
                        containingType = nts.OriginalDefinition;
                    else if (symbol.ContainingType is not null)
                        containingType = symbol.ContainingType.OriginalDefinition;

                    if (containingType is null) continue;
                    if (!suspectsByName.Contains(containingType)) continue;

                    var callerNamespace = GetEnclosingNamespace(node, semanticModel);
                    if (callerNamespace is null) continue;

                    var ownNamespace = containingType.ContainingNamespace?.ToDisplayString();
                    if (string.Equals(callerNamespace, ownNamespace, StringComparison.Ordinal)) continue;

                    var projectFile = resolver.GetProject(containingType)?.File;
                    foreach (var suspect in suspectsByName[containingType])
                    {
                        if (projectFile is null || string.Equals(projectFile, resolver.GetProject(suspect)?.File, StringComparison.Ordinal))
                            byType[suspect].Add(callerNamespace);
                    }
                }
            }
        }

        return byType;
    }

    private static HashSet<string> ComputeOutgoingNamespaces(
        LoadedSolution loaded, INamedTypeSymbol type, string ownNamespace)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);

        foreach (var declRef in type.DeclaringSyntaxReferences)
        {
            var tree = declRef.SyntaxTree;
            Compilation? compilation = null;
            foreach (var (_, comp) in loaded.Compilations)
            {
                if (comp.SyntaxTrees.Contains(tree))
                {
                    compilation = comp;
                    break;
                }
            }
            if (compilation is null) continue;

            var semanticModel = compilation.GetSemanticModel(tree);
            var bodyNode = declRef.GetSyntax();

            foreach (var node in bodyNode.DescendantNodes())
            {
                var symbol = semanticModel.GetSymbolInfo(node).Symbol;
                if (symbol is null) continue;

                var ns = symbol.ContainingType?.ContainingNamespace?.ToDisplayString();
                if (string.IsNullOrEmpty(ns) && symbol is INamedTypeSymbol nts2)
                    ns = nts2.ContainingNamespace?.ToDisplayString();
                if (string.IsNullOrEmpty(ns)) continue;

                if (string.Equals(ns, ownNamespace, StringComparison.Ordinal)) continue;
                if (IsBclNamespace(ns!)) continue;

                result.Add(ns);
            }
        }

        return result;
    }

    private static string? GetEnclosingNamespace(SyntaxNode node, SemanticModel semanticModel)
    {
        // Prefer the innermost enclosing type declaration. For top-level statements (no
        // enclosing type in syntax), fall back to file-scoped/braced namespace nodes.
        var typeDecl = node.AncestorsAndSelf().OfType<BaseTypeDeclarationSyntax>().FirstOrDefault();
        if (typeDecl is not null)
        {
            var typeSymbol = semanticModel.GetDeclaredSymbol(typeDecl);
            return typeSymbol?.ContainingNamespace?.ToDisplayString();
        }

        var nsDecl = node.AncestorsAndSelf().OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault();
        if (nsDecl is not null)
        {
            var nsSymbol = semanticModel.GetDeclaredSymbol(nsDecl);
            return nsSymbol?.ToDisplayString();
        }

        // Top-level statement in the global namespace — represent as empty string so it can
        // still be added to the incoming-namespace set (and won't equal any real namespace).
        return string.Empty;
    }
}
