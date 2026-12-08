using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;

namespace RoslynCodeLens.Tools;

public static class GetCallGraphLogic
{
    private static readonly SymbolDisplayFormat FqnFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .WithMemberOptions(
            SymbolDisplayMemberOptions.IncludeContainingType
            | SymbolDisplayMemberOptions.IncludeParameters
            | SymbolDisplayMemberOptions.IncludeExplicitInterface)
        .WithParameterOptions(SymbolDisplayParameterOptions.IncludeType);

    public static async Task<GetCallGraphResult?> ExecuteAsync(
        LoadedSolution loaded,
        SymbolResolver resolver,
        MetadataSymbolResolver metadata,
        string symbol,
        string direction,
        int maxDepth,
        int maxNodes,
        CancellationToken cancellationToken = default)
    {
        if (direction is not ("callees" or "callers" or "both"))
            throw new ArgumentException(
                $"Invalid direction '{direction}'. Expected 'callees', 'callers', or 'both'.",
                nameof(direction));

        var methods = resolver.FindMethods(symbol);
        if (methods.Count == 0) return null;

        var root = methods[0];
        var rootFqn = Fqn(root);

        var treeToCompilation = new Dictionary<SyntaxTree, Compilation>();
        foreach (var (_, comp) in loaded.Compilations)
            foreach (var tree in comp.SyntaxTrees)
                treeToCompilation[tree] = comp;

        var callees = new Dictionary<string, CallGraphNode>(StringComparer.Ordinal);
        var callers = new Dictionary<string, CallGraphNode>(StringComparer.Ordinal);
        var truncated = false;

        if (direction is "callees" or "both")
            truncated |= WalkCallees(loaded, treeToCompilation, resolver, root, rootFqn, maxDepth, maxNodes, cancellationToken, callees, callers);

        if (direction is "callers" or "both")
            truncated |= await WalkCallersAsync(loaded, resolver, root, rootFqn, maxDepth, maxNodes, callers, callees, cancellationToken).ConfigureAwait(false);

        return new GetCallGraphResult(
            Root: rootFqn,
            Direction: direction,
            MaxDepthRequested: maxDepth,
            Truncated: truncated,
            Callees: callees,
            Callers: callers);
    }

    private static bool WalkCallees(
        LoadedSolution loaded,
        IReadOnlyDictionary<SyntaxTree, Compilation> treeToCompilation,
        SymbolResolver resolver,
        IMethodSymbol root,
        string rootFqn,
        int maxDepth,
        int maxNodes,
        CancellationToken cancellationToken,
        Dictionary<string, CallGraphNode> map,
        Dictionary<string, CallGraphNode> otherMap)
    {
        var queue = new Queue<(IMethodSymbol Sym, int Depth)>();
        queue.Enqueue((root, 0));
        map[rootFqn] = BuildNode(resolver, root, edges: []);

        var truncated = false;

        while (queue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var (current, depth) = queue.Dequeue();
            if (depth >= maxDepth) continue;

            var currentFqn = Fqn(current);
            var edges = new List<CallGraphEdge>();

            foreach (var (callee, edgeKind) in EnumerateOutgoingCalls(treeToCompilation, current, cancellationToken))
            {
                var calleeFqn = Fqn(callee);

                if (!map.ContainsKey(calleeFqn))
                {
                    if (map.Count + otherMap.Count >= maxNodes)
                    {
                        truncated = true;
                        // edge to truncated target still recorded below
                    }
                    else
                    {
                        var isExternal = !callee.Locations.Any(l => l.IsInSource);
                        map[calleeFqn] = BuildNode(resolver, callee, edges: [], forceExternal: isExternal);

                        if (!isExternal)
                            queue.Enqueue((callee, depth + 1));
                    }
                }

                edges.Add(new CallGraphEdge(calleeFqn, edgeKind));
            }

            map[currentFqn] = map[currentFqn] with { Edges = edges };
        }

        return truncated;
    }

    private static async Task<bool> WalkCallersAsync(
        LoadedSolution loaded,
        SymbolResolver resolver,
        IMethodSymbol root,
        string rootFqn,
        int maxDepth,
        int maxNodes,
        Dictionary<string, CallGraphNode> map,
        Dictionary<string, CallGraphNode> otherMap,
        CancellationToken cancellationToken)
    {
        var queue = new Queue<(IMethodSymbol Sym, int Depth)>();
        queue.Enqueue((root, 0));
        map[rootFqn] = BuildNode(resolver, root, edges: []);

        var truncated = false;

        while (queue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var (current, depth) = queue.Dequeue();
            if (depth >= maxDepth) continue;

            var currentFqn = Fqn(current);
            var edges = new List<CallGraphEdge>();

            var callerInfos = await SymbolFinder.FindCallersAsync(current, loaded.Solution, cancellationToken)
                .ConfigureAwait(false);

            foreach (var info in callerInfos)
            {
                if (info.CallingSymbol is not IMethodSymbol caller) continue;

                var callerFqn = Fqn(caller);
                if (!map.ContainsKey(callerFqn))
                {
                    if (map.Count + otherMap.Count >= maxNodes)
                    {
                        truncated = true;
                        // edge to truncated target still recorded below
                    }
                    else
                    {
                        map[callerFqn] = BuildNode(resolver, caller, edges: []);
                        queue.Enqueue((caller, depth + 1));
                    }
                }

                edges.Add(new CallGraphEdge(callerFqn, EdgeKindFor(caller)));
            }

            map[currentFqn] = map[currentFqn] with { Edges = edges };
        }

        return truncated;
    }

    private static IEnumerable<(IMethodSymbol Callee, CallGraphEdgeKind EdgeKind)> EnumerateOutgoingCalls(
        IReadOnlyDictionary<SyntaxTree, Compilation> treeToCompilation,
        IMethodSymbol method,
        CancellationToken cancellationToken)
    {
        var seen = new HashSet<(string, CallGraphEdgeKind)>();

        foreach (var (node, semanticModel) in EnumerateBodyNodes(treeToCompilation, method, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();

            IMethodSymbol? called = null;
            CallGraphEdgeKind kind = CallGraphEdgeKind.Method;

            switch (node)
            {
                case InvocationExpressionSyntax inv:
                    if (semanticModel.GetSymbolInfo(inv).Symbol is IMethodSymbol m)
                    {
                        called = m;
                        kind = m.MethodKind == MethodKind.UserDefinedOperator
                            ? CallGraphEdgeKind.Operator
                            : CallGraphEdgeKind.Method;
                    }
                    break;

                case ObjectCreationExpressionSyntax oc:
                    if (semanticModel.GetSymbolInfo(oc).Symbol is IMethodSymbol ctor)
                    {
                        called = ctor;
                        kind = CallGraphEdgeKind.Constructor;
                    }
                    break;

                case ImplicitObjectCreationExpressionSyntax ioc:
                    if (semanticModel.GetSymbolInfo(ioc).Symbol is IMethodSymbol ictor)
                    {
                        called = ictor;
                        kind = CallGraphEdgeKind.Constructor;
                    }
                    break;

                case ConstructorInitializerSyntax ci:
                    if (semanticModel.GetSymbolInfo(ci).Symbol is IMethodSymbol cctor)
                    {
                        called = cctor;
                        kind = CallGraphEdgeKind.Constructor;
                    }
                    break;

                case AssignmentExpressionSyntax asg:
                    if (semanticModel.GetSymbolInfo(asg.Left).Symbol is IPropertySymbol setProp
                        && setProp.SetMethod is IMethodSymbol setter)
                    {
                        called = setter;
                        kind = CallGraphEdgeKind.PropertySet;
                    }
                    break;

                case MemberAccessExpressionSyntax ma:
                    if (semanticModel.GetSymbolInfo(ma).Symbol is IPropertySymbol getProp
                        && !IsPropertyWriteContext(ma)
                        && getProp.GetMethod is IMethodSymbol getter)
                    {
                        called = getter;
                        kind = CallGraphEdgeKind.PropertyGet;
                    }
                    break;

                case PrimaryConstructorBaseTypeSyntax pbt:
                    if (semanticModel.GetSymbolInfo(pbt).Symbol is IMethodSymbol pctor)
                    {
                        called = pctor;
                        kind = CallGraphEdgeKind.Constructor;
                    }
                    break;

                case BinaryExpressionSyntax bin:
                    if (semanticModel.GetSymbolInfo(bin).Symbol is IMethodSymbol op
                        && op.MethodKind == MethodKind.UserDefinedOperator)
                    {
                        called = op;
                        kind = CallGraphEdgeKind.Operator;
                    }
                    break;
            }

            if (called is null) continue;
            var dedupKey = (Fqn(called), kind);
            if (!seen.Add(dedupKey)) continue;
            yield return (called, kind);
        }
    }

    private static IEnumerable<(SyntaxNode Node, SemanticModel SemanticModel)> EnumerateBodyNodes(
        IReadOnlyDictionary<SyntaxTree, Compilation> treeToCompilation,
        IMethodSymbol method,
        CancellationToken cancellationToken)
    {
        foreach (var bodyNode in GetBodyNodes(method, cancellationToken))
        {
            if (!treeToCompilation.TryGetValue(bodyNode.SyntaxTree, out var compilation))
                continue;

            var semanticModel = compilation.GetSemanticModel(bodyNode.SyntaxTree);
            foreach (var node in bodyNode.DescendantNodesAndSelf())
                yield return (node, semanticModel);
        }
    }

    /// <summary>
    /// The syntax a method runs. A method with a body in source is its own declaration. A
    /// compiler-synthesized member, such as a record's <c>ToString</c> or <c>Equals</c>, has no
    /// body: its location is the type declaration, which holds the calls of every member. A
    /// constructor also runs the field and property initializers of its type, unless it chains
    /// to another constructor of the same type with <c>this(...)</c>.
    /// </summary>
    private static IEnumerable<SyntaxNode> GetBodyNodes(IMethodSymbol method, CancellationToken cancellationToken)
    {
        var isConstructor = method.MethodKind is MethodKind.Constructor or MethodKind.StaticConstructor;

        if (method.IsImplicitlyDeclared)
        {
            // A struct's implicit parameterless constructor zero-initializes without running
            // initializers, and a record's synthesized copy constructor copies the fields; a
            // class's implicit constructor runs them.
            if (isConstructor
                && !(method.MethodKind == MethodKind.Constructor && method.ContainingType.IsValueType)
                && !IsRecordCopyConstructor(method))
            {
                foreach (var init in GetInitializers(method.ContainingType, method.IsStatic, cancellationToken))
                    yield return init;
            }
            yield break;
        }

        // A record copy constructor copies the fields instead of running the initializers.
        var runsInitializers = isConstructor && !IsRecordCopyConstructor(method);
        foreach (var syntaxRef in method.DeclaringSyntaxReferences)
        {
            var syntax = syntaxRef.GetSyntax(cancellationToken);
            switch (syntax)
            {
                case TypeDeclarationSyntax type when isConstructor:
                    // A primary constructor: its parameter defaults and its base-type call.
                    if (type.ParameterList is not null) yield return type.ParameterList;
                    var baseCall = type.BaseList?.Types.OfType<PrimaryConstructorBaseTypeSyntax>().FirstOrDefault();
                    if (baseCall is not null) yield return baseCall;
                    break;

                case ConstructorDeclarationSyntax ctor:
                    // A this(...) chain leaves the initializers to the target constructor, except
                    // when the target is a struct's implicit parameterless constructor, which
                    // does not run them.
                    if (ctor.Initializer?.ThisOrBaseKeyword.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.ThisKeyword) == true
                        && !ChainsToImplicitStructConstructor(method, ctor.Initializer))
                        runsInitializers = false;
                    yield return ctor;
                    break;

                default:
                    yield return syntax;
                    break;
            }
        }

        if (runsInitializers)
        {
            foreach (var init in GetInitializers(method.ContainingType, method.IsStatic, cancellationToken))
                yield return init;
        }
    }

    private static bool IsRecordCopyConstructor(IMethodSymbol method)
        => method is { MethodKind: MethodKind.Constructor, IsStatic: false, Parameters.Length: 1 }
           && method.ContainingType is { IsRecord: true, IsReferenceType: true }
           && method.Parameters[0].RefKind == RefKind.None
           && SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, method.ContainingType);

    private static bool ChainsToImplicitStructConstructor(IMethodSymbol method, ConstructorInitializerSyntax initializer)
        => method.ContainingType.IsValueType
           && initializer.ArgumentList.Arguments.Count == 0
           && method.ContainingType.InstanceConstructors.Any(c => c.Parameters.Length == 0 && c.IsImplicitlyDeclared);

    private static IEnumerable<SyntaxNode> GetInitializers(
        INamedTypeSymbol type, bool isStatic, CancellationToken cancellationToken)
    {
        foreach (var member in type.GetMembers())
        {
            if (member.IsStatic != isStatic || member.IsImplicitlyDeclared) continue;
            if (member is IFieldSymbol { IsConst: true }) continue;
            if (member is not (IFieldSymbol or IPropertySymbol or IEventSymbol)) continue;

            foreach (var syntaxRef in member.DeclaringSyntaxReferences)
            {
                var initializer = syntaxRef.GetSyntax(cancellationToken) switch
                {
                    VariableDeclaratorSyntax v => v.Initializer,
                    PropertyDeclarationSyntax p => p.Initializer,
                    _ => null
                };
                if (initializer is not null) yield return initializer;
            }
        }
    }

    private static bool IsPropertyWriteContext(MemberAccessExpressionSyntax ma)
        => ma.Parent is AssignmentExpressionSyntax asg
           && asg.Left == ma
           && asg.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.SimpleAssignmentExpression);

    private static CallGraphNode BuildNode(
        SymbolResolver resolver,
        IMethodSymbol symbol,
        IReadOnlyList<CallGraphEdge> edges,
        bool forceExternal = false)
    {
        var isExternal = forceExternal || !symbol.Locations.Any(l => l.IsInSource);
        var (file, line) = isExternal ? ("", 0) : resolver.GetFileAndLine(symbol);
        var project = isExternal ? "" : resolver.GetProjectName(symbol);

        return new CallGraphNode(
            Kind: NodeKindFor(symbol),
            Project: project,
            FilePath: file,
            Line: line,
            IsExternal: isExternal,
            Edges: edges);
    }

    private static CallGraphNodeKind NodeKindFor(IMethodSymbol symbol)
        => symbol.MethodKind switch
        {
            MethodKind.Constructor => CallGraphNodeKind.Constructor,
            MethodKind.UserDefinedOperator or MethodKind.Conversion => CallGraphNodeKind.Operator,
            MethodKind.PropertyGet or MethodKind.PropertySet => CallGraphNodeKind.Property,
            _ => CallGraphNodeKind.Method
        };

    private static CallGraphEdgeKind EdgeKindFor(IMethodSymbol symbol)
        => symbol.MethodKind switch
        {
            MethodKind.Constructor => CallGraphEdgeKind.Constructor,
            MethodKind.UserDefinedOperator or MethodKind.Conversion => CallGraphEdgeKind.Operator,
            MethodKind.PropertyGet => CallGraphEdgeKind.PropertyGet,
            MethodKind.PropertySet => CallGraphEdgeKind.PropertySet,
            _ => CallGraphEdgeKind.Method
        };

    private static string Fqn(ISymbol symbol)
        => symbol.ToDisplayString(FqnFormat).Replace("global::", string.Empty, StringComparison.Ordinal);
}
