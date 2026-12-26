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
        // anything new, but it does not end what `b` may refer to either. `Fresh` is set when a
        // new object is what arrives, as in `outer = new[] { outer[0] };`: only what lies inside
        // that object can be an old one. `new[] { items }[0]` takes the old one out again.
        [StructLayout(LayoutKind.Auto)]
        private readonly record struct Flow(
            Holder From, Holder To, SyntaxNode Node, int Depth, bool Weak = false, bool Fresh = false, bool Always = false);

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
        // the array is not known. A write of a value that may be the old container by a way no flow
        // describes leaves the references standing, see UnknownWrites. Past 64 references the
        // rest are taken to stand always.
        private ObjectReferences ReferencesFrom(Discovery found)
        {
            var flows = new List<Flow>(found.Flows);
            var needs = NeedsOf(found, flows);
            var changes = ChangesOf(needs);
            var bits = BitsOf(flows, needs, changes);
            var marks = new List<PathMark>();
            foreach (var (node, holder, place) in changes)
                marks.Add(new PathMark(node, PathMarkKind.Clear, Place: place, Through: bits.GetValueOrDefault((holder, place))));

            AddReferenceChanges(marks, found, flows, needs, bits);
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

                foreach (var (target, node, depth, weak, fresh) in LocalsGiven(reference))
                {
                    if (SymbolEqualityComparer.Default.Equals(target.ContainingSymbol, origin.ContainingSymbol))
                    {
                        yield return new Flow(
                            Holder.Of(local), Holder.Of(target), node, depth, weak, fresh, IsWrittenBetween(local, reference.Syntax, node));
                    }
                }
            }
        }

        // The locals that may get what `reference` reads, itself or through a conditional, `??` or
        // switch arm, an element read, see ElementReadOf, a deconstruction or a chained assignment,
        // `b = c = items`. Through anything else, such as a call, the flow is weak.
        private static IEnumerable<(ILocalSymbol Local, SyntaxNode Node, int Depth, bool Weak, bool Fresh)> LocalsGiven(
            ILocalReferenceOperation reference)
        {
            IOperation node = reference;
            var (depth, weak, fresh) = (0, false, false);
            while (node.Parent is { } parent)
            {
                switch (parent)
                {
                    case IConversionOperation { OperatorMethod: null } or ICoalesceOperation:
                    case IConditionalOperation { Type: not null } conditional when !ReferenceEquals(conditional.Condition, node):
                        break;
                    case ISwitchExpressionArmOperation arm when ReferenceEquals(arm.Value, node):
                        parent = arm.Parent!;
                        break;
                    case IVariableInitializerOperation { Parent: IVariableDeclaratorOperation declarator }:
                        yield return (declarator.Symbol, declarator.Syntax, depth, weak, fresh);
                        yield break;
                    case ISimpleAssignmentOperation or ICoalesceAssignmentOperation:
                        var assignment = (IAssignmentOperation)parent;
                        if (ReferenceEquals(assignment.Target, node))
                            yield break;
                        if (assignment.Target is ILocalReferenceOperation written)
                            yield return (written.Local, assignment.Syntax, depth, weak, fresh);
                        break;
                    case ITupleOperation tuple when DeconstructedInto(tuple, node) is { } given:
                        if (given.Local is { } element)
                            yield return (element, given.Node, depth, weak, fresh);
                        yield break;
                    default:
                        if (ElementReadOf(node, parent) is not null)
                        {
                            depth--;
                            fresh = false;
                            break;
                        }

                        if (!CanCarry(parent))
                            yield break;
                        weak = true;
                        fresh = parent is IArrayCreationOperation or IObjectCreationOperation or ICollectionExpressionOperation or ITupleOperation
                                || (fresh && parent is (IArgumentOperation or IArrayInitializerOperation or IObjectOrCollectionInitializerOperation));
                        break;
                }

                node = parent;
            }
        }

        // Whether what `operation` yields may still be or hold what one of its operands is: not a
        // statement, a lambda, or a value such as `items.Length`.
        private static bool CanCarry(IOperation operation) => operation switch
        {
            IArgumentOperation or IArrayInitializerOperation or IObjectOrCollectionInitializerOperation or ITupleOperation => true,
            IAnonymousFunctionOperation => false,
            _ => operation.Type is { SpecialType: not (SpecialType.System_String or SpecialType.System_Void) } type
                 && (!type.IsValueType || type is { TypeKind: TypeKind.Struct, SpecialType: SpecialType.None or SpecialType.System_Nullable_T }),
        };

        // The local that `element` of `tuple` goes into when the tuple is the right-hand side of a
        // deconstruction, `(a, b) = (b, a)`, with no local when it goes elsewhere, or null when it
        // is no such tuple.
        private static (ILocalSymbol? Local, SyntaxNode Node)? DeconstructedInto(ITupleOperation tuple, IOperation element)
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
                    return (null, assignment.Syntax);
                target = WithoutDeclaration(targets.Elements[index]);
            }

            return ((target as ILocalReferenceOperation)?.Local, assignment.Syntax);

            static IOperation WithoutDeclaration(IOperation operation)
                => operation is IDeclarationExpressionOperation declaration ? declaration.Expression : operation;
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
                    if (flow.To.Equals(reference.Holder) && Carries(flow, reference.Object, needs))
                        pending.Enqueue((flow.From, reference.Object));
                }
            }

            return bits;
        }

        // Whether `flow` can make its target refer to the object place `o`.
        private static bool Carries(in Flow flow, int o, Dictionary<(Holder Holder, int Object), int> needs)
            => needs.ContainsKey((flow.From, o)) && needs.TryGetValue((flow.To, o), out var need) && !(flow.Fresh && need == 0);

        // The changes to the references, one mark per node, so that flows at one node all read
        // what stood before it.
        private void AddReferenceChanges(
            List<PathMark> marks,
            Discovery found,
            List<Flow> flows,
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

            foreach (var (local, node) in UnknownWrites(needs))
                Change(node, 0, MaskOf(bits, b => SymbolEqualityComparer.Default.Equals(b.Holder.Local, local)));

            foreach (var flow in flows)
            {
                foreach (var ((holder, o), to) in bits)
                {
                    if (!flow.To.Equals(holder) || !Carries(flow, o, needs))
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

        // The writes that may give a local a container it referred to before by a way that no flow
        // describes, so that every reference of the local stands after them:
        //
        //   TryGet(out items, view);                  the call may give `items` what `view` is
        //   if (o is Stream?[] z) items = z;          z may be the container o refers to
        //   map[0] = view;  items = map[0];           and so may anything map holds
        //   var get = () => view;  items = get();     or anything get can reach
        //
        // A carrier is a local that may lead to a container in such a way. A write from a value
        // that no carrier takes part in, such as `items = Make();`, is not one of these.
        private List<(ILocalSymbol Local, SyntaxNode Node)> UnknownWrites(Dictionary<(Holder Holder, int Object), int> needs)
        {
            var holders = needs.Keys.Select(n => n.Holder.Local).OfType<ILocalSymbol>().ToHashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
            var carriers = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
            var unknown = new List<(ILocalSymbol Local, SyntaxNode Node)>();
            var pending = new Queue<ILocalSymbol>(holders);
            while (pending.TryDequeue(out var source))
            {
                foreach (var (reference, write, _) in ReferencesOf(source))
                {
                    if (write is not null)
                        continue;
                    var inHome = IsInHome(reference, source);
                    foreach (var start in inHome ? [reference] : UsesOfFunctionsAround(reference, source).Prepend(reference))
                    {
                        foreach (var (local, node, modelled) in ReceiversOf(start))
                        {
                            if (modelled && inHome && holders.Contains(local) && !carriers.Contains(source))
                                continue;
                            unknown.Add((local, node));
                            if (carriers.Add(local))
                                pending.Enqueue(local);
                        }
                    }
                }
            }

            return unknown.FindAll(u => holders.Contains(u.Local) && WritesOf(u.Local).Contains(u.Node));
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

        // The locals that may get, or get hold of, what `value` yields, and the node where they
        // do. `Modelled` is set for a local that is initialized, assigned or deconstructed into:
        // when that local can refer to a container, a flow describes it, see LocalsGiven.
        private static IEnumerable<(ILocalSymbol Local, SyntaxNode Node, bool Modelled)> ReceiversOf(IOperation value)
        {
            for (var node = value; node.Parent is { } parent; node = parent)
            {
                switch (parent)
                {
                    case IVariableInitializerOperation { Parent: IVariableDeclaratorOperation declarator }:
                        yield return (declarator.Symbol, declarator.Syntax, true);
                        yield break;
                    case IAssignmentOperation assignment:
                        if (ReferenceEquals(assignment.Target, node))
                            yield break;
                        foreach (var target in LocalsWritten(assignment.Target))
                            yield return (target, assignment.Syntax, true);
                        if (RootLocalOf(assignment.Target) is { } changed && assignment.Target is not ILocalReferenceOperation)
                            yield return (changed, assignment.Syntax, false);
                        break;
                    case IForEachLoopOperation loop:
                        if (ReferenceEquals(loop.Collection, node))
                        {
                            foreach (var item in loop.Locals)
                                yield return (item, loop.Syntax, false);
                        }

                        yield break;
                    case IIsPatternOperation or ISwitchOperation or ISwitchExpressionOperation:
                        foreach (var named in parent.Descendants().Select(PatternLocalOf).OfType<ILocalSymbol>())
                            yield return (named, parent.Syntax, false);
                        break;
                    case IArgumentOperation { Parent: { } call }:
                        foreach (var given in LocalsGivenBy(call))
                            yield return (given, call.Syntax, false);
                        if (call is IInvocationOperation { Instance: { } instance } && RootLocalOf(instance) is { } receiver)
                            yield return (receiver, call.Syntax, false);
                        break;
                    case IInvocationOperation or IDynamicInvocationOperation or IDynamicObjectCreationOperation:
                        foreach (var given in LocalsGivenBy(parent))
                            yield return (given, parent.Syntax, false);
                        if (parent is IDynamicInvocationOperation dynamicCall && RootLocalOf(dynamicCall.Operation) is { } called)
                            yield return (called, parent.Syntax, false);
                        break;
                }

                if (!CanCarry(parent) && parent is not ISwitchExpressionArmOperation)
                    yield break;
            }
        }

        // The locals that `call` may write through a `ref` or `out` argument, a dynamic call
        // included, whose arguments are its direct children.
        private static IEnumerable<ILocalSymbol> LocalsGivenBy(IOperation call)
            => call.ChildOperations
                .Where(a => (a is IArgumentOperation argument ? argument.Parameter?.RefKind : DynamicArgumentRefKind(call, a)) is RefKind.Ref or RefKind.Out)
                .Select(a => RootLocalOf(a is IArgumentOperation argument ? argument.Value : a))
                .OfType<ILocalSymbol>();

        // The locals that `target` of an assignment writes, those of a deconstruction included.
        private static IEnumerable<ILocalSymbol> LocalsWritten(IOperation target) => target switch
        {
            ILocalReferenceOperation local => [local.Local],
            IDeclarationExpressionOperation declaration => LocalsWritten(declaration.Expression),
            ITupleOperation tuple => tuple.Elements.SelectMany(LocalsWritten),
            _ => [],
        };

        // The local that `location` is, or is a member or element of: `map` in `map[0].Next`.
        private static ILocalSymbol? RootLocalOf(IOperation location)
        {
            for (var node = location; ;)
            {
                switch (node)
                {
                    case ILocalReferenceOperation local:
                        return local.Local;
                    case IDeclarationExpressionOperation declaration:
                        node = declaration.Expression;
                        break;
                    case IConversionOperation conversion:
                        node = conversion.Operand;
                        break;
                    case IArrayElementReferenceOperation element:
                        node = element.ArrayReference;
                        break;
                    case IMemberReferenceOperation { Instance: { } instance }:
                        node = instance;
                        break;
                    case IDynamicMemberReferenceOperation { Instance: { } instance }:
                        node = instance;
                        break;
                    default:
                        return null;
                }
            }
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
