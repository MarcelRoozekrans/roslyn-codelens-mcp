using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace RoslynCodeLens.Tools;

public static partial class FindDisposableMisuseLogic
{
    private sealed partial class OwnershipAnalysis
    {
        // A mask holds one bit per reference, see ReferenceChange.
        private const int MaxReferences = 64;

        // What can refer to an object place: a local, or an object place that holds another.
        private readonly record struct Holder(ILocalSymbol? Local, int Object)
        {
            public static Holder Of(ILocalSymbol local) => new(local, -1);
            public static Holder Of(int place) => new(null, place);

            public bool Equals(Holder other)
                => Object == other.Object && SymbolEqualityComparer.Default.Equals(Local, other.Local);

            public override int GetHashCode()
                => HashCode.Combine(Object, SymbolEqualityComparer.Default.GetHashCode(Local));
        }

        // From the end of `Node` on, `To` may refer to what `From` refers to. `Depth` is how many
        // element reads deeper that is: 1 for `var outer = new[] { items };`, -1 for
        // `var inner = outer[0];`. With `Always` it may do so even when `From` no longer does,
        // because `From` is written between the read and the end of the node.
        //
        // A `Weak` flow, `b = Pick(b)`, may give another object, so it does not make `b` refer to
        // anything new, but it does not end what `b` may refer to either.
        [StructLayout(LayoutKind.Auto)]
        private readonly record struct Flow(
            Holder From, Holder To, SyntaxNode Node, int Depth, bool Weak = false, bool Always = false);

        // The marks that change or test what refers to what, and per object place the mask of the
        // references to it.
        private sealed record ObjectReferences(List<PathMark> Marks, List<(int Place, ulong References)> Objects);

        // Which local or object may refer to which object place, per path, and the Clears of the
        // changes made through those locals, see VisibleChangeAt:
        //
        //   var items = new Stream?[] { s };
        //   var view = items;             view refers to the array too
        //   items = new Stream?[1];       items no longer does
        //   items[0] = null;              so the array `view` refers to keeps s
        //
        // A local need not be a place to refer to an object:
        //
        //   var b = k ? items : other;    b may refer to the `items` array
        //   var inner = outer[0];         inner refers to what `outer` holds
        //
        // A release through such a local does not count, see ReleaseOf, but a change does. Taking
        // every local to change what it may refer to can report correct code, which is better
        // than missing a leak, see #690.
        //
        // `needs` says how many element reads a change through the holder needs at least to touch
        // the object: with `outer = new[] { items }`, `outer[0] = null` needs 0 for the `outer`
        // array and `outer[0][0] = null` 1 for the `items` array. The least over all flows is
        // kept, so a change is never missed. A change of an array also empties each array that
        // holds it, because the value is no longer reached through that one either.
        //
        // A second run of a creation makes a new object, so it ends every reference to the old
        // one, whose contents the search no longer follows. A write of a local ends what the
        // local referred to, and a change of its contents does not: which slot of `outer` holds
        // the array is not known. A write ends a reference only when nothing that may lead to the
        // old container takes part in it, see LooseWrites. Past 64 references the rest are taken
        // to stand always.
        private ObjectReferences ReferencesFrom(Discovery found)
        {
            var flows = new List<Flow>(found.Flows);
            var needs = NeedsOf(found, flows);
            var unknown = LooseWrites(found.Origin, needs, flows);
            var changes = ChangesOf(needs);
            var bits = BitsOf(flows, needs, changes);
            var marks = new List<PathMark>();
            foreach (var (node, holder, place) in changes)
                marks.Add(new PathMark(node, PathMarkKind.Clear, Place: place, Through: bits.GetValueOrDefault((holder, place))));

            AddReferenceChanges(marks, found, flows, unknown, needs, bits);
            var objects = bits
                .GroupBy(b => b.Key.Object, b => b.Value)
                .Select(g => (g.Key, g.Aggregate(0UL, (mask, bit) => mask | bit)))
                .ToList();
            return new ObjectReferences(marks, objects);
        }

        // The least depth at which each holder may refer to each object place, to a fixpoint over
        // the flows. Adds to `flows` those out of each local it reaches.
        private Dictionary<(Holder Holder, int Object), int> NeedsOf(Discovery found, List<Flow> flows)
        {
            var needs = new Dictionary<(Holder Holder, int Object), int>();
            var pending = new Queue<Holder>();
            var expanded = new HashSet<Holder>();
            for (var i = 0; i < found.Places.Count; i++)
            {
                if (found.Places[i].Local is not null)
                    continue;
                needs[(Holder.Of(i), i)] = 0;
                pending.Enqueue(Holder.Of(i));
            }

            while (pending.TryDequeue(out var holder))
            {
                if (holder.Local is { } local && expanded.Add(holder))
                    flows.AddRange(FlowsOutOf(local, found.Origin));
                foreach (var flow in flows)
                {
                    if (!flow.Weak && flow.From.Equals(holder) && Spread(needs, flow, found.Places.Count))
                        pending.Enqueue(flow.To);
                }
            }

            return needs;
        }

        // Gives the target of `flow` what its source may refer to, and says whether that added or
        // lowered a depth.
        private static bool Spread(Dictionary<(Holder Holder, int Object), int> needs, in Flow flow, int places)
        {
            var grew = false;
            for (var o = 0; o < places; o++)
            {
                if (!needs.TryGetValue((flow.From, o), out var need))
                    continue;
                var through = Math.Max(0, need + flow.Depth);
                if (needs.TryGetValue((flow.To, o), out var before) && before <= through)
                    continue;
                needs[(flow.To, o)] = through;
                grew = true;
            }

            return grew;
        }

        // The flows out of each read of `local` in its own function into the locals that may get
        // what it reads, see Flow.
        private IEnumerable<Flow> FlowsOutOf(ILocalSymbol local, ILocalSymbol origin)
        {
            foreach (var (reference, write, _) in ReferencesOf(local))
            {
                if (!IsInHome(reference, local))
                    continue;
                if (write is not null)
                {
                    // `items ??= other` and `Reset(ref items)` may leave the local as it was.
                    if (write is not (ISimpleAssignmentOperation or IDeconstructionAssignmentOperation)
                        && reference.Parent is not IArgumentOperation { Parameter.RefKind: RefKind.Out })
                    {
                        yield return new Flow(Holder.Of(local), Holder.Of(local), write.Syntax, 0);
                    }

                    continue;
                }

                foreach (var (target, node, depth) in LocalsGiven(reference).Locals)
                {
                    if (SymbolEqualityComparer.Default.Equals(target.ContainingSymbol, origin.ContainingSymbol))
                    {
                        yield return new Flow(
                            Holder.Of(local), Holder.Of(target), node, depth, Always: IsWrittenBetween(local, reference.Syntax, node));
                    }
                }
            }
        }

        // The locals that get what `reference` reads, itself or through a conditional, `??` or
        // switch arm, an element read, see ElementReadOf, a deconstruction or a chained assignment,
        // `b = c = items`. `Followed` is false when it also goes through anything else, such as a
        // call or a new container, see LooseWrites.
        private static (List<(ILocalSymbol Local, SyntaxNode Node, int Depth)> Locals, bool Followed) LocalsGiven(ILocalReferenceOperation reference)
        {
            var locals = new List<(ILocalSymbol Local, SyntaxNode Node, int Depth)>();
            IOperation node = reference;
            var depth = 0;
            while (node.Parent is { } parent && !IsStatement(parent))
            {
                switch (parent)
                {
                    case IConversionOperation { OperatorMethod: null } or ICoalesceOperation:
                    case IConditionalOperation conditional when !ReferenceEquals(conditional.Condition, node):
                        break;
                    case ISwitchExpressionArmOperation arm when ReferenceEquals(arm.Value, node):
                        parent = arm.Parent!;
                        break;
                    case IVariableInitializerOperation { Parent: IVariableDeclaratorOperation declarator }:
                        locals.Add((declarator.Symbol, declarator.Syntax, depth));
                        return (locals, true);
                    case ISimpleAssignmentOperation or ICoalesceAssignmentOperation when ((IAssignmentOperation)parent).Target is ILocalReferenceOperation written:
                        locals.Add((written.Local, parent.Syntax, depth));
                        break;
                    case ITupleOperation tuple when DeconstructedInto(tuple, node) is { } given:
                        if (given.Local is { } element)
                            locals.Add((element, given.Node, depth));
                        return (locals, given.Followed);
                    default:
                        if (ElementReadOf(node, parent) is null)
                            return (locals, false);
                        depth--;
                        break;
                }

                node = parent;
            }

            // A `foreach` or `switch` around it may give it to locals of its own.
            return (locals, node.Parent is IExpressionStatementOperation or IReturnOperation);
        }

        // Whether `operation` runs what it holds for its effect, or as its condition, and yields
        // nothing itself.
        private static bool IsStatement(IOperation operation) => operation
            is IBlockOperation or IExpressionStatementOperation or IReturnOperation or IThrowOperation or ILoopOperation
            or ISwitchOperation or IUsingOperation or ILockOperation or IVariableDeclarationOperation
            or IConditionalOperation { Type: null } or IAnonymousFunctionOperation or ILocalFunctionOperation;

        // The local that `element` of `tuple` goes into when the tuple is the right-hand side of a
        // deconstruction, `(a, b) = (b, a)`, or null when it is no such tuple. No local when a
        // later element writes it again, as `b` in `(b, b) = (items, other)`, which writes from
        // left to right, and none and not `Followed` when the element goes elsewhere.
        private static (ILocalSymbol? Local, SyntaxNode Node, bool Followed)? DeconstructedInto(ITupleOperation tuple, IOperation element)
        {
            var path = new Stack<int>([tuple.Elements.IndexOf(element)]);
            var (child, consumer) = ConsumerOf(tuple);
            while (consumer is ITupleOperation outer)
            {
                path.Push(outer.Elements.IndexOf(child));
                (child, consumer) = ConsumerOf(outer);
            }

            if (consumer is not IDeconstructionAssignmentOperation assignment || ReferenceEquals(assignment.Target, child))
                return null;

            var target = WithoutDeclaration(assignment.Target);
            while (path.TryPop(out var index))
            {
                if (target is not ITupleOperation targets)
                    return (null, assignment.Syntax, false);
                target = WithoutDeclaration(targets.Elements[index]);
            }

            if (target is not ILocalReferenceOperation { Local: var local })
                return (null, assignment.Syntax, target is IDiscardOperation);
            var last = ElementsOf(assignment.Target).Last(e => e is ILocalReferenceOperation other && SymbolEqualityComparer.Default.Equals(other.Local, local));
            return (ReferenceEquals(last, target) ? local : null, assignment.Syntax, true);

            static IOperation WithoutDeclaration(IOperation operation)
                => operation is IDeclarationExpressionOperation declaration ? declaration.Expression : operation;

            static IEnumerable<IOperation> ElementsOf(IOperation target)
                => WithoutDeclaration(target) is ITupleOperation tuple ? tuple.Elements.SelectMany(ElementsOf) : [WithoutDeclaration(target)];
        }

        // Each visible change through a local, and the object place it empties when the local
        // refers to it. A change inside a lambda or local function cannot be placed, the known
        // limit VisibleChangeAt describes.
        private List<(SyntaxNode Node, Holder Holder, int Object)> ChangesOf(Dictionary<(Holder Holder, int Object), int> needs)
        {
            var changes = new List<(SyntaxNode Node, Holder Holder, int Object)>();
            foreach (var ((holder, o), need) in needs)
            {
                if (holder.Local is not { } local)
                    continue;
                foreach (var (reference, _, _) in ReferencesOf(local))
                {
                    if (VisibleChangeAt(reference) is { } change && change.Depth >= need && IsInHome(reference, local))
                        changes.Add((change.Node, holder, o));
                }
            }

            return changes;
        }

        // A bit for each reference that a change depends on, itself or through flows, up to the
        // limit. A reference without one is taken to stand always, as is that of a local written
        // where the source order cannot place it, see IsWrittenOutOfOrder.
        private Dictionary<(Holder Holder, int Object), ulong> BitsOf(
            List<Flow> flows, Dictionary<(Holder Holder, int Object), int> needs, List<(SyntaxNode Node, Holder Holder, int Object)> changes)
        {
            var bits = new Dictionary<(Holder Holder, int Object), ulong>();
            var seen = new HashSet<(Holder Holder, int Object)>();
            var pending = new Queue<(Holder Holder, int Object)>(changes.Select(c => (c.Holder, c.Object)));
            while (pending.TryDequeue(out var reference))
            {
                if (!seen.Add(reference)
                    || bits.Count == MaxReferences
                    || reference.Holder.Local is { } local && IsWrittenOutOfOrder(local, ReferencesOf(local)))
                {
                    continue;
                }

                bits[reference] = 1UL << bits.Count;
                foreach (var flow in flows)
                {
                    if (flow.To.Equals(reference.Holder) && needs.ContainsKey((flow.From, reference.Object)))
                        pending.Enqueue((flow.From, reference.Object));
                }
            }

            return bits;
        }

        // The changes to the references, one mark per node, so that flows at one node all read
        // what stood before it.
        private void AddReferenceChanges(
            List<PathMark> marks,
            Discovery found,
            List<Flow> flows,
            List<(ILocalSymbol Local, SyntaxNode Node)> unknown,
            Dictionary<(Holder Holder, int Object), int> needs,
            Dictionary<(Holder Holder, int Object), ulong> bits)
        {
            if (bits.Count == 0)
                return;

            var at = new Dictionary<SyntaxNode, (ulong Drops, ulong Gives, List<(ulong From, ulong To)> Copies)>();
            void Change(SyntaxNode node, ulong drops, ulong gives)
            {
                var known = at.TryGetValue(node, out var change) ? change : (Drops: 0, Gives: 0, Copies: []);
                at[node] = (known.Drops | drops, known.Gives | gives, known.Copies);
            }

            foreach (var fill in found.Fills)
            {
                if (found.Places[fill.Target].Local is not null)
                    continue;
                var ended = fill.Joins ? 0 : MaskOf(bits, b => b.Object == fill.Target || b.Holder.Object == fill.Target);
                Change(fill.Node, ended, bits.GetValueOrDefault((Holder.Of(fill.Target), fill.Target)));
            }

            foreach (var local in bits.Keys.Select(b => b.Holder.Local).OfType<ILocalSymbol>().Distinct<ILocalSymbol>(SymbolEqualityComparer.Default))
            {
                var own = MaskOf(bits, b => SymbolEqualityComparer.Default.Equals(b.Holder.Local, local));
                foreach (var node in WritesOf(local))
                    Change(node, own, 0);
            }

            foreach (var (local, node) in unknown)
                Change(node, 0, MaskOf(bits, b => SymbolEqualityComparer.Default.Equals(b.Holder.Local, local)));

            foreach (var flow in flows)
            {
                foreach (var ((holder, o), to) in bits)
                {
                    if (!flow.To.Equals(holder) || !needs.ContainsKey((flow.From, o)))
                        continue;
                    var from = bits.GetValueOrDefault((flow.From, o));
                    Change(flow.Node, 0, flow.Always || from == 0 ? to : 0);
                    if (from != 0)
                        at[flow.Node].Copies.Add((from, to));
                }
            }

            foreach (var (node, (drops, gives, copies)) in at)
            {
                if (drops != 0 || gives != 0 || copies.Count > 0)
                    marks.Add(new PathMark(node, PathMarkKind.Refer, References: new ReferenceChange(drops, gives, copies)));
            }
        }

        // The writes that may give a local a container it referred to before by a way that
        // LocalsGiven does not follow. Whatever takes part in the same expression as something
        // that may lead to a container is taken to get hold of it, see PartOf:
        //
        //   TryGet(out items, view);                  the call may give `items` what `view` is
        //   if (o is Stream?[] z) items = z;          z may be the container o refers to
        //   map[0] = view;  items = map[0];           and so may anything map holds
        //   var get = () => view;  items = get();     or anything get can reach
        //
        // A local that only the search follows, such as `view`, gives the written local what it
        // still refers to, a weak flow, added to `flows`. A carrier is a local that may lead to a
        // container unseen. A write that one takes part in, or a function that captures one, is
        // returned: every reference of the written local stands after it. All other writes, such
        // as `items = Make();`, give another container.
        private List<(ILocalSymbol Local, SyntaxNode Node)> LooseWrites(
            ILocalSymbol origin, Dictionary<(Holder Holder, int Object), int> needs, List<Flow> flows)
        {
            var objects = needs.Keys.Where(n => n.Holder.Local is not null)
                .GroupBy<(Holder Holder, int Object), ILocalSymbol>(n => n.Holder.Local!, SymbolEqualityComparer.Default)
                .ToDictionary<IGrouping<ILocalSymbol, (Holder Holder, int Object)>, ILocalSymbol, HashSet<int>>(
                    g => g.Key, g => g.Select(n => n.Object).ToHashSet(), SymbolEqualityComparer.Default);
            var carriers = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
            var weak = new HashSet<Flow>();
            var unknown = new List<(ILocalSymbol Local, SyntaxNode Node)>();
            var pending = new Queue<ILocalSymbol>(objects.Keys);

            void Carry(ILocalSymbol local)
            {
                if (carriers.Add(local))
                    pending.Enqueue(local);
            }

            void Write(ILocalSymbol local, SyntaxNode node)
            {
                if (objects.ContainsKey(local))
                    unknown.Add((local, node));
                Carry(local);
            }

            while (pending.TryDequeue(out var source))
            {
                foreach (var (part, value, direct) in PartsWith(source, carriers.Contains(source), origin))
                {
                    foreach (var (local, node) in WrittenIn(part, value, origin))
                    {
                        if (!direct || !objects.TryGetValue(local, out var known))
                        {
                            Write(local, node);
                            continue;
                        }

                        weak.Add(new Flow(
                            Holder.Of(source), Holder.Of(local), node, 0, Weak: true, Always: IsWrittenBetween(source, value.Syntax, node)));
                        if (!objects[source].IsSubsetOf(known))
                            Carry(local);
                    }

                    foreach (var local in ChangeableIn(part, source, origin))
                        Carry(local);
                }
            }

            flows.AddRange(weak);
            return unknown;
        }

        // Each expression that something `source` may lead to takes part in, see PartOf, by a read
        // of it or a use of a function that captures it, except where LocalsGiven follows it all
        // the way. `Direct` is set for a read in its own function by a local that is no carrier.
        private IEnumerable<(IOperation Part, IOperation Value, bool Direct)> PartsWith(ILocalSymbol source, bool carrier, ILocalSymbol origin)
        {
            foreach (var (reference, write, _) in ReferencesOf(source))
            {
                if (write is not null || reference.IsDeclaration || PartOf(reference, origin) is not { } part)
                    continue;

                var inHome = IsInHome(reference, source);
                var direct = inHome && !carrier;
                if (!direct || !LocalsGiven(reference).Followed)
                    yield return (part, reference, direct);
                if (inHome)
                    continue;
                foreach (var use in UsesOfFunctionsAround(reference, source))
                {
                    if (PartOf(use, origin) is { } around)
                        yield return (around, use, false);
                }
            }
        }

        // The lambdas around `reference` that capture `local`, and each use of a local function
        // around it that does: what they give when they run may come from the local. A use inside
        // another such function leads on to the uses of that one, `H` in
        // `Stream G() => s; Stream H() => G();`.
        private static List<IOperation> UsesOfFunctionsAround(IOperation reference, ILocalSymbol local)
        {
            var uses = new List<IOperation>();
            var seen = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
            var pending = new Stack<IOperation>([reference]);
            while (pending.TryPop(out var at))
            {
                for (var node = at.Parent; node is not null; node = node.Parent)
                {
                    if (node is not (IAnonymousFunctionOperation or ILocalFunctionOperation))
                        continue;
                    var function = node is IAnonymousFunctionOperation lambda ? lambda.Symbol : ((ILocalFunctionOperation)node).Symbol;
                    if (SymbolEqualityComparer.Default.Equals(function, HomeOf(local)) || !seen.Add(function))
                        break;
                    if (node is IAnonymousFunctionOperation)
                    {
                        uses.Add(node);
                        continue;
                    }

                    foreach (var use in UsesOf(function, RootOf(node)))
                    {
                        uses.Add(use);
                        pending.Push(use);
                    }
                }
            }

            return uses;
        }

        private static IEnumerable<IOperation> UsesOf(IMethodSymbol function, IOperation root)
            => root.Descendants().Where(use =>
                use is IInvocationOperation call && SymbolEqualityComparer.Default.Equals(call.TargetMethod, function)
                || use is IMethodReferenceOperation group && SymbolEqualityComparer.Default.Equals(group.Method, function));

        // The widest expression around `value` that may pass on what it yields: up to the statement,
        // or up to a value that cannot lead to a container, such as the result of `Fits(view)`. An
        // `Add` of a collection initializer yields nothing, but goes on into the collection.
        // Null when only such a value is read from it, `view.Length` or `view[0]`.
        private static IOperation? PartOf(IOperation value, ILocalSymbol origin)
        {
            var node = value;
            while (node.Parent is { } parent
                && !IsStatement(parent)
                && (node.Type is null || CanLead(node.Type, origin) || parent is IObjectOrCollectionInitializerOperation))
            {
                if (parent is IMemberReferenceOperation or IArrayElementReferenceOperation && !CanLead(parent.Type, origin))
                    return ReferenceEquals(node, value) || node is IConversionOperation ? null : node;
                node = parent;
            }

            return node;
        }

        // The locals that `part` writes or declares and that may get what `value` in it yields:
        // all but those assigned a value that `value` is no part of. For the collection of a
        // `foreach` and the value of a `switch` statement, those the statement declares too.
        private static IEnumerable<(ILocalSymbol Local, SyntaxNode Node)> WrittenIn(IOperation part, IOperation value, ILocalSymbol origin)
        {
            var written = part.DescendantsAndSelf().SelectMany(LocalsWrittenBy);
            if (part.Parent is IForEachLoopOperation loop && ReferenceEquals(loop.Collection, part))
                written = written.Concat(loop.Locals.Select(l => (l, loop.Syntax)));
            if (part.Parent is ISwitchOperation choice && ReferenceEquals(choice.Value, part))
                written = written.Concat(choice.Cases.SelectMany(c => c.Clauses).SelectMany(c => c.Descendants()).SelectMany(LocalsWrittenBy));
            return written.Where(w => CanLead(w.Local.Type, origin)
                && (w.Node is not (AssignmentExpressionSyntax or VariableDeclaratorSyntax) || w.Node.Span.Contains(value.Syntax.Span)));
        }

        private static IEnumerable<(ILocalSymbol Local, SyntaxNode Node)> LocalsWrittenBy(IOperation operation) => operation switch
        {
            ILocalReferenceOperation reference when WriteOf(reference) is { } write => [(reference.Local, write.Syntax)],
            ILocalReferenceOperation { IsDeclaration: true } declared => [(declared.Local, declared.Syntax)],
            IVariableDeclaratorOperation declarator => [(declarator.Symbol, declarator.Syntax)],
            _ => PatternLocalOf(operation) is { } named ? [(named, operation.Syntax)] : [],
        };

        // The locals other than `source` that `part` reads and that can be made to hold a
        // container: `map` in `map.Add(0, view)`, but not an array of streams.
        private static IEnumerable<ILocalSymbol> ChangeableIn(IOperation part, ILocalSymbol source, ILocalSymbol origin)
            => part.DescendantsAndSelf().OfType<ILocalReferenceOperation>()
                .Where(r => WriteOf(r) is null && !r.IsDeclaration && !SymbolEqualityComparer.Default.Equals(r.Local, source) && CanHoldContainer(r.Local.Type, origin))
                .Select(r => r.Local);

        private static bool CanHoldContainer(ITypeSymbol type, ILocalSymbol origin) => type switch
        {
            IArrayTypeSymbol array => CanLead(array.ElementType, origin),
            INamedTypeSymbol { IsGenericType: true } named when CanContain(type) => named.TypeArguments.Any(t => CanLead(t, origin)),
            _ => CanLead(type, origin),
        };

        // Whether a value of `type` may be or hold a container: not a number or a string, nor the
        // disposable value itself, as an element of a `Stream[]` is when the local is one.
        private static bool CanLead(ITypeSymbol? type, ILocalSymbol origin)
        {
            if (type is null or { SpecialType: SpecialType.System_Object } or { TypeKind: TypeKind.Interface or TypeKind.Dynamic or TypeKind.TypeParameter })
                return type is not null;
            if (type.TypeKind == TypeKind.Enum || type.SpecialType is not (SpecialType.None or SpecialType.System_Nullable_T or SpecialType.System_Array))
                return false;
            if (type.IsValueType || CanContain(type))
                return true;
            for (var own = origin.Type; own is not null; own = own.BaseType)
            {
                if (SymbolEqualityComparer.Default.Equals(own, type))
                    return false;
            }

            return true;
        }

        private static ILocalSymbol? PatternLocalOf(IOperation operation) => operation switch
        {
            IDeclarationPatternOperation declaration => declaration.DeclaredSymbol as ILocalSymbol,
            IRecursivePatternOperation recursive => recursive.DeclaredSymbol as ILocalSymbol,
            IListPatternOperation list => list.DeclaredSymbol as ILocalSymbol,
            _ => null,
        };

        private static ulong MaskOf(Dictionary<(Holder Holder, int Object), ulong> bits, Func<(Holder Holder, int Object), bool> matches)
            => bits.Where(b => matches(b.Key)).Aggregate(0UL, (mask, b) => mask | b.Value);

        // The nodes that write `local`: a declaration that sets it, and each later write.
        private IEnumerable<SyntaxNode> WritesOf(ILocalSymbol local)
            => local.DeclaringSyntaxReferences
                .Select(r => r.GetSyntax())
                .Where(d => d is VariableDeclaratorSyntax { Initializer: not null } or SingleVariableDesignationSyntax)
                .Concat(ReferencesOf(local).Where(r => r.Write is not null).Select(r => r.Write!.Syntax));

        // How many tuples hold `value` in the local `target`, so how many element reads a change
        // through the local needs more: `pair.Item1 = null` on `var pair = (items, 0);` replaces
        // the array in the tuple, and leaves its contents. None is counted past a wrapper or a
        // call, which may take the value out again.
        private static int TupleDepth(IOperation value, in LocalTarget target)
        {
            var depth = 0;
            if (target.Wrapped || target.ThroughCall)
                return depth;
            for (var node = value.Parent; node is not null && !ReferenceEquals(node.Syntax, target.Start); node = node.Parent)
            {
                if (node is ITupleOperation)
                    depth++;
            }

            return depth;
        }
    }
}
