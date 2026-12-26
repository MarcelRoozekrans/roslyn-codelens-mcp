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

            // Whatever may refer to an object unseen, see AddUnseenFlows.
            public static Holder Elsewhere => new(null, -1);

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
        // old container takes part in it, see AddUnseenFlows. Past 64 references the rest are taken
        // to stand always.
        private ObjectReferences ReferencesFrom(Discovery found)
        {
            var flows = new List<Flow>(found.Flows);
            var needs = NeedsOf(found, flows);
            var changes = ChangesOf(needs);
            AddUnseenFlows(found.Origin, needs, flows);
            var bits = BitsOf(flows, needs, changes);
            var marks = new List<PathMark>();
            foreach (var (node, holder, place, always) in changes)
                marks.Add(new PathMark(node, PathMarkKind.Clear, Place: place, Through: always ? 0 : bits.GetValueOrDefault((holder, place))));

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
        // call or a new container, see AddUnseenFlows.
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
        // refers to it. `Always` is set when the local is written between its read and the change,
        // which then is of what it referred to before, `items[0] = (items = Make())[0]`. A change inside a lambda or local function cannot be placed, the known
        // limit VisibleChangeAt describes.
        private List<(SyntaxNode Node, Holder Holder, int Object, bool Always)> ChangesOf(Dictionary<(Holder Holder, int Object), int> needs)
        {
            var changes = new List<(SyntaxNode Node, Holder Holder, int Object, bool Always)>();
            foreach (var ((holder, o), need) in needs)
            {
                if (holder.Local is not { } local)
                    continue;
                foreach (var (reference, _, _) in ReferencesOf(local))
                {
                    if (VisibleChangeAt(reference) is { } change && change.Depth >= need && IsInHome(reference, local))
                        changes.Add((change.Node, holder, o, IsWrittenBetween(local, reference.Syntax, change.Node)));
                }
            }

            return changes;
        }

        // A bit for each reference that a change depends on, itself or through flows, up to the
        // limit. A reference without one is taken to stand always, as is that of a local written
        // where the source order cannot place it, see IsWrittenOutOfOrder.
        private Dictionary<(Holder Holder, int Object), ulong> BitsOf(
            List<Flow> flows, Dictionary<(Holder Holder, int Object), int> needs, List<(SyntaxNode Node, Holder Holder, int Object, bool Always)> changes)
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

        // Adds the flows that LocalsGiven does not follow, so that a local keeps or gets back each
        // reference that a write may give it. They are weak, except that a reference they pass on
        // may be passed on again. What takes part in the same expression as a container is taken
        // to get hold of it, see PartOf:
        //
        //   TryGet(out items, view);              items may refer to what view does
        //
        // Everything else that may get hold of one is a single holder, Elsewhere, from where any
        // later write that reads something not followed may get it:
        //
        //   map[0] = view;    items = map[0];     another local, by whatever name it is read
        //   Keep(view);       items = Kept();     a member, a parameter, a call that may use one
        //   get = () => view; items = get();      a function that captures the local
        //
        // A write that reads no such thing, `items = new Stream?[1];`, gives another container,
        // and so does `items = Make();` as long as no container went elsewhere. Which of the unseen
        // holders has it is not tracked: a list of ways between them always missed one.
        private void AddUnseenFlows(ILocalSymbol origin, Dictionary<(Holder Holder, int Object), int> needs, List<Flow> flows)
        {
            if (needs.Count == 0)
                return;
            var followed = needs.Keys.Select(n => n.Holder.Local).OfType<ILocalSymbol>().ToHashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
            var unseen = new HashSet<Flow>();
            foreach (var source in followed)
            {
                var captured = false;
                foreach (var (reference, write, _) in ReferencesOf(source))
                {
                    if (write is not null || reference.IsDeclaration || PartOf(reference, origin) is not { } part)
                        continue;
                    if (IsInHome(reference, source))
                        AddFlowsOutOf(unseen, reference, part, followed, origin);
                    else
                        captured = true;
                }

                // When the function runs is not known, so all that the local gets goes elsewhere.
                if (!captured)
                    continue;
                foreach (var flow in flows)
                {
                    if (flow.To.Equals(Holder.Of(source)))
                        unseen.Add(flow with { To = Holder.Elsewhere, Weak = true });
                }
            }

            if (unseen.Any(f => f.To.Equals(Holder.Elsewhere)))
                AddFlowsFromElsewhere(unseen, followed, origin);
            flows.AddRange(unseen);

            var pending = new Queue<Holder>(needs.Keys.Select(n => n.Holder).Distinct());
            var places = needs.Keys.Max(n => n.Object) + 1;
            while (pending.TryDequeue(out var holder))
            {
                foreach (var flow in flows)
                {
                    if (flow.From.Equals(holder) && Spread(needs, flow, places))
                        pending.Enqueue(flow.To);
                }
            }
        }

        // The flows out of a read of a followed local into the locals that `part`, the expression
        // it takes part in, writes, and elsewhere.
        private void AddFlowsOutOf(
            HashSet<Flow> unseen, ILocalReferenceOperation reference, IOperation part, HashSet<ILocalSymbol> followed, ILocalSymbol origin)
        {
            if (LocalsGiven(reference).Followed)
                return;

            var from = Holder.Of(reference.Local);
            var leaves = part.DescendantsAndSelf().Any(o => TakesIn(o, reference.Local, origin));
            foreach (var (local, node) in WrittenIn(part, reference, origin))
            {
                if (followed.Contains(local))
                    unseen.Add(new Flow(from, Holder.Of(local), node, 0, Weak: true, Always: IsWrittenBetween(reference.Local, reference.Syntax, node)));
                else
                    leaves = true;
            }

            if (leaves)
                unseen.Add(new Flow(from, Holder.Elsewhere, reference.Syntax, 0, Weak: true));
        }

        // The flows into each followed local that a write gives something not followed. A
        // followed local counts as such too when a container can be put in it, `outer[0] = view`.
        private void AddFlowsFromElsewhere(HashSet<Flow> unseen, HashSet<ILocalSymbol> followed, ILocalSymbol origin)
        {
            foreach (var value in index.Root.Descendants())
            {
                var read = value is ILocalReferenceOperation { IsDeclaration: false } reference
                    ? WriteOf(reference) is null && (!followed.Contains(reference.Local) || CanHoldContainer(reference.Local.Type, origin))
                    : IsOutside(value);
                if (!read || PartOf(value, origin) is not { } part)
                    continue;
                foreach (var (local, node) in WrittenIn(part, value, origin))
                {
                    if (followed.Contains(local))
                        unseen.Add(new Flow(Holder.Elsewhere, Holder.Of(local), node, 0, Weak: true));
                }
            }
        }

        // What reads from or leads outside the method: a parameter, a member of `this` or a static
        // one, `this` itself, or a call of code that may use one, a user-defined operator included,
        // or a lambda, which may give what it captures, `Task.Run(() => items).Result`. A
        // static method of the framework keeps nothing it is given, `Task.FromResult(items)`,
        // except the data of AppContext, and a constructor is taken to keep
        // it in the new object only.
        private static bool IsOutside(IOperation operation) => operation switch
        {
            IParameterReferenceOperation => true,
            IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } => operation.Parent is not IMemberReferenceOperation,
            IFieldReferenceOperation { Field.IsConst: true } => false,
            IMemberReferenceOperation { Instance: null or IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } } => true,
            IInvocationOperation { TargetMethod: var method } =>
                method.MethodKind is MethodKind.LocalFunction || method.IsStatic && MayKeep(method),
            IConversionOperation { OperatorMethod: { } method } => MayKeep(method),
            IBinaryOperation { OperatorMethod: { } method } => MayKeep(method),
            IUnaryOperation { OperatorMethod: { } method } => MayKeep(method),
            IDynamicInvocationOperation or IAnonymousFunctionOperation => true,
            _ => false,
        };

        private static bool MayKeep(IMethodSymbol method) => !IsOfFramework(method) || method.ContainingType.Name is "AppContext";

        private static bool IsOfFramework(ISymbol symbol)
        {
            var name = symbol.ContainingNamespace;
            while (name is { ContainingNamespace.IsGlobalNamespace: false })
                name = name.ContainingNamespace;
            return name is { Name: "System" };
        }

        // Whether `operation` can keep the container that `source` gives an expression both are
        // in: it runs code, makes an object, is written, or can hold one. An array of streams
        // that is only read cannot.
        private static bool TakesIn(IOperation operation, ILocalSymbol source, ILocalSymbol origin) => operation switch
        {
            IObjectCreationOperation or IDynamicObjectCreationOperation => CanHoldContainer(operation.Type!, origin),
            ILocalReferenceOperation { Local: var local, IsDeclaration: false } =>
                WriteOf(operation) is null && !SymbolEqualityComparer.Default.Equals(local, source) && CanHoldContainer(local.Type, origin),
            _ when !IsOutside(operation) => false,
            IInvocationOperation or IDynamicInvocationOperation or IConversionOperation or IBinaryOperation or IUnaryOperation => true,
            _ => WriteOf(operation) is null ? CanHoldContainer(operation.Type, origin) : CanLead(operation.Type, origin),
        };

        // The widest expression around `value` that may pass on what it yields: up to the statement,
        // or up to a value that cannot lead to a container, such as the result of `Fits(view)`. An
        // `Add` of a collection initializer yields nothing, but goes on into the collection.
        // Null when only such a value is read from it, `view.Length` or `view[0]`.
        private static IOperation? PartOf(IOperation value, ILocalSymbol origin)
        {
            var node = value;
            while (node.Parent is IConversionOperation conversion)
                node = conversion;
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

        // Whether a container can be put in a value of `type`: in a map of arrays, but not in an
        // array of streams.
        private static bool CanHoldContainer(ITypeSymbol? type, ILocalSymbol origin) => type switch
        {
            IArrayTypeSymbol array => CanLead(array.ElementType, origin),
            INamedTypeSymbol { IsGenericType: true } named when CanContain(type) => ArgumentsOf(named).Any(t => CanLead(t, origin)),
            _ => CanLead(type, origin),
        };

        // Whether a value of `type` may be or hold a container: not a number or a string, nor an
        // array or framework collection of those, nor the disposable value itself, as an element
        // of a `Stream[]` is when the local is one.
        private static bool CanLead(ITypeSymbol? type, ILocalSymbol origin) => type switch
        {
            null or { TypeKind: TypeKind.Enum }
                or { SpecialType: (>= SpecialType.System_Void and <= SpecialType.System_UIntPtr) or SpecialType.System_DateTime } => false,
            IArrayTypeSymbol array => CanBeIn(array.ElementType, origin),
            INamedTypeSymbol { IsGenericType: true } named when CanContain(type) && IsOfFramework(type) => ArgumentsOf(named).Any(t => CanBeIn(t, origin)),
            _ => !IsValue(type, origin),
        };

        // The type arguments of `type` and of the types it is nested in, as the key and value of
        // a `Dictionary<int, Stream[]>.ValueCollection`.
        private static IEnumerable<ITypeSymbol> ArgumentsOf(INamedTypeSymbol type)
        {
            for (var own = type; own is not null; own = own.ContainingType)
            {
                foreach (var argument in own.TypeArguments)
                    yield return argument;
            }
        }

        private static bool CanBeIn(ITypeSymbol element, ILocalSymbol origin) => IsValue(element, origin) || CanLead(element, origin);

        // Whether `type` is that of the disposable value or a base class of it other than `object`.
        private static bool IsValue(ITypeSymbol type, ILocalSymbol origin)
        {
            for (var own = origin.Type; own is { SpecialType: not SpecialType.System_Object }; own = own.BaseType)
            {
                if (SymbolEqualityComparer.Default.Equals(own, type))
                    return true;
            }

            return false;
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
