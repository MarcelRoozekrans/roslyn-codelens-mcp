using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using RoslynCodeLens.Analysis;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;

namespace RoslynCodeLens.Tools;

public static class GetCallGraphLogic
{
    // The node key. It shows the parameter modifiers ref, out, in, params and scoped, so that
    // overloads such as M(int) and M(ref int) are separate nodes.
    private static readonly SymbolDisplayFormat FqnFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .WithMemberOptions(
            SymbolDisplayMemberOptions.IncludeContainingType
            | SymbolDisplayMemberOptions.IncludeParameters
            | SymbolDisplayMemberOptions.IncludeExplicitInterface)
        .WithParameterOptions(SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeParamsRefOut);

    public static async Task<GetCallGraphResult?> ExecuteAsync(
        LoadedSolution loaded,
        SymbolResolver resolver,
        MetadataSymbolResolver metadata,
        string symbol,
        string direction,
        int maxDepth,
        int maxNodes,
        bool expandDispatch = false,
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

        // With "both", the callers walk adds its root after the callees walk, which leaves it a slot.
        // A cap below one counts as one, so that int.MinValue does not wrap around to no cap.
        var calleeBudget = direction is "both" ? Math.Max(maxNodes, 1) - 1 : maxNodes;
        if (direction is "callees" or "both")
            truncated |= await WalkCalleesAsync(
                loaded, treeToCompilation, resolver, root, rootFqn, maxDepth, calleeBudget, expandDispatch,
                callees, callers, cancellationToken).ConfigureAwait(false);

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

    private static async Task<bool> WalkCalleesAsync(
        LoadedSolution loaded,
        IReadOnlyDictionary<SyntaxTree, Compilation> treeToCompilation,
        SymbolResolver resolver,
        IMethodSymbol root,
        string rootFqn,
        int maxDepth,
        int maxNodes,
        bool expandDispatch,
        Dictionary<string, CallGraphNode> map,
        Dictionary<string, CallGraphNode> otherMap,
        CancellationToken cancellationToken)
    {
        var queue = new Queue<(IMethodSymbol Sym, int Depth)>();
        queue.Enqueue((root, 0));
        map[rootFqn] = BuildNode(resolver, root, edges: []);

        var truncated = false;
        var dispatch = expandDispatch
            ? new DispatchExpander(loaded, resolver, maxNodes, map, otherMap, queue)
            : null;

        // The root counts as a call to it, at depth 0.
        if (dispatch is not null)
            truncated |= await dispatch.ExpandAsync(root, rootFqn, 0, cancellationToken).ConfigureAwait(false);

        while (queue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var (current, depth) = queue.Dequeue();
            if (depth >= maxDepth) continue;

            var currentFqn = Fqn(current);
            var edges = new List<CallGraphEdge>();

            foreach (var (callee, edgeKind, dispatches) in DistinctOutgoingCalls(treeToCompilation, current, cancellationToken))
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

                if (dispatch is not null && dispatches && map.ContainsKey(calleeFqn))
                    truncated |= await dispatch.ExpandAsync(callee, calleeFqn, depth + 1, cancellationToken).ConfigureAwait(false);
            }

            // Dispatch edges the node already has stay after its call edges.
            map[currentFqn] = map[currentFqn] with { Edges = [.. edges, .. map[currentFqn].Edges] };
        }

        return truncated;
    }

    /// <summary>
    /// Adds the Dispatch edges of the callees walk. A node is expanded when it is first reached by
    /// a call that dispatches, which can be after it was walked, so its Dispatch edges are appended
    /// to whatever edges it has. The walk is breadth-first, and a target sits one level below the
    /// node that makes the call, as its callees do, so the queue stays in depth order and no node
    /// is reached later by a shorter path.
    /// </summary>
    private sealed class DispatchExpander(
        LoadedSolution loaded,
        SymbolResolver resolver,
        int maxNodes,
        Dictionary<string, CallGraphNode> map,
        Dictionary<string, CallGraphNode> otherMap,
        Queue<(IMethodSymbol Sym, int Depth)> queue)
    {
        private readonly SourceOrder _order = new(loaded);
        private readonly HashSet<string> _expanded = new(StringComparer.Ordinal);

        /// <summary>
        /// Adds a Dispatch edge from the member to each implementation and override in source, and
        /// returns whether maxNodes kept a target out. A target sits at <paramref name="callDepth"/>,
        /// the depth of the call that dispatches: the edge is not a call, so it does not count toward
        /// maxDepth. A path that reaches the member through <c>base</c> does not reach the targets,
        /// so the member's own depth is not used. Members declared outside the solution, such as
        /// object.ToString or IDisposable.Dispose, stay leaves.
        /// </summary>
        public async Task<bool> ExpandAsync(IMethodSymbol member, string memberFqn, int callDepth, CancellationToken cancellationToken)
        {
            if (!_expanded.Add(memberFqn)
                || map[memberFqn].IsExternal
                || !(member.IsAbstract || member.IsVirtual || member.IsOverride))
            {
                return false;
            }

            var capped = false;
            var edges = new List<CallGraphEdge>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var target in await FindDispatchTargetsAsync(loaded.Solution, _order, member, cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();

                var targetFqn = Fqn(target);
                if (!seen.Add(targetFqn)) continue;

                if (!map.ContainsKey(targetFqn))
                {
                    if (map.Count + otherMap.Count >= maxNodes)
                    {
                        capped = true;
                    }
                    else
                    {
                        map[targetFqn] = BuildNode(resolver, target, edges: []);
                        queue.Enqueue((target, callDepth));
                    }
                }

                edges.Add(new CallGraphEdge(targetFqn, CallGraphEdgeKind.Dispatch));
            }

            map[memberFqn] = map[memberFqn] with { Edges = [.. map[memberFqn].Edges, .. edges] };
            return capped;
        }
    }

    /// <summary>
    /// The non-abstract source implementations and overrides of <paramref name="member"/>,
    /// other than the member itself, except those a call bound to it can be shown not to run,
    /// ordered by name so that maxNodes keeps the same ones on every run. For a class member
    /// these are its overrides, <c>FindOverridesAsync</c> at every level, that
    /// <see cref="RunsForClassCall"/> keeps; for an interface member,
    /// <see cref="FindInterfaceTargetsAsync"/>.
    /// </summary>
    private static async Task<IEnumerable<IMethodSymbol>> FindDispatchTargetsAsync(
        Solution solution, SourceOrder order, IMethodSymbol member, CancellationToken cancellationToken)
    {
        IEnumerable<IMethodSymbol> targets;
        if (member.ContainingType.TypeKind == TypeKind.Interface)
        {
            targets = await FindInterfaceTargetsAsync(solution, member, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var overrides = await SymbolFinder.FindOverridesAsync(
                member.OriginalDefinition, solution, projects: null, cancellationToken).ConfigureAwait(false);
            targets = overrides.OfType<IMethodSymbol>().Where(target => RunsForClassCall(member, target));
        }

        // By place first: a target that several target frameworks compile has one name, and the first one is kept.
        return order.Sort(targets.Where(m => !m.IsAbstract && m.Locations.Any(l => l.IsInSource)), FirstSourceLocation, m => m)
            .OrderBy(Fqn, StringComparer.Ordinal);
    }

    /// <summary>
    /// The methods a call on an interface member can run: for each source class, struct or derived
    /// interface that implements a construction of the interface that <see cref="CanBeBound"/>
    /// accepts, the method its interface mapping gives, <c>FindImplementationForInterfaceMember</c>,
    /// or the type's override of it, <see cref="RunsIn"/>. A derived interface counts even when no
    /// type in the solution implements it, because a type outside the solution can, if it can see
    /// the interface. The mapping follows an explicit re-implementation in a derived type, and a
    /// base class method that implements the interface only for a derived type, for the
    /// constructions that derived type lists. A default interface member that no type overrides is
    /// the member itself and is left out.
    /// </summary>
    private static async Task<List<IMethodSymbol>> FindInterfaceTargetsAsync(
        Solution solution, IMethodSymbol member, CancellationToken cancellationToken)
    {
        var bound = member.ContainingType;
        var definitionKey = TypeKey(bound.OriginalDefinition);
        var memberKey = Fqn(member.OriginalDefinition);
        var targets = new List<IMethodSymbol>();

        // transitive: also the types that implement it through a base class or a derived interface.
        var types = await SymbolFinder.FindImplementationsAsync(
            bound.OriginalDefinition, solution, transitive: true, projects: null, cancellationToken).ConfigureAwait(false);
        // For an interface, the mapping gives its most specific implementation, such as an explicit
        // implementation in that interface.
        var derivedInterfaces = await SymbolFinder.FindDerivedInterfacesAsync(
            bound.OriginalDefinition, solution, transitive: true, projects: null, cancellationToken).ConfigureAwait(false);

        foreach (var type in types.Concat(derivedInterfaces))
        {
            cancellationToken.ThrowIfCancellationRequested();

            foreach (var construction in type.AllInterfaces)
            {
                if (!string.Equals(TypeKey(construction.OriginalDefinition), definitionKey, StringComparison.Ordinal)
                    || !CanBeBound(bound, construction))
                {
                    continue;
                }

                foreach (var interfaceMember in construction.GetMembers(member.Name))
                {
                    if (!string.Equals(Fqn(interfaceMember.OriginalDefinition), memberKey, StringComparison.Ordinal)
                        || type.FindImplementationForInterfaceMember(interfaceMember) is not IMethodSymbol implementation)
                    {
                        continue;
                    }

                    var target = RunsIn(type, implementation).OriginalDefinition;
                    if (!string.Equals(Fqn(target), memberKey, StringComparison.Ordinal))
                        targets.Add(target);
                }
            }
        }

        return targets;
    }

    /// <summary>
    /// The method that a virtual call to <paramref name="method"/> runs on an instance of exactly
    /// <paramref name="type"/>: the nearest override, from the type up to the method's own type.
    /// A method that is not virtual, such as an explicit implementation, runs itself.
    /// </summary>
    private static IMethodSymbol RunsIn(INamedTypeSymbol type, IMethodSymbol method)
    {
        if (!(method.IsVirtual || method.IsAbstract || method.IsOverride))
            return method;

        for (var current = type; current is not null; current = current.BaseType)
        {
            foreach (var candidate in current.GetMembers(method.Name).OfType<IMethodSymbol>())
            {
                if (IsOrOverrides(candidate, method))
                    return candidate;
            }
        }

        return method;
    }

    /// <summary>
    /// Whether <paramref name="target"/>, an override of a class member, can run for a call bound
    /// to <paramref name="member"/>. A call on a closed construction such as
    /// <c>Handler&lt;Order&gt;</c> reaches an override only through a base type that is a
    /// construction <see cref="CanBeBound"/> accepts: <c>OrderHandler</c> and <c>AnyHandler&lt;T&gt;</c>,
    /// not <c>InvoiceHandler</c>.
    /// </summary>
    private static bool RunsForClassCall(IMethodSymbol member, IMethodSymbol target)
    {
        var bound = member.ContainingType;
        var definitionKey = TypeKey(bound.OriginalDefinition);

        return BaseTypes(target.ContainingType).Any(baseType =>
            string.Equals(TypeKey(baseType.OriginalDefinition), definitionKey, StringComparison.Ordinal)
            && CanBeBound(bound, baseType));
    }

    /// <summary>
    /// Whether a call bound to a member of <paramref name="bound"/> can be a call on
    /// <paramref name="construction"/>, a construction of the same generic type. A call on a type
    /// that is not generic, or that still has type parameters, can be on any construction. A call on a
    /// closed construction such as <c>IRepo&lt;int&gt;</c> is on that one only, so not on
    /// <c>IRepo&lt;string&gt;</c>, but it can be on <c>IRepo&lt;T&gt;</c>. A construction that
    /// <see cref="IsOpenOrAmbiguous"/> can't decide is accepted, and so is every construction
    /// of an interface with an <c>in</c> or <c>out</c> type parameter, or nested in one, which
    /// takes its variance: an <c>IHandler&lt;Event&gt;</c> converts to
    /// <c>IHandler&lt;OrderPlaced&gt;</c>, and variance conversions are not worked out here.
    /// Only interfaces and delegates have variant type parameters, CS1960, and a class can't be
    /// declared in a variant interface, CS8427, so a class construction is still compared.
    /// Types are compared by display string, because the call and the construction can come
    /// from different compilations.
    /// </summary>
    private static bool CanBeBound(INamedTypeSymbol bound, INamedTypeSymbol construction)
        => SymbolEqualityComparer.Default.Equals(bound, bound.OriginalDefinition)
           || IsOpenOrAmbiguous(bound)
           || HasVariantTypeParameter(bound.OriginalDefinition)
           || string.Equals(TypeKey(construction), TypeKey(bound), StringComparison.Ordinal)
           || IsOpenOrAmbiguous(construction);

    private static bool HasVariantTypeParameter(INamedTypeSymbol? type)
        => type is not null
           && (type.TypeParameters.Any(p => p.Variance != VarianceKind.None)
               || HasVariantTypeParameter(type.ContainingType));

    private static IEnumerable<INamedTypeSymbol> BaseTypes(INamedTypeSymbol type)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
            yield return current;
    }

    private static bool IsOrOverrides(IMethodSymbol method, IMethodSymbol other)
    {
        for (var current = method; current is not null; current = current.OverriddenMethod)
        {
            if (SymbolEqualityComparer.Default.Equals(current, other))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Whether a construction can't be told apart from another by its display string: it still
    /// has a type parameter, or it has a type that another spelling also names. <c>dynamic</c> is
    /// <c>object</c>; tuple element names don't make another type; <c>nint</c> displays as
    /// <c>IntPtr</c> only where the runtime has numeric IntPtr, before .NET 7 it does not. Such a
    /// construction is treated as one that can match, and so is a function pointer type.
    /// </summary>
    private static bool IsOpenOrAmbiguous(ITypeSymbol type)
        => type switch
        {
            IArrayTypeSymbol array => IsOpenOrAmbiguous(array.ElementType),
            // A pointer only as an array element: a type argument can't be a pointer, CS0306.
            IPointerTypeSymbol pointer => IsOpenOrAmbiguous(pointer.PointedAtType),
            // nint and nuint have the SpecialType of IntPtr and UIntPtr.
            INamedTypeSymbol named => named.IsTupleType
                                      || named.SpecialType is SpecialType.System_IntPtr or SpecialType.System_UIntPtr
                                      || named.TypeArguments.Any(IsOpenOrAmbiguous)
                                      || (named.ContainingType is { } containing && IsOpenOrAmbiguous(containing)),
            // A type parameter, dynamic or a function pointer type.
            _ => true
        };

    private static string TypeKey(ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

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
        // With "both", otherMap holds the callees, and maxNodes 1 leaves no slot for this root.
        if (otherMap.Count > 0 && otherMap.Count >= maxNodes)
            return true;

        var order = new SourceOrder(loaded);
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

            foreach (var caller in order.Sort(
                         callerInfos.Select(info => info.CallingSymbol).OfType<IMethodSymbol>(), FirstSourceLocation, m => m))
            {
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

    private static Location? FirstSourceLocation(IMethodSymbol method)
        => method.Locations.FirstOrDefault(l => l.IsInSource);

    /// <summary>
    /// The calls in <paramref name="method"/>, one per target and edge kind. <c>Dispatches</c> is
    /// false when every call to that target goes through <c>base</c>, which calls the member itself.
    /// </summary>
    private static List<(IMethodSymbol Callee, CallGraphEdgeKind EdgeKind, bool Dispatches)> DistinctOutgoingCalls(
        IReadOnlyDictionary<SyntaxTree, Compilation> treeToCompilation,
        IMethodSymbol method,
        CancellationToken cancellationToken)
    {
        var calls = new List<(IMethodSymbol Callee, CallGraphEdgeKind EdgeKind, bool Dispatches)>();
        var indexOf = new Dictionary<(string, CallGraphEdgeKind), int>();

        foreach (var (called, kind, dispatches) in EnumerateOutgoingCalls(treeToCompilation, method, cancellationToken))
        {
            var key = (Fqn(called), kind);
            if (indexOf.TryGetValue(key, out var index))
            {
                if (dispatches) calls[index] = calls[index] with { Dispatches = true };
                continue;
            }

            indexOf[key] = calls.Count;
            calls.Add((called, kind, dispatches));
        }

        return calls;
    }

    private static IEnumerable<(IMethodSymbol Callee, CallGraphEdgeKind EdgeKind, bool Dispatches)> EnumerateOutgoingCalls(
        IReadOnlyDictionary<SyntaxTree, Compilation> treeToCompilation,
        IMethodSymbol method,
        CancellationToken cancellationToken)
    {
        foreach (var (node, semanticModel) in EnumerateBodyNodes(treeToCompilation, method, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();

            ExpressionSyntax? receiver = null;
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
                        receiver = ReceiverOf(inv.Expression);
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
                        receiver = ReceiverOf(asg.Left);
                    }
                    break;

                case MemberAccessExpressionSyntax ma:
                    if (semanticModel.GetSymbolInfo(ma).Symbol is IPropertySymbol getProp
                        && !IsPropertyWriteContext(ma)
                        && getProp.GetMethod is IMethodSymbol getter)
                    {
                        called = getter;
                        kind = CallGraphEdgeKind.PropertyGet;
                        receiver = ma.Expression;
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

            // `base.M()`, `base.P` and `base[i]` call the member itself, also in parentheses: `(base.M)()`.
            // `base` itself can only be the receiver of a member access: `(base).M()` and
            // `base?.M()` are CS0175.
            yield return (called, kind, receiver is not BaseExpressionSyntax);
        }
    }

    /// <summary>
    /// The receiver of a member or element access, through parentheses: <c>(base.Draw)()</c>,
    /// <c>base[i] = v</c>.
    /// </summary>
    private static ExpressionSyntax? ReceiverOf(ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax parenthesized)
            expression = parenthesized.Expression;

        return expression switch
        {
            MemberAccessExpressionSyntax access => access.Expression,
            ElementAccessExpressionSyntax element => element.Expression,
            _ => null
        };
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
