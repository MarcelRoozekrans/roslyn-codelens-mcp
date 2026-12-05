using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace RoslynCodeLens.Tools;

// The every-path search over the control-flow graph that decides whether a disposable local is
// released on each normal path from its declaration, not only on some. One instance serves one
// method body and builds each function's graph at most once.
internal sealed class HandOffPaths(SemanticModel semanticModel)
{
    private readonly Dictionary<ISymbol, ControlFlowGraph?> _graphs = new(SymbolEqualityComparer.Default);

    // The worst outcome over every normal path from just after `start` (a declarator or an
    // assignment) in the function declaring `local`, or null when `start` or a mark cannot be
    // mapped onto that function's graph. A guess would turn into a finding nobody can justify,
    // so the caller keeps its own answer then. `aliases` are other locals that hold the value
    // itself wherever they are read, as `t` in `var t = s;`, so a null test of one of them is a
    // null test of the value.
    public PathOutcome? WorstPath(
        ILocalSymbol local, SyntaxNode start, IReadOnlyList<PathMark> marks, IReadOnlyCollection<ILocalSymbol>? aliases = null)
    {
        if (GraphOf(local.ContainingSymbol, start) is not { } graph || Locate(graph, start) is not { } origin)
            return null;

        var located = new List<(int Block, int Index, int Position, PathMarkKind Kind, bool Nulls)>(marks.Count);
        foreach (var mark in marks)
        {
            // A mark at the origin's own operation, as in `Use(s = Make())`, cannot be ordered
            // against it, so the search would have to drop it.
            if (Locate(graph, mark.Node) is not { } at || at == origin)
                return null;

            // Within one operation a write takes effect where it ends, after its right-hand side
            // and arguments: `s = Keep(s)` reads `s` before it replaces it.
            var position = mark.Kind == PathMarkKind.Write ? mark.Node.Span.End : mark.Node.SpanStart;
            located.Add((at.Block, at.Index, position, mark.Kind, mark.Kind == PathMarkKind.Write && IsNullWrite(mark.Node)));
        }

        var marksByBlock = located
            .GroupBy(m => m.Block)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(m => m.Index).ThenBy(m => m.Position).Select(m => (m.Index, m.Kind, m.Nulls)).ToList());
        var held = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default) { local };
        if (aliases is not null)
            held.UnionWith(aliases);
        return new Search(graph, local, held, origin, marksByBlock).Worst();
    }

    // Whether the write `node` stores a null constant, `s = null` or `s = default`, so that the
    // local is known to be null after it.
    private bool IsNullWrite(SyntaxNode node)
        => semanticModel.GetOperation(node) is ISimpleAssignmentOperation { Value.ConstantValue: { HasValue: true, Value: null } };

    // The graph of the innermost function that declares the local: the member's own graph, or
    // the graph of the lambda or local function nested in it. A local declared in a lambda has
    // its own paths there, and falling back to the member would leave those unchecked.
    private ControlFlowGraph? GraphOf(ISymbol function, SyntaxNode start)
    {
        if (_graphs.TryGetValue(function, out var cached))
            return cached;

        var graph = function is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction or MethodKind.LocalFunction } nested
            ? NestedGraph(nested, start)
            : MemberGraph(start);
        _graphs[function] = graph;
        return graph;
    }

    // A nested function's graph comes from the graph of the function around it: by symbol for a
    // local function, and through the flow operation that creates it for a lambda.
    private ControlFlowGraph? NestedGraph(IMethodSymbol function, SyntaxNode start)
    {
        if (GraphOf(function.ContainingSymbol, start) is not { } outer)
            return null;

        if (function.MethodKind == MethodKind.LocalFunction)
        {
            return outer.LocalFunctions.Contains(function, SymbolEqualityComparer.Default)
                ? outer.GetLocalFunctionControlFlowGraph(function)
                : null;
        }

        var creation = outer.Blocks
            .SelectMany(OperationsOf)
            .SelectMany(o => o.DescendantsAndSelf())
            .OfType<IFlowAnonymousFunctionOperation>()
            .FirstOrDefault(f => SymbolEqualityComparer.Default.Equals(f.Symbol, function));
        return creation is null ? null : outer.GetAnonymousFunctionControlFlowGraph(creation);
    }

    // The graph of the member body that holds `start`, built from the root of its operation tree.
    // A root the graph cannot be built from gives no graph.
    private ControlFlowGraph? MemberGraph(SyntaxNode start)
    {
        var root = semanticModel.GetOperation(start);
        while (root?.Parent is not null)
            root = root.Parent;

        return root switch
        {
            IMethodBodyOperation body => ControlFlowGraph.Create(body),
            IConstructorBodyOperation body => ControlFlowGraph.Create(body),
            IBlockOperation body => ControlFlowGraph.Create(body),
            IFieldInitializerOperation initializer => ControlFlowGraph.Create(initializer),
            IPropertyInitializerOperation initializer => ControlFlowGraph.Create(initializer),
            IParameterInitializerOperation initializer => ControlFlowGraph.Create(initializer),
            _ => null,
        };
    }

    // The (block ordinal, operation index) at which `node` runs, with a branch value at index
    // Operations.Length: the operation with the smallest syntax that contains the node, the
    // first in block order on a tie. Smallest, because implicit operations can carry the syntax
    // of a whole construct that holds the node without running where it runs. An operation
    // whose syntax is a whole member is skipped outright: a constructor without `: base(...)`
    // starts with an implicit base call whose syntax is the entire constructor, and a node in
    // a local function of that constructor would otherwise map to it.
    //
    // A node inside a nested lambda maps to the operation that contains the lambda, so a release
    // counts where the delegate is made. A local function's body has no operation in the outer
    // graph, so a node inside it maps nowhere, and the caller keeps its own answer.
    //
    // A node that no operation contains maps to the last operation in block order inside it.
    // `return s;` is one: its only operation is the branch value `s`, and that is where the
    // return happens.
    private static (int Block, int Index)? Locate(ControlFlowGraph graph, SyntaxNode node)
    {
        (int Block, int Index, int Length)? containing = null;
        (int Block, int Index)? inside = null;
        foreach (var block in graph.Blocks)
        {
            var index = 0;
            foreach (var operation in OperationsOf(block))
            {
                var syntax = operation.Syntax;
                if (syntax.SyntaxTree == node.SyntaxTree && syntax is not MemberDeclarationSyntax)
                {
                    if (syntax.Span.Contains(node.Span))
                    {
                        if (containing is null || syntax.Span.Length < containing.Value.Length)
                            containing = (block.Ordinal, index, syntax.Span.Length);
                    }
                    else if (node.Span.Contains(syntax.Span))
                    {
                        inside = (block.Ordinal, index);
                    }
                }

                index++;
            }
        }

        return containing is { } found ? (found.Block, found.Index) : inside;
    }

    // A block's operations followed by its branch value, which runs last.
    private static IEnumerable<IOperation> OperationsOf(BasicBlock block)
        => block.BranchValue is { } value ? block.Operations.Append(value) : block.Operations;

    // One search over one graph: a depth-first walk over the states (block, transferred flag,
    // content), which keeps loops finite.
    private sealed class Search(
        ControlFlowGraph graph,
        ILocalSymbol local,
        HashSet<ILocalSymbol> held,
        (int Block, int Index) origin,
        Dictionary<int, List<(int Index, PathMarkKind Kind, bool Nulls)>> marks)
    {
        private readonly Dictionary<(ControlFlowRegion Region, Content Content), HashSet<PathEnd>> _finallyEnds = [];
        private ILookup<CaptureId, IOperation>? _captures;

        // The worst outcome over the paths from just after the origin, or null when a path takes
        // a branch the search does not model. A path that ends in a throw has no outcome, so a
        // local whose every path throws is released. The verdict does not depend on the order
        // the paths are walked in: a path that loses the value without a wrapper hand-off is a
        // leak whatever the other paths do, so it decides at once. Otherwise an unmodelled path
        // gives null, and only then do transferred and released paths count.
        public PathOutcome? Worst()
        {
            var worst = PathOutcome.Released;
            var unmodelled = false;
            var visited = new HashSet<(int Block, bool Transferred, Content Content)>();
            var pending = new Stack<(BasicBlock Block, int From, bool Transferred, Content Content)>();
            pending.Push((graph.Blocks[origin.Block], origin.Index + 1, false, Content.Original));

            while (pending.Count > 0)
            {
                var (block, from, transferred, content) = pending.Pop();
                var ends = Walk(block, from, ref transferred, ref content) is var ending and not Ending.None
                    ? [new PathEnd(ending, transferred, content)]
                    : BranchEnds(block, transferred, content);

                // Each branch out of the block, and each path through a finally it runs, is a
                // path of its own, so one that is released or throws does not end the others.
                foreach (var end in ends)
                {
                    switch (end.Ending)
                    {
                        case Ending.Unmodelled:
                            unmodelled = true;
                            break;
                        case Ending.Lost when end.Transferred:
                            worst = PathOutcome.Transferred;
                            break;
                        case Ending.Lost:
                            return PathOutcome.Leaked;
                        case Ending.None when end.Destination is { } successor
                                              && visited.Add((successor.Ordinal, end.Transferred, end.Content)):
                            pending.Push((successor, 0, end.Transferred, end.Content));
                            break;
                    }
                }
            }

            return unmodelled ? null : worst;
        }

        // How a path ends, or with None and a destination, where it goes on, whether it has
        // passed a wrapper hand-off by then, and what the local holds.
        private readonly record struct PathEnd(
            Ending Ending, bool Transferred, Content Content = Content.Original, BasicBlock? Destination = null);

        private enum Ending { None, Released, Lost, Unmodelled }

        // What the local holds on a path: the value from the origin, or, after a write that
        // replaced it, another value or a null constant.
        private enum Content { Original, Replaced, Null }

        // Walks the marks of `block` from operation index `from` and says how the path ends
        // there, or None when it goes on out of the block. Reaching the exit loses the value, and
        // so does reaching the origin's block again before the origin: the next run of the
        // declaration overwrites a value nothing released.
        //
        // A write replaces the value, so the releases and hand-offs after it are of the new value
        // and the path no longer looks at them; only later writes still say what the local
        // holds. The loss counts where the path ends: a path that goes on to a throw nothing in
        // the function catches has no outcome, and one that completes normally is lost,
        // whatever it does with the new value.
        private Ending Walk(BasicBlock block, int from, ref bool transferred, ref Content content)
        {
            var reentered = block.Ordinal == origin.Block && from == 0;
            var until = reentered ? origin.Index : int.MaxValue;
            if (marks.TryGetValue(block.Ordinal, out var here))
            {
                foreach (var (index, kind, nulls) in here)
                {
                    if (index < from || index >= until)
                        continue;
                    if (kind == PathMarkKind.Write)
                    {
                        content = nulls ? Content.Null : Content.Replaced;
                        continue;
                    }

                    if (content != Content.Original)
                        continue;
                    if (kind == PathMarkKind.FullRelease)
                        return Ending.Released;
                    transferred = true;
                }
            }

            return reentered || block.Kind == BasicBlockKind.Exit ? Ending.Lost : Ending.None;
        }

        // How the paths that leave `block` end, one or more per branch taken. A throw ends the
        // path with no outcome, because exception paths are not followed. After a write that
        // replaced the value, though, a throw that a catch in this function may take goes on in
        // that catch, see HandlersOf, where the loss counts if the catch completes normally. A
        // branch that leaves a try region first runs its finally regions, see ThroughFinallies;
        // the paths that come out of them go on to the branch's destination.
        private List<PathEnd> BranchEnds(BasicBlock block, bool transferred, Content content)
        {
            var ends = new List<PathEnd>();
            foreach (var branch in BranchesTaken(block, content))
            {
                switch (branch.Semantics)
                {
                    case ControlFlowBranchSemantics.Throw or ControlFlowBranchSemantics.Rethrow
                        when content != Content.Original:
                        foreach (var handler in HandlersOf(block, branch.Semantics))
                            ends.Add(new PathEnd(Ending.None, transferred, content, graph.Blocks[handler.FirstBlockOrdinal]));
                        continue;
                    case ControlFlowBranchSemantics.Throw or ControlFlowBranchSemantics.Rethrow
                        or ControlFlowBranchSemantics.ProgramTermination:
                        continue;
                    case ControlFlowBranchSemantics.StructuredExceptionHandling when IsEndOfFinallyAroundOrigin(block):
                        // The local is declared in this finally, so its scope ends with it.
                        ends.Add(new PathEnd(Ending.Lost, transferred, content));
                        continue;
                    case not (ControlFlowBranchSemantics.Regular or ControlFlowBranchSemantics.Return):
                        // The end of a filter region, or of a finally the origin is not in,
                        // whose continuation depends on how the region was entered, and invalid
                        // code.
                        ends.Add(new PathEnd(Ending.Unmodelled, transferred, content));
                        continue;
                }

                foreach (var end in ThroughFinallies(branch, transferred, content))
                {
                    ends.Add(end.Ending != Ending.None ? end
                        : branch.Destination is { } destination ? end with { Destination = destination }
                        : end with { Ending = Ending.Unmodelled });
                }
            }

            return ends;
        }

        // The catch regions in this function that may take what `block` throws, innermost try
        // first, going outward until a catch surely takes it. A catch may take it when its type
        // is a base of the thrown type or derives from it, or the thrown type is unknown, as for
        // a rethrow; a catch with a filter may also pass it on. For a filter, the handler after
        // it is the region returned. The finally regions the exception runs on its way are not
        // walked: the value is already replaced, so their releases do not count.
        private static List<ControlFlowRegion> HandlersOf(BasicBlock block, ControlFlowBranchSemantics semantics)
        {
            var thrown = semantics == ControlFlowBranchSemantics.Throw && block.BranchValue is { } value
                ? WithoutConversions(value).Type
                : null;
            var handlers = new List<ControlFlowRegion>();
            for (var region = block.EnclosingRegion; region is not null; region = region.EnclosingRegion)
            {
                if (region is not { Kind: ControlFlowRegionKind.Try, EnclosingRegion: { Kind: ControlFlowRegionKind.TryAndCatch } tryAndCatch })
                    continue;

                foreach (var handler in tryAndCatch.NestedRegions)
                {
                    if (handler.Kind is not (ControlFlowRegionKind.Catch or ControlFlowRegionKind.FilterAndHandler)
                        || !MayCatch(handler.ExceptionType, thrown))
                    {
                        continue;
                    }

                    var filtered = handler.Kind == ControlFlowRegionKind.FilterAndHandler;
                    handlers.Add(filtered ? handler.NestedRegions.Single(r => r.Kind == ControlFlowRegionKind.Catch) : handler);
                    if (!filtered && SurelyCatches(handler.ExceptionType, thrown))
                        return handlers;
                }
            }

            return handlers;
        }

        private static bool MayCatch(ITypeSymbol? caught, ITypeSymbol? thrown)
            => caught is null || thrown is null || DerivesFrom(thrown, caught) || DerivesFrom(caught, thrown);

        private static bool SurelyCatches(ITypeSymbol? caught, ITypeSymbol? thrown)
            => caught is null
               || caught.SpecialType == SpecialType.System_Object
               || caught is { Name: "Exception", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }
               || thrown is not null && DerivesFrom(thrown, caught);

        private static bool DerivesFrom(ITypeSymbol type, ITypeSymbol baseType)
        {
            for (var current = type; current is not null; current = current.BaseType)
            {
                if (SymbolEqualityComparer.Default.Equals(current, baseType))
                    return true;
            }

            return false;
        }

        // Whether `block` ends the innermost finally region around it, and that region holds the
        // origin: a path that completes it normally leaves the scope of a local declared there.
        private bool IsEndOfFinallyAroundOrigin(BasicBlock block)
        {
            var region = block.EnclosingRegion;
            while (region is not null && region.Kind != ControlFlowRegionKind.Finally)
                region = region.EnclosingRegion;

            return region is not null
                   && region.LastBlockOrdinal == block.Ordinal
                   && region.FirstBlockOrdinal <= origin.Block
                   && origin.Block <= region.LastBlockOrdinal;
        }

        // The paths through the finally regions `branch` runs, innermost first, for a path
        // that enters them with `transferred` and `content`. A path through a finally is walked
        // like any other: a full release ends it as released, a write replaces the value, and a
        // wrapper hand-off sets the transferred flag. A path that comes out of the last region
        // ends with None.
        private HashSet<PathEnd> ThroughFinallies(ControlFlowBranch branch, bool transferred, Content content)
        {
            var going = new HashSet<(bool Transferred, Content Content)> { (transferred, content) };
            var ends = new HashSet<PathEnd>();
            foreach (var region in branch.FinallyRegions)
            {
                var next = new HashSet<(bool Transferred, Content Content)>();
                foreach (var entered in going)
                {
                    foreach (var end in FinallyEnds(region, entered.Content))
                    {
                        var flagged = entered.Transferred || end.Transferred;
                        if (end.Ending == Ending.None)
                            next.Add((flagged, end.Content));
                        else
                            ends.Add(end with { Transferred = flagged });
                    }
                }

                going = next;
            }

            foreach (var (flagged, held) in going)
                ends.Add(new PathEnd(Ending.None, flagged, held));
            return ends;
        }

        // How the paths through one finally region end for a path that enters it without a
        // wrapper hand-off and with `entry` in the local. Cached, because every branch that
        // leaves the same try runs the same region. A throw after a write that a catch inside
        // the region takes goes on in that catch. One that a catch outside the region takes
        // leaves the finally for a path the search cannot follow from here, and is lost: the
        // write has already dropped the value, whatever the catch does.
        private HashSet<PathEnd> FinallyEnds(ControlFlowRegion region, Content entry)
        {
            if (_finallyEnds.TryGetValue((region, entry), out var known))
                return known;

            var ends = new HashSet<PathEnd>();
            var visited = new HashSet<(int Block, bool Transferred, Content Content)> { (region.FirstBlockOrdinal, false, entry) };
            var pending = new Stack<(BasicBlock Block, bool Transferred, Content Content)>(
                [(graph.Blocks[region.FirstBlockOrdinal], false, entry)]);
            while (pending.Count > 0)
            {
                var (block, transferred, content) = pending.Pop();
                if (Walk(block, 0, ref transferred, ref content) is not Ending.None and var ending)
                {
                    ends.Add(new PathEnd(ending, transferred, content));
                    continue;
                }

                foreach (var branch in BranchesTaken(block, content))
                {
                    switch (branch.Semantics)
                    {
                        case ControlFlowBranchSemantics.Throw or ControlFlowBranchSemantics.Rethrow
                            when content != Content.Original:
                            ThrowInFinally(region, block, branch.Semantics, (transferred, content), ends, visited, pending);
                            continue;
                        case ControlFlowBranchSemantics.Throw or ControlFlowBranchSemantics.Rethrow
                            or ControlFlowBranchSemantics.ProgramTermination:
                            continue;
                        case ControlFlowBranchSemantics.StructuredExceptionHandling:
                            // The end of the region: the path goes on after the finally.
                            ends.Add(new PathEnd(Ending.None, transferred, content));
                            continue;
                        case not ControlFlowBranchSemantics.Regular:
                            ends.Add(new PathEnd(Ending.Unmodelled, transferred, content));
                            continue;
                    }

                    foreach (var end in ThroughFinallies(branch, transferred, content))
                    {
                        if (end.Ending != Ending.None)
                        {
                            ends.Add(end);
                        }
                        else if (branch.Destination is not { } destination
                                 || destination.Ordinal < region.FirstBlockOrdinal
                                 || destination.Ordinal > region.LastBlockOrdinal)
                        {
                            ends.Add(end with { Ending = Ending.Unmodelled });
                        }
                        else if (visited.Add((destination.Ordinal, end.Transferred, end.Content)))
                        {
                            pending.Push((destination, end.Transferred, end.Content));
                        }
                    }
                }
            }

            _finallyEnds[(region, entry)] = ends;
            return ends;
        }

        // Follows a throw after a write inside the finally `region` into each catch that may take
        // it: one inside the region goes on there, and one outside loses the value.
        private void ThrowInFinally(
            ControlFlowRegion region,
            BasicBlock block,
            ControlFlowBranchSemantics semantics,
            (bool Transferred, Content Content) state,
            HashSet<PathEnd> ends,
            HashSet<(int Block, bool Transferred, Content Content)> visited,
            Stack<(BasicBlock Block, bool Transferred, Content Content)> pending)
        {
            foreach (var handler in HandlersOf(block, semantics))
            {
                if (handler.FirstBlockOrdinal < region.FirstBlockOrdinal || handler.FirstBlockOrdinal > region.LastBlockOrdinal)
                    ends.Add(new PathEnd(Ending.Lost, state.Transferred, state.Content));
                else if (visited.Add((handler.FirstBlockOrdinal, state.Transferred, state.Content)))
                    pending.Push((graph.Blocks[handler.FirstBlockOrdinal], state.Transferred, state.Content));
            }
        }

        // The branches a path out of `block` can take. While the local holds the value, a
        // conditional branch is not followed on the edge where the local is null: nothing is
        // held there, so there is nothing to release. This is what lets `s?.Dispose()` and
        // `if (s != null) s.Dispose();` release. Once a write has replaced the value, a null
        // test of the local tests the new value, so both edges are followed, or only the edge
        // where it is null after a write of null. A null test of an alias says nothing then.
        private IEnumerable<ControlFlowBranch> BranchesTaken(BasicBlock block, Content content)
        {
            if (block.ConditionKind == ControlFlowConditionKind.None)
            {
                if (block.FallThroughSuccessor is { } only)
                    yield return only;
                yield break;
            }

            var conditionalWhen = block.ConditionKind == ControlFlowConditionKind.WhenTrue;
            var nullWhen = content switch
            {
                Content.Original => NullWhen(block.BranchValue!, aliases: true),
                Content.Null => NullWhen(block.BranchValue!, aliases: false),
                _ => null,
            };
            var nullTaken = content != Content.Null;
            if ((nullWhen is null || (nullWhen == conditionalWhen) != nullTaken) && block.ConditionalSuccessor is { } conditional)
                yield return conditional;
            if ((nullWhen is null || (nullWhen == !conditionalWhen) != nullTaken) && block.FallThroughSuccessor is { } fallThrough)
                yield return fallThrough;
        }

        // The value of `condition` when the local is null, or null when it is not a null test of
        // the local or one of its aliases: `s == null`, `s != null`, `s is null`,
        // `s is not null`, `s is { }`, or the null check the graph makes for `?.` and `??` on a
        // capture of the local.
        private bool? NullWhen(IOperation condition, bool aliases) => WithoutConversions(condition) switch
        {
            IIsNullOperation test when IsLocal(test.Operand, aliases) => true,
            IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals, OperatorMethod: null } comparison
                when IsNullLiteral(comparison.RightOperand) && IsLocal(comparison.LeftOperand, aliases)
                     || IsNullLiteral(comparison.LeftOperand) && IsLocal(comparison.RightOperand, aliases) =>
                comparison.OperatorKind == BinaryOperatorKind.Equals,
            IIsPatternOperation test when IsLocal(test.Value, aliases) => test.Pattern switch
            {
                IConstantPatternOperation constant when IsNullLiteral(constant.Value) => true,
                INegatedPatternOperation { Pattern: IConstantPatternOperation constant } when IsNullLiteral(constant.Value) => false,
                IRecursivePatternOperation { DeclaredSymbol: null, DeconstructionSubpatterns.IsEmpty: true, PropertySubpatterns.IsEmpty: true } empty
                    when SymbolEqualityComparer.Default.Equals(empty.MatchedType, empty.InputType) => false,
                _ => null,
            },
            _ => null,
        };

        // Whether `operand` reads the local, or with `aliases` an alias of it, directly or
        // through a flow capture whose every captured value is one of them.
        private bool IsLocal(IOperation operand, bool aliases) => WithoutConversions(operand) switch
        {
            ILocalReferenceOperation read => Reads(read, aliases),
            IFlowCaptureReferenceOperation capture => Captures[capture.Id] is var values
                && values.Any()
                && values.All(v => WithoutConversions(v) is ILocalReferenceOperation read && Reads(read, aliases)),
            _ => false,
        };

        private bool Reads(ILocalReferenceOperation read, bool aliases)
            => aliases ? held.Contains(read.Local) : SymbolEqualityComparer.Default.Equals(read.Local, local);

        private ILookup<CaptureId, IOperation> Captures => _captures ??= graph.Blocks
            .SelectMany(b => b.Operations)
            .OfType<IFlowCaptureOperation>()
            .ToLookup(c => c.Id, c => c.Value);

        private static bool IsNullLiteral(IOperation operand)
            => WithoutConversions(operand) is ILiteralOperation { ConstantValue: { HasValue: true, Value: null } };

        // Strips implicit identity and reference conversions, which keep a value null exactly
        // when it was null.
        private static IOperation WithoutConversions(IOperation operation)
        {
            while (operation is IConversionOperation { IsImplicit: true, Conversion: { IsIdentity: true } or { IsReference: true } } conversion)
                operation = conversion.Operand;
            return operation;
        }
    }
}
