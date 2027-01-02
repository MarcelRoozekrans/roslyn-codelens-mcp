using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Text;
using RoslynCodeLens.Analysis;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;

namespace RoslynCodeLens.Tools;

public static class FindCallersLogic
{

    public static FindCallersResult Execute(
        LoadedSolution loaded, SymbolResolver source, MetadataSymbolResolver metadata, string symbol)
    {
        var targetMethods = ResolveTargets(source, metadata, symbol);
        if (targetMethods.Count == 0)
            return FindCallersResult.NotFound;

        var results = new List<CallerInfo>();
        var seen = new HashSet<(string, int)>();
        var models = new Dictionary<DocumentId, SemanticModel?>();
        var order = new SourceOrder(loaded);

        // SymbolFinder handles cross-compilation identity, virtual dispatch and interface implementations, but matches a
        // forwarded framework method only where its assembly is visible: one query per instance (SymbolResolver.GetInstances).
        foreach (var (target, isConstructor) in targetMethods.SelectMany(m =>
                     source.GetInstances(m).Select(i => (i, m.MethodKind == MethodKind.Constructor))))
        {
            var callerInfos = SymbolFinder.FindCallersAsync(target, loaded.Solution)
                .GetAwaiter().GetResult();
            var filter = InterfaceConstructionFilter.Create(target, source.TypeComparer);

            var calls = callerInfos.SelectMany(info => info.Locations.Select(location => (Caller: info.CallingSymbol, Location: location)));
            foreach (var (caller, location) in order.Sort(calls, c => c.Location, c => c.Caller))
            {
                var sourceTree = location.SourceTree;
                if (sourceTree == null)
                    continue;

                var lineSpan = location.GetLineSpan();
                var file = lineSpan.Path;
                var line = lineSpan.StartLinePosition.Line + 1;

                var node = sourceTree.GetRoot().FindNode(location.SourceSpan);
                var document = loaded.Solution.GetDocument(sourceTree);
                if (filter != null && document != null
                    && GetModel(models, document) is { } model && filter.IsUnreachable(node, model))
                    continue;

                if (!seen.Add((file, line)))
                    continue;

                var call = FindCallExpression(node, isConstructor);
                var snippet = call is CommonForEachStatementSyntax loop ? LoopHeader(loop) : (call ?? node).ToString();
                var callerName = GetCallerName(caller, call ?? node);

                var projectName = document != null
                    ? source.GetProjectName(document.Project.Id)
                    : string.Empty;

                results.Add(new CallerInfo(
                    callerName, file, line, snippet, projectName, source.IsGenerated(file)));
            }
        }

        return new FindCallersResult(true, results);
    }

    /// <summary>
    /// The methods a name refers to. "Ns.Type.Type" and "Ns.Type..ctor" name the instance constructors of the type:
    /// a constructor's member name is ".ctor", so a member lookup under the type's name never finds it.
    /// </summary>
    private static IReadOnlyList<IMethodSymbol> ResolveTargets(
        SymbolResolver source, MetadataSymbolResolver metadata, string symbol)
    {
        // A parameter list or documentation id selects one overload (SignatureQuery); the name alone selects them all.
        var query = SignatureQuery.Parse(symbol);
        var constructors = source.FindConstructors(query);
        if (constructors.Count > 0)
            return constructors;

        var methods = source.FindMethods(symbol);
        if (methods.Count > 0)
            return methods;

        var constructorType = SymbolResolver.GetConstructorTypeName(query.MetadataName);
        var resolved = constructorType != null ? metadata.Resolve(constructorType) : metadata.Resolve(symbol);
        switch (resolved?.Symbol)
        {
            case INamedTypeSymbol type when constructorType != null:
                return query.Select(type.InstanceConstructors);
            case IMethodSymbol m when query.HasSignature:
                return [m];
            case IMethodSymbol m:
                // Include all overloads with the same name from the same containing type
                // so that generic overloads (e.g. AddScoped<T1,T2>) are all matched.
                var allOverloads = (IReadOnlyList<IMethodSymbol>)(m.ContainingType?.GetMembers(m.Name)
                    .OfType<IMethodSymbol>()
                    .ToArray() ?? []);
                return allOverloads.Count > 0 ? allOverloads : [m];
            default:
                return [];
        }
    }

    /// <summary>
    /// The expression that makes the call at a caller location: the invocation for a method, and for a constructor
    /// the object creation (`new T(...)`, a target-typed `new(...)`) or the `this(...)`/`base(...)` initializer.
    /// </summary>
    private static SyntaxNode? FindCallExpression(SyntaxNode node, bool isConstructor)
    {
        // A foreach calls GetEnumerator, MoveNext and Current without an invocation: the loop is the call.
        if (node is CommonForEachStatementSyntax)
            return node;

        if (!isConstructor)
            return node.FirstAncestorOrSelf<InvocationExpressionSyntax>();

        return (SyntaxNode?)node.FirstAncestorOrSelf<BaseObjectCreationExpressionSyntax>()
            ?? node.FirstAncestorOrSelf<ConstructorInitializerSyntax>();
    }

    /// <summary>
    /// A loop's header, `foreach (var x in items)` or `await foreach (...)`, without the body that would swamp the
    /// snippet.
    /// </summary>
    private static string LoopHeader(CommonForEachStatementSyntax loop)
        => loop.SyntaxTree.GetText().ToString(TextSpan.FromBounds(loop.SpanStart, loop.CloseParenToken.Span.End));

    private static SemanticModel? GetModel(Dictionary<DocumentId, SemanticModel?> cache, Document document)
    {
        if (!cache.TryGetValue(document.Id, out var model))
        {
            model = document.GetSemanticModelAsync().GetAwaiter().GetResult();
            cache[document.Id] = model;
        }

        return model;
    }

    private static string GetCallerName(ISymbol? callingSymbol, SyntaxNode node)
    {
        if (callingSymbol is IMethodSymbol caller && caller.ContainingType != null)
            return $"{caller.ContainingType.Name}.{caller.Name}";

        var method = node.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault();
        var type = node.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault();

        if (type != null && method != null)
            return $"{type.Identifier.Text}.{method.Identifier.Text}";
        if (type != null)
            return type.Identifier.Text;

        return "<unknown>";
    }
}
