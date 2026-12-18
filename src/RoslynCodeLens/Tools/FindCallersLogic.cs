using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Text;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;

namespace RoslynCodeLens.Tools;

public static class FindCallersLogic
{
    private const string ConstructorSuffix = "..ctor";

    public static FindCallersResult Execute(
        LoadedSolution loaded, SymbolResolver source, MetadataSymbolResolver metadata, string symbol)
    {
        var targetMethods = ResolveTargets(source, metadata, symbol);
        if (targetMethods.Count == 0)
            return FindCallersResult.NotFound;

        var results = new List<CallerInfo>();
        var seen = new HashSet<(string, int)>();
        var models = new Dictionary<DocumentId, SemanticModel?>();

        // SymbolFinder handles cross-compilation identity, virtual dispatch and interface implementations, but matches a
        // forwarded framework method only where its assembly is visible: one query per instance (SymbolResolver.GetInstances).
        foreach (var (target, isConstructor) in targetMethods.SelectMany(m =>
                     source.GetInstances(m).Select(i => (i, m.MethodKind == MethodKind.Constructor))))
        {
            var callerInfos = SymbolFinder.FindCallersAsync(target, loaded.Solution)
                .GetAwaiter().GetResult();
            var filter = InterfaceConstructionFilter.Create(target, source.TypeComparer);

            foreach (var callerInfo in callerInfos)
            {
                foreach (var location in callerInfo.Locations)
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
                    var callerName = GetCallerName(callerInfo.CallingSymbol, call ?? node);

                    var projectName = document != null
                        ? source.GetProjectName(document.Project.Id)
                        : string.Empty;

                    results.Add(new CallerInfo(
                        callerName, file, line, snippet, projectName, source.IsGenerated(file)));
                }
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
        var constructorType = GetConstructorTypeName(symbol);
        if (constructorType != null)
        {
            var constructors = FindConstructorTypes(source, constructorType)
                .SelectMany(source.FindInstanceConstructors)
                .ToList();
            if (constructors.Count > 0)
                return constructors;
        }

        var methods = source.FindMethods(symbol);
        if (methods.Count > 0)
            return methods;

        var resolved = metadata.Resolve(constructorType ?? symbol);
        switch (resolved?.Symbol)
        {
            case INamedTypeSymbol type when constructorType != null && type.InstanceConstructors.Length > 0:
                return type.InstanceConstructors;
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
    /// The types a constructor request names. The simple-name index holds generic types without their type parameters,
    /// so a simple generic name ("Box&lt;T&gt;") is looked up as "Box" and kept to the types of the same arity.
    /// </summary>
    private static IReadOnlyList<INamedTypeSymbol> FindConstructorTypes(SymbolResolver source, string typeName)
    {
        var types = source.FindNamedTypes(typeName);
        var stripped = StripTypeArguments(typeName);
        if (types.Count > 0 || string.Equals(stripped, typeName, StringComparison.Ordinal) || stripped.Contains('.'))
            return types;

        var arity = CountTypeArguments(typeName[stripped.Length..]);
        return source.FindNamedTypes(stripped).Where(t => t.Arity == arity).ToList();
    }

    /// <summary>
    /// The number of type arguments in a type argument list such as "&lt;K, List&lt;V&gt;&gt;". Only the commas of the
    /// outer list separate arguments: those of a nested generic, a tuple "(int, int)" or an array rank "[,]" do not.
    /// </summary>
    private static int CountTypeArguments(string typeArgumentList)
    {
        var count = 1;
        var depth = 0;
        foreach (var c in typeArgumentList)
        {
            switch (c)
            {
                case '<' or '(' or '[':
                    depth++;
                    break;
                case '>' or ')' or ']':
                    depth--;
                    break;
                case ',' when depth == 1:
                    count++;
                    break;
            }
        }

        return count;
    }

    /// <summary>
    /// The type part of a constructor request ("Ns.Type.Type" or "Ns.Type..ctor"), or null for any other name. A
    /// generic type may be named with its type parameters: "Ns.Box&lt;T&gt;.Box".
    /// </summary>
    private static string? GetConstructorTypeName(string symbol)
    {
        if (symbol.EndsWith(ConstructorSuffix, StringComparison.Ordinal))
        {
            var typeName = symbol[..^ConstructorSuffix.Length];
            return typeName.Length > 0 ? typeName : null;
        }

        var lastDot = symbol.LastIndexOf('.');
        if (lastDot <= 0)
            return null;

        var typePart = symbol[..lastDot];
        var memberPart = symbol[(lastDot + 1)..];
        var typeSimpleName = StripTypeArguments(typePart).Split('.')[^1];
        return string.Equals(typeSimpleName, memberPart, StringComparison.Ordinal) ? typePart : null;
    }

    /// <summary>
    /// The name without the type argument list that ends it: "Ns.Box&lt;Ns.Item&gt;" becomes "Ns.Box".
    /// </summary>
    private static string StripTypeArguments(string typeName)
    {
        if (!typeName.EndsWith('>'))
            return typeName;

        var depth = 0;
        for (var i = typeName.Length - 1; i >= 0; i--)
        {
            if (typeName[i] == '>')
                depth++;
            else if (typeName[i] == '<' && --depth == 0)
                return typeName[..i];
        }

        return typeName;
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
