using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace RoslynCodeLens.Tools;

// The every-path search over the control-flow graph that decides whether a disposable local is
// released on each normal path from its declaration, not only on some. One instance serves one
// method body and builds each function's graph at most once.
internal sealed class HandOffPaths(SemanticModel semanticModel, int budget = HandOffPaths.DefaultBudget)
{
    // The states one search may visit, over the main walk and the walks through finally
    // regions together. Each place can double the states a join can reach, so a method with
    // many independently cleared containers could otherwise need millions.
    internal const int DefaultBudget = 100_000;

    private readonly Dictionary<ISymbol, ControlFlowGraph?> _graphs = new(SymbolEqualityComparer.Default);

    // Each value of a local is searched from its own start with the same marks, so a node is
    // looked up in its graph many times.
    private readonly Dictionary<(ControlFlowGraph Graph, SyntaxNode Node), (int Block, int Index)?> _located = [];

    // The worst outcome over every normal path from just after `start` (a declarator or an
    // assignment) in the function declaring `local`, or null when `start` or a mark cannot be
    // mapped onto that function's graph. A guess would turn into a finding nobody can justify,
    // so the caller keeps its own answer then. `places` says which locals hold the value on a
    // path, see PlaceMap; without it `local` is the only place. With `releasedAtExit`, what
    // `local` holds when the function ends is released, by a delegate that reads it later.
    public PathOutcome? WorstPath(
        ILocalSymbol local, SyntaxNode start, IReadOnlyList<PathMark> marks, PlaceMap? places = null, bool releasedAtExit = false)
    {
        if (GraphOf(local.ContainingSymbol, start) is not { } graph || Locate(graph, start) is not { } origin)
            return null;

        var located = new List<(int Block, int Position, Located Mark)>(marks.Count);
        var refills = new List<Located>();
        foreach (var mark in marks)
        {
            if (Locate(graph, mark.Node) is not { } at)
                return null;
            if (at == origin)
            {
                // A fill by the origin itself, `s = new Wrap(s)` in a loop, happens when a later
                // pass runs it again. Any other mark at the origin's own operation, as in
                // `Use(s = Make())`, cannot be ordered against it, so the search would have to
                // drop it.
                if (mark.Kind is not (PathMarkKind.Set or PathMarkKind.Clear or PathMarkKind.Refer) || mark.Node != start)
                    return null;
                refills.Add(new Located(at.Index, mark.Kind, mark.Place, mark.From, mark.Requires, mark.Wrapped, Nulls: false, mark.Joins, mark.Through, mark.References));
                continue;
            }

            // Within one operation a write takes effect where it ends, after its right-hand side
            // and arguments: `s = Keep(s)` reads `s` before it replaces it.
            var position = mark.Kind is PathMarkKind.Set or PathMarkKind.Clear or PathMarkKind.Refer ? mark.Node.Span.End : mark.Node.SpanStart;
            var nulls = mark.Kind == PathMarkKind.Clear && IsNullWrite(mark.Node);
            located.Add((at.Block, position, new Located(at.Index, mark.Kind, mark.Place, mark.From, mark.Requires, mark.Wrapped, nulls, mark.Joins, mark.Through, mark.References)));
        }

        var marksByBlock = located
            .GroupBy(m => m.Block)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(m => m.Mark.Index).ThenBy(m => m.Position).Select(m => m.Mark).ToList());
        return new Search(
            graph, places ?? PlaceMap.Single(local), origin, marksByBlock, refills, FinalliesOutlivedBy(local, start), releasedAtExit,
            semanticModel, budget).Worst();
    }

    // How many finally blocks around `start`, counted from the innermost, `local` is declared
    // outside of, so that it still holds its value when they end.
    private static int FinalliesOutlivedBy(ILocalSymbol local, SyntaxNode start)
        => start.Ancestors().OfType<FinallyClauseSyntax>()
            .TakeWhile(around => !local.DeclaringSyntaxReferences.Any(r => around.Span.Contains(r.Span)))
            .Count();

    // A mark placed in its block: the operation index it runs at, and its effect, with `Nulls`
    // set on a Clear that writes a null constant to a local, and `Joins` on a Set that adds to
    // the Set before it, see PathMark.
    [StructLayout(LayoutKind.Auto)]
    private readonly record struct Located(
        int Index, PathMarkKind Kind, int Place, ulong From, ulong Requires, bool Wrapped, bool Nulls, bool Joins,
        ulong Through, ReferenceChange? References);

    // Whether the write `node` stores a null constant in a local, `s = null` or `s = default`,
    // so that the local is known to be null after it. A null stored in an array element,
    // `items[0] = null`, says nothing about any local.
    private bool IsNullWrite(SyntaxNode node)
        => semanticModel.GetOperation(node) is ISimpleAssignmentOperation
        {
            Target: ILocalReferenceOperation,
            Value.ConstantValue: { HasValue: true, Value: null },
        };

    // The graph of the innermost function that declares the local: the member's own graph, or
    // the graph of the lambda or local function nested in it. A local declared in a lambda has
    // its own paths there, and falling back to the member would leave those unchecked.
    // Whether the graph block that runs `node` in `function` is reachable, or null when the graph
    // cannot place it. Unreachable code keeps its blocks, so the incrementor of
    // `for (; false; s = new X()) { }` is found, and found unreachable.
    public bool? IsReachable(ISymbol function, SyntaxNode node)
        => GraphOf(function, node) is { } graph && Locate(graph, node) is { } at
            ? graph.Blocks[at.Block].IsReachable
            : null;

    // Whether every path in `function` that reaches `start` runs one of `nodes` first, or null
    // when the graph cannot place `start` or a node. An exception is followed only into a catch
    // that holds `start`, which it can reach before any node has run.
    public bool? RunsOneBefore(ISymbol function, IReadOnlyCollection<SyntaxNode> nodes, SyntaxNode start)
    {
        if (GraphOf(function, start) is not { } graph
            || Locate(graph, start) is not { } target
            || nodes.Any(node => Locate(graph, node) is null))
        {
            return null;
        }

        var passed = nodes
            .Select(node => Locate(graph, node)!.Value)
            .GroupBy(at => at.Block)
            .ToDictionary(g => g.Key, g => g.Min(at => at.Index));
        return !ReachesPastNone(graph, graph.Blocks[0], target, passed);
    }

    // Whether a path from the start of `from` reaches `target` without running a node of
    // `passed`, which maps a block to the index of its first one.
    private static bool ReachesPastNone(
        ControlFlowGraph graph, BasicBlock from, (int Block, int Index) target, Dictionary<int, int> passed)
    {
        var seen = new HashSet<int> { from.Ordinal };
        var pending = new Stack<BasicBlock>([from]);
        while (pending.TryPop(out var block))
        {
            var stopsAt = passed.TryGetValue(block.Ordinal, out var first) ? first : int.MaxValue;
            if (block.Ordinal == target.Block && target.Index <= stopsAt)
                return true;

            // What runs in the block before the first node may still throw.
            var entries = stopsAt == int.MaxValue ? Successors(block).Concat(Handlers(block))
                : stopsAt > 0 ? Handlers(block)
                : [];
            foreach (var next in entries)
            {
                if (seen.Add(next.Ordinal))
                    pending.Push(next);
            }
        }

        return false;

        IEnumerable<BasicBlock> Successors(BasicBlock block)
        {
            foreach (var branch in new[] { block.ConditionalSuccessor, block.FallThroughSuccessor }.OfType<ControlFlowBranch>())
            {
                var stopped = false;
                foreach (var region in branch.FinallyRegions)
                {
                    var entry = graph.Blocks[region.FirstBlockOrdinal];
                    if (Holds(region, target.Block))
                        yield return entry;
                    // A finally that always runs a node ends the paths through it.
                    if (!ReachesPastNone(graph, entry, (region.LastBlockOrdinal, int.MaxValue), passed))
                    {
                        stopped = true;
                        break;
                    }
                }

                if (!stopped && branch.Destination is { } destination)
                    yield return destination;
            }
        }

        // The catches around `block` that hold the target.
        IEnumerable<BasicBlock> Handlers(BasicBlock block)
        {
            for (var region = block.EnclosingRegion; region is not null; region = region.EnclosingRegion)
            {
                if (region is not { Kind: ControlFlowRegionKind.Try, EnclosingRegion: { Kind: ControlFlowRegionKind.TryAndCatch } around })
                    continue;
                foreach (var handler in around.NestedRegions.Where(h => !ReferenceEquals(h, region) && Holds(h, target.Block)))
                    yield return graph.Blocks[handler.FirstBlockOrdinal];
            }
        }

        static bool Holds(ControlFlowRegion region, int block)
            => region.FirstBlockOrdinal <= block && block <= region.LastBlockOrdinal;
    }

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
    private (int Block, int Index)? Locate(ControlFlowGraph graph, SyntaxNode node)
    {
        if (!_located.TryGetValue((graph, node), out var at))
            _located[(graph, node)] = at = FindIn(graph, node);
        return at;
    }

    private static (int Block, int Index)? FindIn(ControlFlowGraph graph, SyntaxNode node)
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
    // holding), which keeps loops finite. A search that visits more than `budget` states gives
    // up with null, the same answer as a path it cannot model, unless a leak was proven first.
    private sealed class Search(
        ControlFlowGraph graph,
        PlaceMap places,
        (int Block, int Index) origin,
        Dictionary<int, List<Located>> marks,
        List<Located> refills,
        int outlivedFinallies,
        bool releasedAtExit,
        SemanticModel semanticModel,
        int budget)
    {
        private readonly Dictionary<(ControlFlowRegion Region, Holding Holding), HashSet<PathEnd>> _finallyEnds = [];
        private readonly Dictionary<ILocalSymbol, bool> _unchanged = new(SymbolEqualityComparer.Default);
        private ILookup<CaptureId, IOperation>? _captures;
        private int _visits;

        // Counts one visited state, and says whether the budget is spent.
        private bool Exhausted() => ++_visits > budget;

        // The worst outcome over the paths from just after the origin, or null when a path takes
        // a branch the search does not model. A path whose throw leaves the function has no
        // outcome, so a local whose every path does that is released. The verdict does not depend
        // on the order the paths are walked in: a path that loses the value without a wrapper
        // hand-off is a leak whatever the other paths do, so it decides at once. Otherwise an
        // unmodelled path gives null, and only then do transferred and released paths count.
        public PathOutcome? Worst()
        {
            var worst = PathOutcome.Released;
            var unmodelled = false;
            var visited = new HashSet<(int Block, bool Transferred, Holding Holding)>();
            var pending = new Stack<(BasicBlock Block, int From, bool Transferred, Holding Holding)>();
            pending.Push((graph.Blocks[origin.Block], origin.Index + 1, false, new Holding(Held: 1, Wrapped: 0, KnownNull: 0, References: 0)));

            while (pending.Count > 0)
            {
                // A leak found so far has already returned, so running out leaves nothing proven.
                if (Exhausted())
                    return null;

                var (block, from, transferred, holding) = pending.Pop();
                var ends = Walk(block, from, ref transferred, ref holding) is var ending and not Ending.None
                    ? [new PathEnd(ending, transferred, holding)]
                    : BranchEnds(block, transferred, holding);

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
                        case Ending.None or Ending.Caught when end.Destination is { } successor:
                            var entered = Entering(successor, end.Holding);
                            if (visited.Add((successor.Ordinal, end.Transferred, entered)))
                                pending.Push((successor, 0, end.Transferred, entered));
                            break;
                    }
                }
            }

            return unmodelled ? null : worst;
        }

        // How a path ends, or with None or Caught and a destination, where it goes on, whether it
        // has passed a wrapper hand-off by then, and which places hold the value. Caught is a throw
        // that goes on in a catch, and so past the end of any finally between them.
        private readonly record struct PathEnd(
            Ending Ending, bool Transferred, Holding Holding = default, BasicBlock? Destination = null);

        private enum Ending { None, Caught, Released, Lost, Unmodelled }

        // Which places hold the value on a path, as masks over place indexes: `Held`, the places
        // that hold it; `Wrapped`, those of them that hold a wrapper of it, as `s` after
        // `s = new BufferedStream(s)`; `KnownNull`, the places whose local is known to be null
        // after a write of a null constant; `References`, a mask over references instead, those
        // that stand, see ReferenceChange. One to an object that does not hold the value is
        // never set: it says nothing, and would only multiply the states. `Caught` is what the
        // catch the path is in took, for a `throw;` there, see ThrownBy.
        [StructLayout(LayoutKind.Auto)]
        private readonly record struct Holding(ulong Held, ulong Wrapped, ulong KnownNull, ulong References, Caught? Caught = null);

        // `Outer` is what the next catch around `By` took, when the path went through that one too.
        private sealed record Caught(ControlFlowRegion By, Thrown Exception, Caught? Outer);

        // The type of a thrown exception, null when unknown. With `Exact` it is the type of the
        // object itself, as in `throw new IOException()`, and otherwise the object may also be of
        // a type derived from it. It is of none of the types in `Passed`, those of the catches it
        // went past, and also of each type in `Taken`: a catch for a type parameter that took it
        // says more than `Type` can.
        private sealed record Thrown(ITypeSymbol? Type, bool Exact, Types? Passed = null, Types? Taken = null);

        // A linked record, because states are compared by value.
        private sealed record Types(ITypeSymbol? Type, Types? Before);

        // `holding` for a path that goes on in `block`.
        private static Holding Entering(BasicBlock block, in Holding holding)
            => holding with { Caught = CaughtAround(block, holding.Caught) };

        // What a catch took no longer matters outside that catch.
        private static Caught? CaughtAround(BasicBlock block, Caught? caught)
        {
            while (caught is not null && !IsIn(caught.By, block))
                caught = caught.Outer;
            return caught;
        }

        private static bool IsIn(ControlFlowRegion region, BasicBlock block)
            => region.FirstBlockOrdinal <= block.Ordinal && block.Ordinal <= region.LastBlockOrdinal;

        // Whether the value reaches the path: some local place holds it together with every
        // place it needs, see PlaceMap.Reaches. A path the value no longer reaches cannot release
        // it any more, so its normal end is a loss.
        private bool Reaches(in Holding holding)
        {
            foreach (var needed in places.Reaches)
            {
                if ((needed & ~holding.Held) == 0)
                    return true;
            }

            return false;
        }

        // Walks the marks of `block` from operation index `from` and says how the path ends
        // there, or None when it goes on out of the block. Reaching the exit loses the value.
        //
        // Reaching the origin's block again runs the origin again, which writes a new value into
        // place 0: for the value being followed that is a Clear of place 0. The path goes on with
        // the other places, as `previous` in a loop that runs `var previous = current;
        // current = new();`, and has lost the value only when no place still reaches it. An origin
        // that wraps what it reads, `s = new Wrap(s)`, keeps the value in place 0 instead, see
        // Refilled.
        //
        // A Set and a Clear change which places hold the value, so a release counts only while
        // every place it requires holds it. The loss counts where the path ends: a path that goes on to a throw nothing in the
        // function catches has no outcome, and one that completes normally is lost, whatever it
        // does with a new value.
        private Ending Walk(BasicBlock block, int from, ref bool transferred, ref Holding holding)
        {
            marks.TryGetValue(block.Ordinal, out var here);
            if (block.Ordinal == origin.Block && from == 0)
            {
                if (Apply(here, 0, origin.Index, ref transferred, ref holding) is not Ending.None and var before)
                    return before;
                holding = Refilled(holding);
                if (!Reaches(holding))
                    return Ending.Lost;
                from = origin.Index + 1;
            }

            if (Apply(here, from, int.MaxValue, ref transferred, ref holding) is not Ending.None and var ending)
                return ending;
            if (block.Kind != BasicBlockKind.Exit)
                return Ending.None;
            if (!releasedAtExit || (holding.Held & 1) == 0)
                return Ending.Lost;

            // What is released is the wrapper, as for a full release, see Apply.
            if ((holding.Wrapped & 1) == 0)
                return Ending.Released;
            transferred = true;
            return Ending.Lost;
        }

        // What the places hold after the origin runs again: place 0 holds the new value, which
        // holds the followed one only when a mark of the origin itself fills it from a place that
        // still does.
        private Holding Refilled(in Holding holding)
        {
            var after = Cleared(holding, 0, nulls: false);
            foreach (var mark in refills)
            {
                if (mark.References is { } change)
                    after = Referred(after, change);
                else if (mark.Kind == PathMarkKind.Clear)
                    after = Cleared(after, mark.Place, nulls: false);
                else if ((mark.From & ~holding.Held) == 0)
                    after = after with { Held = after.Held | (1UL << mark.Place), Wrapped = WrappedAfter(holding, after, mark) };
            }

            return WithoutIdleReferences(after);
        }

        private static ulong WrappedAfter(in Holding before, in Holding after, in Located mark)
            => mark.Wrapped || (mark.From & before.Wrapped) != 0 ? after.Wrapped | (1UL << mark.Place) : after.Wrapped;

        // Applies the marks of one block whose operation index is in [from, until), and says
        // whether a full release ended the path there.
        private Ending Apply(List<Located>? here, int from, int until, ref bool transferred, ref Holding holding)
        {
            if (here is null)
                return Ending.None;

            foreach (var mark in here)
            {
                if (mark.Index < from || mark.Index >= until)
                    continue;
                switch (mark.Kind)
                {
                    case PathMarkKind.Set:
                        holding = WithoutIdleReferences(Filled(holding, mark));
                        continue;
                    case PathMarkKind.Clear:
                        if (mark.Through == 0 || (mark.Through & holding.References) != 0)
                            holding = WithoutIdleReferences(Cleared(holding, mark.Place, mark.Nulls));
                        continue;
                    case PathMarkKind.Refer:
                        holding = WithoutIdleReferences(Referred(holding, mark.References!));
                        continue;
                }

                if ((mark.Requires & ~holding.Held) != 0)
                    continue;

                // A full release through a place that holds a wrapper hands the wrapper on: the
                // value goes with it, so the path is transferred, not released.
                if (mark.Kind == PathMarkKind.FullRelease && (mark.Requires & holding.Wrapped) == 0)
                    return Ending.Released;
                transferred = true;
            }

            return Ending.None;
        }

        // `t = s`, `new[] { s }` or `s = new BufferedStream(s)`: the place holds the value exactly
        // when every place it is filled from does, and holds a wrapper of it when the fill wraps
        // or a place it is filled from holds one. The wrapper is not null, but it does not bring
        // back a value already lost. A joining Set, see PathMark, only adds: a fill that does not
        // hold the value leaves what the Sets before it at the node gave.
        private static Holding Filled(in Holding holding, in Located mark)
        {
            var bit = 1UL << mark.Place;
            var holds = (mark.From & ~holding.Held) == 0;
            if (mark.Joins && !holds)
                return holding;
            var wrapped = holds && (mark.Wrapped || (mark.From & holding.Wrapped) != 0);
            return holding with
            {
                Held = holds ? holding.Held | bit : holding.Held & ~bit,
                Wrapped = wrapped ? holding.Wrapped | bit : holding.Wrapped & ~bit,
                KnownNull = holding.KnownNull & ~bit,
            };
        }

        // Any other write to a place's local, or a change that empties a container: the place no
        // longer holds the value, and after a write of a null constant its local is known null.
        private static Holding Cleared(in Holding holding, int place, bool nulls)
        {
            var bit = 1UL << place;
            return holding with
            {
                Held = holding.Held & ~bit,
                Wrapped = holding.Wrapped & ~bit,
                KnownNull = nulls ? holding.KnownNull | bit : holding.KnownNull & ~bit,
            };
        }

        // What refers to what after a node that changes it. Every copy reads the references from
        // before the node, as `(a, b) = (b, a)` does.
        private static Holding Referred(in Holding holding, ReferenceChange change)
        {
            var after = (holding.References & ~change.Drops) | change.Gives;
            foreach (var (from, to) in change.Copies)
            {
                if ((holding.References & from) != 0)
                    after |= to;
            }

            return holding with { References = after };
        }

        private Holding WithoutIdleReferences(in Holding holding)
        {
            var standing = holding.References;
            if (standing == 0)
                return holding;
            foreach (var (place, references) in places.Objects)
            {
                if ((holding.Held & (1UL << place)) == 0)
                    standing &= ~references;
            }

            return holding with { References = standing };
        }

        // How the paths that leave `block` end, one or more per branch taken. A throw goes on in
        // each catch in this function that may take it, and one that leaves the function has no
        // outcome, see ThrowEnds. A branch that leaves a try region first runs its finally
        // regions, see ThroughFinallies; the paths that come out of them go on to the branch's
        // destination. An exception that a call throws is not followed.
        private List<PathEnd> BranchEnds(BasicBlock block, bool transferred, in Holding holding)
        {
            var ends = new List<PathEnd>();
            foreach (var branch in BranchesTaken(block, holding))
            {
                switch (branch.Semantics)
                {
                    case ControlFlowBranchSemantics.Throw or ControlFlowBranchSemantics.Rethrow:
                        ends.AddRange(ThrowEnds(block, branch.Semantics, transferred, holding));
                        continue;
                    case ControlFlowBranchSemantics.ProgramTermination:
                        continue;
                    case ControlFlowBranchSemantics.StructuredExceptionHandling when FinallyAroundOriginEndingAt(block) is var (region, depth):
                        if (depth < outlivedFinallies)
                            ends.AddRange(EndsAfterFinally(region, transferred, holding));
                        else
                            // The local is declared in this finally, so its scope ends with it.
                            ends.Add(new PathEnd(Ending.Lost, transferred, holding));
                        continue;
                    case not (ControlFlowBranchSemantics.Regular or ControlFlowBranchSemantics.Return):
                        // The end of a filter region, or of a finally the origin is not in,
                        // whose continuation depends on how the region was entered, and invalid
                        // code.
                        ends.Add(new PathEnd(Ending.Unmodelled, transferred, holding));
                        continue;
                }

                ends.AddRange(EndsAt(branch, ranFinallies: 0, transferred, holding));
            }

            return ends;
        }

        // The paths that take `branch`, through the finally regions it runs after the first
        // `ranFinallies`, to its destination.
        private IEnumerable<PathEnd> EndsAt(ControlFlowBranch branch, int ranFinallies, bool transferred, Holding holding)
            => ThroughFinallies(branch.FinallyRegions.Skip(ranFinallies), transferred, holding).Select(end =>
                end.Ending != Ending.None ? end
                : branch.Destination is { } destination ? end with { Destination = destination }
                : end with { Ending = Ending.Unmodelled });

        // The paths a throw at the end of `block` takes, one or more per catch that may take it.
        // Where the search does not know every such catch, see RoutesOf, a value still held gets
        // no outcome there, so that nothing is reported on a guess, and one already lost is
        // unmodelled.
        private IEnumerable<PathEnd> ThrowEnds(
            BasicBlock block, ControlFlowBranchSemantics semantics, bool transferred, Holding holding)
        {
            var thrown = ThrownBy(block, semantics, holding.Caught);
            var routes = RoutesOf(block, thrown, out var beforeFilter);
            var ends = routes.SelectMany(route => EndsAt(route, ranFinallies: 0, transferred, holding));
            return beforeFilter is null || Reaches(holding) ? ends : ends.Append(new PathEnd(Ending.Unmodelled, transferred, holding));
        }

        // The paths that take `route`, through the finally regions it runs after the first
        // `ranFinallies`, into its catch. Without a catch the exception leaves the function, which
        // has no outcome, so only a path that ends in one of the finally regions counts: one that
        // throws there replaces the exception, and a catch may take the new one.
        private IEnumerable<PathEnd> EndsAt(Route route, int ranFinallies, bool transferred, Holding holding)
        {
            var ends = ThroughFinallies(route.Finallies.Skip(ranFinallies), transferred, holding);
            if (route.Catch is not { } handler)
                return ends.Where(end => end.Ending != Ending.None);

            var entry = graph.Blocks[handler.FirstBlockOrdinal];
            return ends.Select(end =>
                end.Ending != Ending.None ? end
                : new PathEnd(
                    Ending.Caught,
                    end.Transferred,
                    end.Holding with { Caught = new Caught(handler, route.Exception, CaughtAround(entry, end.Holding.Caught)) },
                    entry));
        }

        // How the paths go on after the finally `region` that holds the origin, for a local
        // declared outside it: along each branch that runs the region, and into each catch of a
        // throw that runs it on the way. Which of them the path entered by is not known, so all
        // count, as both edges of a condition do. An entry by an exception that leaves the
        // function, or that a call throws, has no outcome, and one through an inner finally that
        // always throws never gets here, see MayComplete. A branch in dead code runs nothing,
        // unless the origin is in dead code itself: its value goes where that code would go.
        private IEnumerable<PathEnd> EndsAfterFinally(ControlFlowRegion region, bool transferred, Holding holding)
        {
            foreach (var block in graph.Blocks.Where(b => b.IsReachable || !graph.Blocks[origin.Block].IsReachable))
            {
                foreach (var branch in new[] { block.ConditionalSuccessor, block.FallThroughSuccessor }.OfType<ControlFlowBranch>())
                {
                    IEnumerable<PathEnd> ends = [];
                    if (branch.Semantics is ControlFlowBranchSemantics.Regular or ControlFlowBranchSemantics.Return)
                    {
                        if (branch.FinallyRegions.IndexOf(region) is >= 0 and var ran && MayComplete(branch.FinallyRegions.Take(ran)))
                            ends = EndsAt(branch, ran + 1, transferred, holding);
                    }
                    else if (branch.Semantics is ControlFlowBranchSemantics.Throw or ControlFlowBranchSemantics.Rethrow)
                    {
                        ends = RoutesOf(block, ThrownBy(block, branch.Semantics, caught: null), out var beforeFilter)
                            .Where(route => Runs(route.Finallies))
                            .SelectMany(route => EndsAt(route, route.Finallies.IndexOf(region) + 1, transferred, holding));
                        // As in ThrowEnds.
                        if (beforeFilter is not null && !Reaches(holding) && Runs(beforeFilter))
                            ends = ends.Append(new PathEnd(Ending.Unmodelled, transferred, holding));
                    }

                    foreach (var end in ends)
                        yield return end;
                }
            }

            bool Runs(List<ControlFlowRegion> finallies)
                => finallies.Contains(region) && MayComplete(finallies.TakeWhile(r => r != region));
        }

        // Whether a path through all of `regions` may come out at the end, for a value that is not
        // created yet. A throw in them goes elsewhere, and may run the origin on its way there,
        // which ends the walk as lost.
        private bool MayComplete(IEnumerable<ControlFlowRegion> regions)
            => ThroughFinallies(regions, transferred: false, holding: default)
                .Any(end => end.Ending is Ending.None or Ending.Unmodelled);

        // What the throw at the end of `block` throws. A `throw;`, or a throw of the variable of a
        // catch, throws what that catch took: the exception the path came in with, or, when the
        // path started in the catch, something of the type it catches that no catch before it
        // takes. For any other value see ValueThrown.
        private Thrown ThrownBy(BasicBlock block, ControlFlowBranchSemantics semantics, Caught? caught)
        {
            // Only a `throw;` has no value.
            ILocalSymbol? variable = null;
            var value = semantics == ControlFlowBranchSemantics.Throw ? ValueThrown(block.BranchValue!, out variable) : null;
            var handler = value is null || variable is not null && HoldsWhatItsCatchTook(variable) ? CatchAround(block, variable) : null;
            if (handler is null)
                return value ?? new Thrown(null, Exact: false);

            for (; caught is not null; caught = caught.Outer)
            {
                if (ReferenceEquals(caught.By, handler))
                    return caught.Exception;
            }

            var clause = handler.EnclosingRegion!.Kind == ControlFlowRegionKind.FilterAndHandler ? handler.EnclosingRegion : handler;
            var passed = clause.EnclosingRegion!.NestedRegions
                .TakeWhile(before => !ReferenceEquals(before, clause))
                .Where(before => before.Kind == ControlFlowRegionKind.Catch)
                .Aggregate((Types?)null, (types, before) => new Types(before.ExceptionType, types));
            return new Thrown(handler.ExceptionType, Exact: false, passed);
        }

        // What `throw value` throws, following the casts around the value from the inside out. A
        // new object keeps its exact type through them, or fails one to a type it cannot be of, see
        // MayBe: an `as` then gives null, any other cast throws an InvalidCastException. Throwing
        // null throws a NullReferenceException. Any other value is taken for one of its type, not
        // null, and a cast that narrows the type succeeds. `variable` is the local that is thrown,
        // when no cast narrows it.
        private Thrown ValueThrown(IOperation value, out ILocalSymbol? variable)
        {
            var casts = new Stack<IConversionOperation>();
            while (value is IConversionOperation { OperatorMethod: null } cast)
            {
                casts.Push(cast);
                value = cast.Operand;
            }

            variable = (value as ILocalReferenceOperation)?.Local;
            var isNull = value.ConstantValue is { HasValue: true, Value: null };
            var isNew = value is IObjectCreationOperation;
            var type = value.Type;
            foreach (var cast in casts)
            {
                if (isNull || DerivesFrom(type!, cast.Type!))
                    continue;

                if (!isNew)
                {
                    type = cast.Type;
                    variable = null;
                }
                else if (!MayBe(type!, cast.Type!))
                {
                    if (!cast.IsTryCast)
                        return Known("System.InvalidCastException");
                    isNull = true;
                }
            }

            return isNull ? Known("System.NullReferenceException") : new Thrown(type, Exact: isNew);

            Thrown Known(string name) => new(semanticModel.Compilation.GetTypeByMetadataName(name), Exact: true);
        }

        // Whether an object of exactly the type `created` may be a `target`. For a type parameter it
        // has to meet the constraints. A generic type that mentions a type parameter may be the one
        // `created` derives from or implements, as `IComparable<T>` is for some `T`.
        private bool MayBe(ITypeSymbol created, ITypeSymbol target)
        {
            if (target is ITypeParameterSymbol parameter)
                return parameter.ConstraintTypes.All(constraint => MayBe(created, constraint));
            if (target.TypeKind is not (TypeKind.Class or TypeKind.Interface)
                || semanticModel.Compilation.ClassifyCommonConversion(created, target).IsImplicit)
            {
                return true;
            }

            return (MentionsTypeParameter(target) || MentionsTypeParameter(created))
                && (created.AllInterfaces.Any(IsSameGeneric) || BaseTypesOf(created).Any(IsSameGeneric));

            bool IsSameGeneric(ITypeSymbol type)
                => SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, target.OriginalDefinition);
        }

        private static IEnumerable<ITypeSymbol> BaseTypesOf(ITypeSymbol type)
        {
            for (var current = type; current is not null; current = current.BaseType)
                yield return current;
        }

        private static bool MentionsTypeParameter(ITypeSymbol type) => type switch
        {
            ITypeParameterSymbol => true,
            IArrayTypeSymbol array => MentionsTypeParameter(array.ElementType),
            INamedTypeSymbol named => named.TypeArguments.Any(MentionsTypeParameter)
                || named.ContainingType is { } outer && MentionsTypeParameter(outer),
            _ => false,
        };

        // The innermost catch around `block`, or with `variable` the one that declares it, null
        // when none does. A catch with a filter declares it around both.
        private static ControlFlowRegion? CatchAround(BasicBlock block, ILocalSymbol? variable)
        {
            ControlFlowRegion? inner = null;
            for (var region = block.EnclosingRegion; region is not null; region = region.EnclosingRegion)
            {
                if (region.Kind == ControlFlowRegionKind.Catch)
                    inner = region;
                else if (region.Kind != ControlFlowRegionKind.FilterAndHandler)
                    continue;
                if (variable is null || region.Locals.Contains(variable, SymbolEqualityComparer.Default))
                    return inner;
            }

            return null;
        }

        // Whether `variable` is the exception variable of a catch, not one its filter declares, and
        // always holds what the catch took: nothing in the filter and the block of the catch, with
        // the lambdas and local functions in them, writes it or takes a reference to it. A write
        // through a reference made from a read-only one, as `Unsafe.AsRef(in e)` makes, is not seen.
        private bool HoldsWhatItsCatchTook(ILocalSymbol variable)
        {
            if (_unchanged.TryGetValue(variable, out var unchanged))
                return unchanged;

            unchanged = variable.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is CatchDeclarationSyntax { Parent: CatchClauseSyntax clause }
                && !IsWritten(semanticModel.AnalyzeDataFlow(clause.Block))
                && (clause.Filter is null || !IsWritten(semanticModel.AnalyzeDataFlow(clause.Filter.FilterExpression)));
            _unchanged[variable] = unchanged;
            return unchanged;

            bool IsWritten(DataFlowAnalysis? flow)
                => flow is not { Succeeded: true } || flow.WrittenInside.Contains(variable, SymbolEqualityComparer.Default);
        }

        // A catch that may take a throw, or null for the way out of the function, what is known of
        // the exception there, and the finally regions that run before it, innermost first.
        private sealed record Route(ControlFlowRegion? Catch, Thrown Exception, List<ControlFlowRegion> Finallies);

        // The routes `thrown` may take from `block`: into the catches of each try around it, from
        // the inside out and in the order they are tried, up to the first that surely takes it,
        // and otherwise out of the function. A catch further out for a type that one before it
        // takes gets nothing.
        //
        // Known limit: a filter runs before the catch and before any finally on the way, and what
        // it does is not followed, so the routes end at the first catch with a filter that may take
        // the throw. `beforeFilter` is then the finally regions inside it, and null otherwise.
        private static List<Route> RoutesOf(BasicBlock block, Thrown thrown, out List<ControlFlowRegion>? beforeFilter)
        {
            beforeFilter = null;
            var routes = new List<Route>();
            var finallies = new List<ControlFlowRegion>();
            for (var region = block.EnclosingRegion; region is not null; region = region.EnclosingRegion)
            {
                if (region is not { Kind: ControlFlowRegionKind.Try, EnclosingRegion: { } parent })
                    continue;
                if (parent.Kind == ControlFlowRegionKind.TryAndFinally)
                {
                    finallies.Add(parent.NestedRegions.Single(r => r.Kind == ControlFlowRegionKind.Finally));
                    continue;
                }

                foreach (var handler in parent.NestedRegions)
                {
                    if (handler.Kind is not (ControlFlowRegionKind.Catch or ControlFlowRegionKind.FilterAndHandler)
                        || !MayCatch(handler.ExceptionType, thrown)
                        || HasPassed(handler.ExceptionType, thrown))
                    {
                        continue;
                    }

                    if (handler.Kind == ControlFlowRegionKind.FilterAndHandler)
                    {
                        beforeFilter = finallies;
                        return routes;
                    }

                    var sure = SurelyCatches(handler.ExceptionType, thrown);
                    routes.Add(new Route(handler, sure ? thrown : TakenBy(handler.ExceptionType!, thrown), [.. finallies]));
                    if (sure)
                        return routes;
                    thrown = thrown with { Passed = new Types(handler.ExceptionType, thrown.Passed) };
                }
            }

            routes.Add(new Route(Catch: null, thrown, finallies));
            return routes;
        }

        // What is known of `thrown` in a catch for `caught` that need not have taken it. Its type
        // narrows to that of the catch, unless the class a type parameter stands for adds nothing.
        private static Thrown TakenBy(ITypeSymbol caught, Thrown thrown)
        {
            var from = ClassOf(thrown.Type);
            return ClassOf(caught) is { } type && (from is null || !DerivesFrom(from, type))
                ? thrown with { Type = caught, Taken = new Types(thrown.Type, thrown.Taken) }
                : thrown with { Taken = new Types(caught, thrown.Taken) };
        }

        // Whether a catch that `thrown` went past would have taken anything of the type `caught`.
        private static bool HasPassed(ITypeSymbol? caught, Thrown thrown)
        {
            for (var passed = thrown.Passed; passed is not null; passed = passed.Before)
            {
                if (SurelyCatches(passed.Type, caught))
                    return true;
            }

            return false;
        }

        private static bool MayCatch(ITypeSymbol? caught, Thrown thrown)
        {
            if (ClassOf(caught) is not { } type || ClassOf(thrown.Type) is not { } from || DerivesFrom(from, type))
                return true;
            // An object of exactly the thrown type is no instance of a type derived from it.
            return !thrown.Exact && DerivesFrom(type, from);
        }

        private static bool SurelyCatches(ITypeSymbol? caught, Thrown thrown)
        {
            if (SurelyCatches(caught, thrown.Type))
                return true;
            for (var taken = thrown.Taken; taken is not null; taken = taken.Before)
            {
                if (SurelyCatches(caught, taken.Type))
                    return true;
            }

            return false;
        }

        private static bool SurelyCatches(ITypeSymbol? caught, ITypeSymbol? thrown)
            => caught is null
               || caught.SpecialType == SpecialType.System_Object
               || caught is { Name: "Exception", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }
               || thrown is not null && DerivesFrom(thrown, caught);

        // The class every value of `type` is an instance of: for a type parameter the class it is
        // constrained to, directly or through another type parameter, or null when there is none.
        private static ITypeSymbol? ClassOf(ITypeSymbol? type)
            => type is ITypeParameterSymbol parameter
                ? parameter.ConstraintTypes.Select(ClassOf).FirstOrDefault(t => t is { TypeKind: TypeKind.Class })
                : type;

        // Whether every value of `type` is a `baseType`, a type parameter through its constraints.
        private static bool DerivesFrom(ITypeSymbol type, ITypeSymbol baseType)
        {
            if (type is ITypeParameterSymbol parameter)
            {
                return SymbolEqualityComparer.Default.Equals(type, baseType)
                    || parameter.ConstraintTypes.Any(constraint => DerivesFrom(constraint, baseType));
            }

            for (var current = type; current is not null; current = current.BaseType)
            {
                if (SymbolEqualityComparer.Default.Equals(current, baseType))
                    return true;
            }

            return false;
        }

        // The innermost finally region around `block`, when `block` ends it and it holds the
        // origin, and how many finally regions around the origin lie inside it. A path that
        // completes the region normally leaves the scope of a local declared there.
        private (ControlFlowRegion Region, int Depth)? FinallyAroundOriginEndingAt(BasicBlock block)
        {
            var region = block.EnclosingRegion;
            while (region is not null && region.Kind != ControlFlowRegionKind.Finally)
                region = region.EnclosingRegion;

            if (region is null
                || region.LastBlockOrdinal != block.Ordinal
                || region.FirstBlockOrdinal > origin.Block
                || origin.Block > region.LastBlockOrdinal)
            {
                return null;
            }

            var depth = 0;
            for (var inner = graph.Blocks[origin.Block].EnclosingRegion; !ReferenceEquals(inner, region); inner = inner!.EnclosingRegion)
            {
                if (inner!.Kind == ControlFlowRegionKind.Finally)
                    depth++;
            }

            return (region, depth);
        }

        // The paths through the finally `regions`, innermost first, for a path that enters them
        // with `transferred` and `holding`. A path through a finally is walked like any other: a
        // full release ends it as released, a Set or Clear changes the holders, and a wrapper
        // hand-off sets the transferred flag. A path that comes out of the last region ends with
        // None, and one that a throw in a region takes to a catch outside it with Caught.
        private HashSet<PathEnd> ThroughFinallies(IEnumerable<ControlFlowRegion> regions, bool transferred, in Holding holding)
        {
            var going = new HashSet<(bool Transferred, Holding Holding)> { (transferred, holding) };
            var ends = new HashSet<PathEnd>();
            foreach (var region in regions)
            {
                var next = new HashSet<(bool Transferred, Holding Holding)>();
                foreach (var entered in going)
                {
                    foreach (var end in FinallyEnds(region, entered.Holding))
                    {
                        var flagged = entered.Transferred || end.Transferred;
                        if (end.Ending == Ending.None)
                            next.Add((flagged, end.Holding));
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
        // wrapper hand-off and with `entry` as its holding. Cached, because every branch that
        // leaves the same try runs the same region. A throw goes on in each catch that may take
        // it, see ThrowEnds: one inside the region is walked here, and one outside leaves the
        // region, and the regions after it, with Caught.
        private HashSet<PathEnd> FinallyEnds(ControlFlowRegion region, in Holding entry)
        {
            if (_finallyEnds.TryGetValue((region, entry), out var known))
                return known;

            var ends = new HashSet<PathEnd>();
            var visited = new HashSet<(int Block, bool Transferred, Holding Holding)> { (region.FirstBlockOrdinal, false, entry) };
            var pending = new Stack<(BasicBlock Block, bool Transferred, Holding Holding)>(
                [(graph.Blocks[region.FirstBlockOrdinal], false, entry)]);
            while (pending.Count > 0)
            {
                if (Exhausted())
                {
                    ends.Add(new PathEnd(Ending.Unmodelled, false, entry));
                    break;
                }

                var (block, transferred, holding) = pending.Pop();
                if (Walk(block, 0, ref transferred, ref holding) is not Ending.None and var ending)
                {
                    ends.Add(new PathEnd(ending, transferred, holding));
                    continue;
                }

                foreach (var branch in BranchesTaken(block, holding))
                {
                    IEnumerable<PathEnd> branchEnds;
                    switch (branch.Semantics)
                    {
                        case ControlFlowBranchSemantics.Throw or ControlFlowBranchSemantics.Rethrow:
                            branchEnds = ThrowEnds(block, branch.Semantics, transferred, holding);
                            break;
                        case ControlFlowBranchSemantics.ProgramTermination:
                            continue;
                        case ControlFlowBranchSemantics.StructuredExceptionHandling:
                            // The end of the region: the path goes on after the finally.
                            ends.Add(new PathEnd(Ending.None, transferred, holding));
                            continue;
                        case ControlFlowBranchSemantics.Regular:
                            branchEnds = EndsAt(branch, ranFinallies: 0, transferred, holding);
                            break;
                        default:
                            ends.Add(new PathEnd(Ending.Unmodelled, transferred, holding));
                            continue;
                    }

                    foreach (var end in branchEnds)
                    {
                        if (end.Destination is not { } destination)
                        {
                            ends.Add(end);
                        }
                        else if (IsIn(region, destination))
                        {
                            var entered = Entering(destination, end.Holding);
                            if (visited.Add((destination.Ordinal, end.Transferred, entered)))
                                pending.Push((destination, end.Transferred, entered));
                        }
                        else
                        {
                            // Only a throw can leave a finally.
                            ends.Add(end.Ending == Ending.Caught ? end : end with { Ending = Ending.Unmodelled, Destination = null });
                        }
                    }
                }
            }

            _finallyEnds[(region, entry)] = ends;
            return ends;
        }

        // The branches a path out of `block` can take. A null test of a local whose place holds
        // the value takes only the edge where the local is not null: nothing is held on the other
        // edge, so there is nothing to release. This is what lets `s?.Dispose()` and
        // `if (s != null) s.Dispose();` release. A null test of a local known to be null, as `s`
        // after `s = null;`, takes only the edge where it is null. Any other null test, as one of
        // `s` after `s = Other();`, which tests the new value, takes both edges. A constant
        // condition takes only its own edge: the graph keeps the condition of `while (true)` and
        // a false edge to the exit that never runs.
        private IEnumerable<ControlFlowBranch> BranchesTaken(BasicBlock block, Holding holding)
        {
            if (block.ConditionKind == ControlFlowConditionKind.None)
            {
                if (block.FallThroughSuccessor is { } only)
                    yield return only;
                yield break;
            }

            var conditionalWhen = block.ConditionKind == ControlFlowConditionKind.WhenTrue;
            bool? taken = null;
            if (block.BranchValue!.ConstantValue is { HasValue: true, Value: bool constant })
                taken = constant == conditionalWhen;
            else if (NullTestOf(block.BranchValue) is var (operand, nullWhen) && IsNullOn(operand, holding) is { } isNull)
                taken = (isNull ? nullWhen : !nullWhen) == conditionalWhen;

            if (taken != false && block.ConditionalSuccessor is { } conditional)
                yield return conditional;
            if (taken != true && block.FallThroughSuccessor is { } fallThrough)
                yield return fallThrough;
        }

        // The operand of a null test and the test's value when the operand is null, or null when
        // `condition` is not a null test: `s == null`, `s != null`, `s is null`, `s is not null`,
        // `s is { }`, or the null check the graph makes for `?.` and `??` on a capture.
        private static (IOperation Operand, bool NullWhen)? NullTestOf(IOperation condition) => WithoutConversions(condition) switch
        {
            IIsNullOperation test => (test.Operand, true),
            IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals, OperatorMethod: null } comparison
                when IsNullLiteral(comparison.RightOperand) =>
                (comparison.LeftOperand, comparison.OperatorKind == BinaryOperatorKind.Equals),
            IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals, OperatorMethod: null } comparison
                when IsNullLiteral(comparison.LeftOperand) =>
                (comparison.RightOperand, comparison.OperatorKind == BinaryOperatorKind.Equals),
            IIsPatternOperation test => test.Pattern switch
            {
                IConstantPatternOperation constant when IsNullLiteral(constant.Value) => (test.Value, true),
                INegatedPatternOperation { Pattern: IConstantPatternOperation constant } when IsNullLiteral(constant.Value) => (test.Value, false),
                IRecursivePatternOperation { DeclaredSymbol: null, DeconstructionSubpatterns.IsEmpty: true, PropertySubpatterns.IsEmpty: true } empty
                    when SymbolEqualityComparer.Default.Equals(empty.MatchedType, empty.InputType) => (test.Value, false),
                _ => null,
            },
            _ => null,
        };

        // Whether `operand` is null on the path: false when it reads a local whose place holds
        // the value, true when it reads a local known to be null, null when the path does not
        // say. A flow capture answers only when every captured value gives the same answer.
        private bool? IsNullOn(IOperation operand, in Holding holding)
        {
            switch (WithoutConversions(operand))
            {
                case ILocalReferenceOperation read:
                    return IsNullOn(read.Local, holding);
                // `while ((s = Next()) != null)` tests what it has just assigned.
                case ISimpleAssignmentOperation { Target: ILocalReferenceOperation written }:
                    return IsNullOn(written.Local, holding);
                case IFlowCaptureReferenceOperation capture:
                    bool? answer = null;
                    foreach (var value in Captures[capture.Id])
                    {
                        if (WithoutConversions(value) is not ILocalReferenceOperation read
                            || IsNullOn(read.Local, holding) is not { } each
                            || (answer is { } known && known != each))
                        {
                            return null;
                        }

                        answer = each;
                    }

                    return answer;
                default:
                    return null;
            }
        }

        private bool? IsNullOn(ILocalSymbol tested, in Holding holding)
        {
            if (places.LocalPlaces.TryGetValue(tested, out var mask) && mask != 0)
            {
                if ((holding.Held & mask) != 0)
                    return false;
                if ((holding.KnownNull & mask) == mask)
                    return true;
            }

            return null;
        }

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
