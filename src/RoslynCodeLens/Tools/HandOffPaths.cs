using Microsoft.CodeAnalysis;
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
    // so the caller keeps its own answer then.
    public PathOutcome? WorstPath(ILocalSymbol local, SyntaxNode start, IReadOnlyList<PathMark> marks)
    {
        if (GraphOf(local.ContainingSymbol, start) is not { } graph || Locate(graph, start) is not { } origin)
            return null;

        var located = new List<(int Block, int Index, int Position, PathMarkKind Kind)>(marks.Count);
        foreach (var mark in marks)
        {
            if (Locate(graph, mark.Node) is not { } at)
                return null;
            located.Add((at.Block, at.Index, mark.Node.SpanStart, mark.Kind));
        }

        var marksByBlock = located
            .GroupBy(m => m.Block)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(m => m.Index).ThenBy(m => m.Position).Select(m => (m.Index, m.Kind)).ToList());
        return new Search(graph, local, origin, marksByBlock).Worst();
    }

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
    // Operations.Length: the first operation in block order whose syntax contains the node. A
    // node inside a nested lambda maps to the operation that contains the lambda, so a release
    // counts where the delegate is made.
    //
    // A node that no operation contains maps to the last operation in block order inside it.
    // `return s;` is one: its only operation is the branch value `s`, and that is where the
    // return happens.
    private static (int Block, int Index)? Locate(ControlFlowGraph graph, SyntaxNode node)
    {
        (int Block, int Index)? inside = null;
        foreach (var block in graph.Blocks)
        {
            var index = 0;
            foreach (var operation in OperationsOf(block))
            {
                var syntax = operation.Syntax;
                if (syntax.SyntaxTree == node.SyntaxTree)
                {
                    if (syntax.Span.Contains(node.Span))
                        return (block.Ordinal, index);
                    if (node.Span.Contains(syntax.Span))
                        inside = (block.Ordinal, index);
                }

                index++;
            }
        }

        return inside;
    }

    // A block's operations followed by its branch value, which runs last.
    private static IEnumerable<IOperation> OperationsOf(BasicBlock block)
        => block.BranchValue is { } value ? block.Operations.Append(value) : block.Operations;

    // One search over one graph: a depth-first walk over the states (block, transferred flag),
    // which keeps loops finite.
    private sealed class Search(
        ControlFlowGraph graph,
        ILocalSymbol local,
        (int Block, int Index) origin,
        Dictionary<int, List<(int Index, PathMarkKind Kind)>> marks)
    {
        private readonly Dictionary<ControlFlowRegion, bool> _finallyReleases = [];
        private ILookup<CaptureId, IOperation>? _captures;

        // The worst outcome over the paths from just after the origin, or null when a path takes
        // a branch the search does not model. A path that ends in a throw has no outcome, so a
        // local whose every path throws is released.
        public PathOutcome? Worst()
        {
            var worst = PathOutcome.Released;
            var visited = new HashSet<(int Block, bool Transferred)>();
            var pending = new Stack<(BasicBlock Block, int From, bool Transferred)>();
            pending.Push((graph.Blocks[origin.Block], origin.Index + 1, false));

            while (pending.Count > 0)
            {
                var (block, from, transferred) = pending.Pop();
                switch (Walk(block, from, ref transferred))
                {
                    case Ending.Released:
                        continue;
                    case Ending.Lost when transferred:
                        worst = PathOutcome.Transferred;
                        continue;
                    case Ending.Lost:
                        return PathOutcome.Leaked;
                }

                // Each branch out of the block starts a path of its own, so one that ends in a
                // released finally or a throw does not end the others.
                foreach (var branch in BranchesTaken(block))
                {
                    switch (Follow(branch))
                    {
                        case Ending.Unmodelled:
                            return null;
                        case Ending.None when branch.Destination is { } successor
                                              && visited.Add((successor.Ordinal, transferred)):
                            pending.Push((successor, 0, transferred));
                            break;
                    }
                }
            }

            return worst;
        }

        private enum Ending { None, Released, Lost, Unmodelled }

        // Walks the marks of `block` from operation index `from` and says how the path ends
        // there, or None when it goes on out of the block. Reaching the exit loses the value, and
        // so does reaching the origin's block again before the origin: the next run of the
        // declaration overwrites a value nothing released.
        private Ending Walk(BasicBlock block, int from, ref bool transferred)
        {
            var reentered = block.Ordinal == origin.Block && from == 0;
            var until = reentered ? origin.Index : int.MaxValue;
            if (marks.TryGetValue(block.Ordinal, out var here))
            {
                foreach (var (index, kind) in here)
                {
                    if (index < from || index >= until)
                        continue;
                    if (kind == PathMarkKind.FullRelease)
                        return Ending.Released;
                    if (kind == PathMarkKind.Write)
                        return Ending.Lost;
                    transferred = true;
                }
            }

            return reentered || block.Kind == BasicBlockKind.Exit ? Ending.Lost : Ending.None;
        }

        // How a path that takes `branch` ends: None when it goes on to the branch's destination,
        // and for a throw, which ends the path with no outcome because exception paths are not
        // followed. A branch that leaves a try region runs its finally blocks, and a finally
        // region that releases on every path through it releases the value for the branch.
        private Ending Follow(ControlFlowBranch branch) => branch.Semantics switch
        {
            ControlFlowBranchSemantics.Throw or ControlFlowBranchSemantics.Rethrow
                or ControlFlowBranchSemantics.ProgramTermination => Ending.None,
            ControlFlowBranchSemantics.Regular or ControlFlowBranchSemantics.Return =>
                branch.FinallyRegions.Any(FinallyReleases) ? Ending.Released
                : branch.Destination is null ? Ending.Unmodelled
                : Ending.None,
            // The end of a finally or filter region, whose continuation depends on how the region
            // was entered, and invalid code.
            _ => Ending.Unmodelled,
        };

        // Whether every path from the finally region's first block to its end passes a full
        // release. It is the same walk confined to the region: a write or the region's end
        // without a release fails, and a throw has no outcome. A wrapper hand-off does not count,
        // since only a full release in the finally releases for the branch.
        private bool FinallyReleases(ControlFlowRegion region)
        {
            if (_finallyReleases.TryGetValue(region, out var known))
                return known;

            var releases = true;
            var visited = new HashSet<int> { region.FirstBlockOrdinal };
            var pending = new Stack<BasicBlock>([graph.Blocks[region.FirstBlockOrdinal]]);
            while (releases && pending.Count > 0)
            {
                var block = pending.Pop();
                var deciding = marks.TryGetValue(block.Ordinal, out var here)
                    && here.FindIndex(m => m.Kind != PathMarkKind.WrapperHandOff) is >= 0 and var at
                        ? here[at].Kind
                        : PathMarkKind.WrapperHandOff;
                if (deciding != PathMarkKind.WrapperHandOff)
                {
                    releases = deciding == PathMarkKind.FullRelease;
                    continue;
                }

                foreach (var branch in BranchesTaken(block))
                {
                    if (branch.Semantics is ControlFlowBranchSemantics.Throw or ControlFlowBranchSemantics.Rethrow
                        or ControlFlowBranchSemantics.ProgramTermination)
                    {
                        continue;
                    }

                    if (branch.FinallyRegions.Any(FinallyReleases))
                        continue;
                    if (branch.Semantics != ControlFlowBranchSemantics.Regular
                        || branch.Destination is not { } destination
                        || destination.Ordinal < region.FirstBlockOrdinal
                        || destination.Ordinal > region.LastBlockOrdinal)
                    {
                        releases = false;
                        break;
                    }

                    if (visited.Add(destination.Ordinal))
                        pending.Push(destination);
                }
            }

            _finallyReleases[region] = releases;
            return releases;
        }

        // The branches a path out of `block` can take. A conditional branch is not followed on
        // the edge where the local is null: nothing is held there, so there is nothing to
        // release. This is what lets `s?.Dispose()` and `if (s != null) s.Dispose();` release.
        private IEnumerable<ControlFlowBranch> BranchesTaken(BasicBlock block)
        {
            if (block.ConditionKind == ControlFlowConditionKind.None)
            {
                if (block.FallThroughSuccessor is { } only)
                    yield return only;
                yield break;
            }

            var conditionalWhen = block.ConditionKind == ControlFlowConditionKind.WhenTrue;
            var nullWhen = NullWhen(block.BranchValue!);
            if (nullWhen != conditionalWhen && block.ConditionalSuccessor is { } conditional)
                yield return conditional;
            if (nullWhen != !conditionalWhen && block.FallThroughSuccessor is { } fallThrough)
                yield return fallThrough;
        }

        // The value of `condition` when the local is null, or null when it is not a null test of
        // the local: `s == null`, `s != null`, `s is null`, `s is not null`, `s is { }`, or the
        // null check the graph makes for `?.` and `??` on a capture of the local.
        private bool? NullWhen(IOperation condition) => WithoutConversions(condition) switch
        {
            IIsNullOperation test when IsLocal(test.Operand) => true,
            IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals, OperatorMethod: null } comparison
                when IsNullLiteral(comparison.RightOperand) && IsLocal(comparison.LeftOperand)
                     || IsNullLiteral(comparison.LeftOperand) && IsLocal(comparison.RightOperand) =>
                comparison.OperatorKind == BinaryOperatorKind.Equals,
            IIsPatternOperation test when IsLocal(test.Value) => test.Pattern switch
            {
                IConstantPatternOperation constant when IsNullLiteral(constant.Value) => true,
                INegatedPatternOperation { Pattern: IConstantPatternOperation constant } when IsNullLiteral(constant.Value) => false,
                IRecursivePatternOperation { DeclaredSymbol: null, DeconstructionSubpatterns.IsEmpty: true, PropertySubpatterns.IsEmpty: true } empty
                    when SymbolEqualityComparer.Default.Equals(empty.MatchedType, empty.InputType) => false,
                _ => null,
            },
            _ => null,
        };

        // Whether `operand` reads the local, directly or through a flow capture whose every
        // captured value is the local.
        private bool IsLocal(IOperation operand) => WithoutConversions(operand) switch
        {
            ILocalReferenceOperation read => SymbolEqualityComparer.Default.Equals(read.Local, local),
            IFlowCaptureReferenceOperation capture => Captures[capture.Id] is var values
                && values.Any()
                && values.All(v => WithoutConversions(v) is ILocalReferenceOperation read
                    && SymbolEqualityComparer.Default.Equals(read.Local, local)),
            _ => false,
        };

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
