using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace RoslynCodeLens.Tools;

public static partial class FindDisposableMisuseLogic
{
    private sealed partial class OwnershipAnalysis
    {
        // A mask holds one bit per place, see PathMark.
        private const int MaxPlaces = 64;

        // One thing that can hold the value created at the origin, see PlaceMap. A local place
        // has `Local`; an object place, an array or collection created in the method, has none.
        // `Binding` is the object place a local place refers to, `items` to the array in
        // `var items = new[] { s };`, or -1. `ValueContainer` is set for a local that holds the
        // value inside a value of its own, a tuple: `pair.Item1 = null` empties it. `Requires` is
        // the place itself and the object places it reaches the value through. `NonNull` is set
        // when the local is null exactly when it does not hold the value, see NonNullOf.
        private sealed class Place(ILocalSymbol? local, int binding, IOperation? creation)
        {
            public ILocalSymbol? Local { get; } = local;
            public int Binding { get; } = binding;
            public IOperation? Creation { get; } = creation;
            public bool ValueContainer { get; set; }
            public bool NonNull { get; set; } = true;
            public bool ViaConstructor { get; set; }
            public ulong Requires { get; set; }
        }

        // A fill found by place discovery: `Target` holds the value exactly when `Source` does,
        // from where `Node` ends on. For an object place `Node` is the read of the source.
        // `KeepsNull` is set when the target is null exactly when the source is, see NonNullOf.
        // `Joins` is set on a later read of the same source into the same creation, which adds
        // to the earlier reads, see PathMark.
        private readonly record struct Fill(SyntaxNode Node, int Target, int Source, bool Wrapped, bool KeepsNull, bool Joins = false);

        // The places that hold the value created at `start` in `local`, and the events that
        // change them, as marks for the path search, or null when the source order decides.
        //
        // Discovery starts at the origin local, place 0, and follows every reference of a place
        // local whose value goes into another local of the same function, see TargetOf:
        //
        //   var t = s;                  t is a local place filled from s
        //   var h = new Holder(s);      h holds a wrapper of s
        //   var items = new[] { s };    the array is an object place filled from s, and items a
        //                               local place that refers to it
        //   var pair = (s, 0);          pair holds s in a tuple, a value of its own: a copy
        //                               `var copy = pair;` is a separate place
        //
        // and repeats from each new place. A target is not a place, and the reference that feeds
        // it is judged as a release, when it is a local of another function, a using local, when
        // a conditional, `??` or switch arm is on the way, or when the target holds the value in
        // a container that a lambda or local function may change, see VisibleChangeAt. More than
        // 64 places, or a place local written where the source order cannot place it, see
        // IsWrittenOutOfOrder, leave the decision to the source order. A local that may refer
        // to an array, collection or tuple of a place, through an arm or as an element of it, is
        // not a place either, but a change through it clears what it may refer to, see AliasesOf.
        private LocalMarks? PlacesOf(ILocalSymbol local, SyntaxNode start)
        {
            var found = new Discovery(local);
            while (found.Pending.Count > 0)
            {
                var source = found.Pending.Dequeue();
                foreach (var (reference, write, _) in ReferencesOf(found.Places[source].Local!))
                {
                    if (write is null && !AddTargetOf(found, start, source, reference))
                        return null;
                }
            }

            AliasesOf(found);
            RequiresOf(found.Places, found.Fills);
            NonNullOf(found.Places, found.Fills);
            return new LocalMarks(EventsOf(local, start, found, out var hasHandOff), hasHandOff, PlaceMapOf(found.Places));
        }

        // What place discovery has found so far for the origin local, place 0, see PlacesOf.
        // `Assigned` maps an object place to the local place its creation is assigned to, and
        // `Starts` each place local to the nodes where a fill sets it. `Aliases` maps each local
        // that may refer to object places to those places, see AliasesOf.
        private sealed class Discovery(ILocalSymbol origin)
        {
            private readonly Dictionary<(ILocalSymbol Local, int Binding), int> _localKeys = new() { [(origin, -1)] = 0 };
            private readonly Dictionary<(IOperation Creation, int Source), int> _objectKeys = new();

            public ILocalSymbol Origin { get; } = origin;
            public List<Place> Places { get; } = [new(origin, -1, null)];
            public Dictionary<int, int> Assigned { get; } = new();
            public List<Fill> Fills { get; } = new();
            public HashSet<IOperation> Feeds { get; } = new();
            public Dictionary<ILocalSymbol, HashSet<SyntaxNode>> Starts { get; } = new(SymbolEqualityComparer.Default);
            public Queue<int> Pending { get; } = new([0]);
            public Dictionary<ILocalSymbol, HashSet<(int Object, int Depth)>> Aliases { get; } = new(SymbolEqualityComparer.Default);
            private readonly Dictionary<int, (int Source, int Depth)> _sourceOf = new();

            // The object places that a change `depth` element reads into the object place
            // `container` may empty, see VisibleChangeAt: the container and each object place it
            // holds, through the arrays, collections and tuples its source refers to, no deeper
            // than `depth`. In `var items = new[] { s }; var mid = new[] { items };
            // var outer = new[] { mid };` the `mid` array is 1 read into `outer` and the `items`
            // array 2, so `outer[0][0] = null` empties `outer` and `mid` but leaves `items`. A
            // depth is never taken for more than it is, so a change is never missed.
            // `depth` capped at the depth of the deepest object place within `container`: a
            // deeper change empties the same places, and the cap keeps an alias that refers to
            // itself a read deeper, `b = (object[])b[0];`, from growing without end.
            public int CappedDepth(int container, int depth)
            {
                var seen = new List<int>();
                var at = 0;
                var deepest = 0;
                for (var o = container; o >= 0 && !seen.Contains(o); o = Places[_sourceOf[o].Source].Binding)
                {
                    seen.Add(o);
                    deepest = at;
                    at += _sourceOf[o].Depth;
                }

                return Math.Min(depth, deepest);
            }

            public List<int> ObjectsAt(int container, int depth)
            {
                var within = new List<int>();
                var at = 0;
                for (var o = container; o >= 0 && at <= depth && !within.Contains(o); o = Places[_sourceOf[o].Source].Binding)
                {
                    within.Add(o);
                    at += _sourceOf[o].Depth;
                }

                return within;
            }

            // The local place of `target` bound to `binding`, new ones queued for discovery, or
            // null past the place limit.
            public int? LocalPlace(ILocalSymbol target, int binding)
            {
                if (_localKeys.TryGetValue((target, binding), out var known))
                    return known;
                if (Places.Count == MaxPlaces)
                    return null;
                Places.Add(new Place(target, binding, null));
                _localKeys[(target, binding)] = Places.Count - 1;
                Pending.Enqueue(Places.Count - 1);
                return Places.Count - 1;
            }

            // The object place for what `container` creates from `source`, `depth` element reads
            // into it, or null past the place limit. It is filled where `reference` reads the source, so a later element that
            // writes the source does not change what the container got: in
            // `new[] { s, s = new MemoryStream() }` the array keeps the first value. Each later
            // read of the same source joins the first, so in `new[] { s, s = t, s }` the array
            // holds the value when any read saw it.
            public int? ObjectPlace(IOperation container, int source, int depth, bool wrapped, IOperation reference)
            {
                if (_objectKeys.TryGetValue((container, source), out var known))
                {
                    // A shallower read of the same source can be changed by a shallower write.
                    _sourceOf[known] = (source, Math.Min(depth, _sourceOf[known].Depth));
                    Fills.Add(new Fill(reference.Syntax, known, source, wrapped, KeepsNull: true, Joins: true));
                    return known;
                }

                if (Places.Count == MaxPlaces)
                    return null;
                Places.Add(new Place(null, -1, container));
                _objectKeys[(container, source)] = Places.Count - 1;
                _sourceOf[Places.Count - 1] = (source, depth);
                Fills.Add(new Fill(reference.Syntax, Places.Count - 1, source, wrapped, KeepsNull: true));
                return Places.Count - 1;
            }
        }

        // Adds the place that `reference`, a read of place `source`, fills, if any, see PlacesOf.
        // False when the source order decides.
        private bool AddTargetOf(Discovery found, SyntaxNode start, int source, ILocalReferenceOperation reference)
        {
            var from = found.Places[source];

            // The origin assignment reads the value only when a loop runs it again: in
            // `foreach (var m in inner) s = new Wrap(m, s);` each pass wraps the value of the pass
            // before, and so does `s = new Wrap(s ?? first)`. That is a fill of place 0 at the
            // origin itself, see HandOffPaths.
            if (start is AssignmentExpressionSyntax
                && start.Span.Contains(reference.Syntax.Span)
                && IsInLoopAround(start, start)
                && from.Binding < 0
                && !from.ValueContainer
                && TargetOf(reference, wrapped: false, heldValue: true) is { Contained: false } again
                && SymbolEqualityComparer.Default.Equals(again.Local, found.Origin)
                && ReferenceEquals(again.Start, start))
            {
                found.Fills.Add(new Fill(start, 0, source, again.Wrapped, KeepsNull: !again.ThroughCall && KeepsValue(reference)));
                found.Feeds.Add(reference);
                return true;
            }

            if (TargetOf(reference, wrapped: false) is not { } target
                || !SymbolEqualityComparer.Default.Equals(target.Local.ContainingSymbol, found.Origin.ContainingSymbol)
                || (SymbolEqualityComparer.Default.Equals(target.Local, found.Origin) && ReferenceEquals(target.Start, start)))
            {
                return true;
            }

            var container = target.Container is { Type.IsValueType: false } ? target.Container : null;
            if ((target.Contained || from.Binding >= 0 || from.ValueContainer) && IsChangedElsewhere(target.Local))
                return true;
            if (IsWrittenOutOfOrder(target.Local, ReferencesOf(target.Local)))
                return false;

            int filled;
            if (container is not null)
            {
                if (found.ObjectPlace(container, source, ContainerDepth(reference, container), target.Wrapped, reference) is not { } created
                    || found.LocalPlace(target.Local, created) is not { } bound)
                {
                    return false;
                }

                found.Assigned[created] = bound;
                found.Fills.Add(new Fill(target.Start, bound, created, Wrapped: false, KeepsNull: false));
                filled = bound;
            }
            else
            {
                // A local is set where its assignment ends, so a write of the source between the
                // read and there, `var pair = (s, s = new MemoryStream());`, would be taken for
                // what the local got. The graph cannot place the fill, so the source order decides.
                if (IsWrittenBetween(from.Local!, reference.Syntax, target.Start)
                    || found.LocalPlace(target.Local, from.Binding) is not { } copy)
                {
                    return false;
                }

                filled = copy;
                var direct = !target.Wrapped && !target.ThroughCall && !target.Contained && KeepsValue(reference);
                found.Places[filled].ValueContainer |= target.Contained || (direct && from.ValueContainer);

                // A self-wrap of the origin, `s = new BufferedStream(s)`, keeps it non-null:
                // a constructor never gives null.
                var keepsNull = filled == 0 ? !target.ThroughCall && KeepsValue(reference) : direct;
                found.Fills.Add(new Fill(target.Start, filled, source, target.Wrapped, keepsNull));
            }

            // A self-wrap, `s = new BufferedStream(s)`, does not make `s` a place reached
            // through a constructor: it still holds the value, inside the wrapper.
            if (filled != source)
                found.Places[filled].ViaConstructor |= target.Wrapped || from.ViaConstructor;
            found.Feeds.Add(reference);
            if (!found.Starts.TryGetValue(target.Local, out var at))
                found.Starts[target.Local] = at = [];
            at.Add(target.Start);
            return true;
        }

        // The locals that may refer to an object place without holding the value as a place
        // does, see Discovery.Aliases. A change through such a local may empty the object, so it
        // clears it, see EventsOf, but nothing else the local does counts for the value:
        //
        //   var b = k ? items : other;   b may refer to the `items` array, see IsArmOnTheWay
        //   var inner = outer[0];        inner refers to what `outer` holds 1 read in, so a
        //                                change through it is 1 read deeper, see ObjectsAt
        //   var c = b;                   c may refer to what b may refer to
        //
        // A release through such a local does not count: in `var b = k ? items : other;
        // _items = b;` the store keeps the value only when `k` holds, which the search cannot
        // tell. The read that feeds it is judged as before, see ReleaseOf. Taking every alias
        // to change what it may refer to can report correct code, which is better than missing
        // a leak, see #690.
        private void AliasesOf(Discovery found)
        {
            var pending = new Queue<ILocalSymbol>();
            void Add(ILocalSymbol alias, List<(int Object, int Depth)> objects, int reads)
            {
                if (!found.Aliases.TryGetValue(alias, out var known))
                    found.Aliases[alias] = known = [];
                var grew = false;
                foreach (var (o, depth) in objects)
                    grew |= known.Add((o, found.CappedDepth(o, depth + reads)));
                if (grew)
                    pending.Enqueue(alias);
            }

            foreach (var place in found.Places)
            {
                if (place is not { Local: { } holder, Binding: >= 0 })
                    continue;
                foreach (var (reference, write, _) in ReferencesOf(holder))
                {
                    if (write is null && AliasTargetOf(reference, found.Origin, copies: false) is { } alias)
                        Add(alias.Local, [(place.Binding, 0)], alias.Reads);
                }
            }

            while (pending.Count > 0)
            {
                var holder = pending.Dequeue();
                var objects = new List<(int Object, int Depth)>(found.Aliases[holder]);
                foreach (var (reference, write, _) in ReferencesOf(holder))
                {
                    if (write is null && AliasTargetOf(reference, found.Origin, copies: true) is { } alias)
                        Add(alias.Local, objects, alias.Reads);
                }
            }
        }

        // The local of the origin's function that what `reference` reads goes into through a
        // conditional, `??` or switch arm, or as the container an element read gives, see
        // ElementReadOf, and how many element reads were on the way. A direct copy counts only
        // with `copies`: a place local's copies are places themselves.
        private static (ILocalSymbol Local, int Reads)? AliasTargetOf(ILocalReferenceOperation reference, ILocalSymbol origin, bool copies)
        {
            IOperation node = reference;
            var arm = false;
            var reads = 0;
            while (node.Parent is { } parent)
            {
                if (parent is IConversionOperation { OperatorMethod: null })
                {
                    node = parent;
                }
                else if (parent is ICoalesceOperation
                         || parent is IConditionalOperation conditional && !ReferenceEquals(conditional.Condition, node))
                {
                    node = parent;
                    arm = true;
                }
                else if (parent is ISwitchExpressionArmOperation switchArm && ReferenceEquals(switchArm.Value, node))
                {
                    node = switchArm.Parent!;
                    arm = true;
                }
                else if (ElementReadOf(node, parent) is { } read)
                {
                    node = read;
                    reads++;
                }
                else
                {
                    break;
                }
            }

            return (arm || reads > 0 || copies)
                   && LocalTargetOf(node, node.Parent, wrapped: false) is { } target
                   && SymbolEqualityComparer.Default.Equals(target.Local.ContainingSymbol, origin.ContainingSymbol)
                ? (target.Local, reads)
                : null;
        }

        // How many arrays, collections and tuples lie between `reference` and `container`, the
        // creation that holds what it reads, the creation itself included: 1 in
        // `new[] { items }`, 2 in `new[] { (items, 0) }`. A wrapper on the way, as in
        // `new[] { new Holder(items) }`, is not counted.
        private static int ContainerDepth(IOperation reference, IOperation container)
        {
            var depth = 0;
            for (IOperation node = reference, parent = reference.Parent!; ; node = parent, parent = parent.Parent!)
            {
                if (parent is IArrayCreationOperation or ICollectionExpressionOperation or ITupleOperation
                    || parent is IObjectCreationOperation creation && ReferenceEquals(creation.Initializer, node))
                {
                    depth++;
                }

                if (ReferenceEquals(parent, container))
                    return depth;
            }
        }

        // A place needs itself and the object places it reaches the value through: in
        // `var items = new[] { s }; var outer = new[] { items };` a release through `outer`
        // needs `outer`, its array and the `items` array, and `items[0] = null` empties `outer`
        // too. Worked out to a fixpoint, because a place may be filled from several places.
        private static void RequiresOf(List<Place> places, List<Fill> fills)
        {
            var objects = 0UL;
            for (var i = 0; i < places.Count; i++)
            {
                places[i].Requires = 1UL << i;
                if (places[i].Local is null)
                    objects |= 1UL << i;
            }

            for (var changed = true; changed;)
            {
                changed = false;
                foreach (var fill in fills)
                {
                    var target = places[fill.Target];
                    var through = places[fill.Source].Local is null ? places[fill.Source].Requires : places[fill.Source].Requires & objects;
                    if ((target.Requires | through) != target.Requires)
                    {
                        target.Requires |= through;
                        changed = true;
                    }
                }
            }
        }

        // Whether each local place is null exactly when it does not hold the value: the origin
        // holds what its creation gave, and every fill keeps that only when it is a direct copy,
        // see KeepsValue, of a place that keeps it too. A copy of a value that came through a
        // call or a user-defined conversion may hold null as well:
        //
        //   Ticket? t = s;     the conversion may give null
        //   var u = t;         so u may be null while it holds the value
        //
        // Worked out to a fixpoint, because a place may be filled from several places. An object
        // place is never null.
        private static void NonNullOf(List<Place> places, List<Fill> fills)
        {
            for (var changed = true; changed;)
            {
                changed = false;
                foreach (var fill in fills)
                {
                    var target = places[fill.Target];
                    if (target.Local is not null && target.NonNull && !(fill.KeepsNull && places[fill.Source].NonNull))
                    {
                        target.NonNull = false;
                        changed = true;
                    }
                }
            }
        }

        // The events on the places, in the order the search applies events that share a node.
        // A fill is a Set of its target from the places its source requires. A second run of a
        // creation site makes a new object, so its Set is followed by a Clear of every other
        // local place bound to the object: such a local still refers to the old object, whose
        // contents the search no longer follows. The local that the creation is assigned to is
        // set at its assignment, after a Clear of its places bound elsewhere.
        //
        // Every other write to a place local, an initialized declaration included, is a Clear of
        // each of its places: `Stream? t = null;` in a loop drops what `t` held in the pass
        // before. A declaration without an initializer runs no operation the graph can place,
        // and needs no Clear: the local is written before any read in the same pass.
        //
        // A visible change through a place local, see VisibleChangeAt, clears each object it is
        // bound to, whether or not it still refers to that object on the path, and a tuple
        // local's own place. A change through an element, `outer[0][0] = null`, clears each
        // object it may empty, see Discovery.ObjectsAt. A change through an alias, see AliasesOf,
        // clears the objects it may refer to in the same way. Every other reference that releases, hands on or wraps the
        // value, see ReleaseOf, is a release that requires the place it reads.
        private List<PathMark> EventsOf(ILocalSymbol local, SyntaxNode start, Discovery found, out bool hasHandOff)
        {
            var places = found.Places;
            var marks = SetsOf(found);
            hasHandOff = false;
            var seen = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
            foreach (var place in places)
            {
                if (place.Local is { } holder && seen.Add(holder))
                    hasHandOff |= AddEventsOfHolder(marks, holder, local, start, found);
            }

            foreach (var (alias, objects) in found.Aliases)
            {
                foreach (var (reference, _, _) in ReferencesOf(alias))
                {
                    // A change inside a lambda or local function cannot be placed, the known
                    // limit VisibleChangeAt describes.
                    if (VisibleChangeAt(reference) is { } change && IsInHome(reference, alias))
                    {
                        foreach (var (o, depth) in objects)
                            AddObjectClears(marks, change with { Depth = change.Depth + depth }, o, found);
                    }
                }
            }

            return marks;
        }

        // The Sets of every fill, each object Set with the Clears of the other local places bound
        // to the object, and each local Set with the Clears of the local's places not set there.
        private static List<PathMark> SetsOf(Discovery found)
        {
            var places = found.Places;
            var marks = new List<PathMark>();
            var setsAt = new Dictionary<(ILocalSymbol Local, SyntaxNode Node), List<int>>();
            foreach (var fill in found.Fills)
            {
                if (places[fill.Target].Local is { } target)
                {
                    if (!setsAt.TryGetValue((target, fill.Node), out var targets))
                        setsAt[(target, fill.Node)] = targets = [];
                    targets.Add(fill.Target);
                    continue;
                }

                marks.Add(SetOf(fill, places));
                if (fill.Joins)
                    continue;
                for (var i = 0; i < places.Count; i++)
                {
                    if (places[i].Binding == fill.Target && i != found.Assigned.GetValueOrDefault(fill.Target, -1))
                        marks.Add(new PathMark(fill.Node, PathMarkKind.Clear, Place: i));
                }
            }

            foreach (var ((target, node), targets) in setsAt)
            {
                foreach (var other in PlacesOfLocal(places, target))
                {
                    if (!targets.Contains(other))
                        marks.Add(new PathMark(node, PathMarkKind.Clear, Place: other));
                }
            }

            // Fills of one place at one node are alternatives: `var pair = (s, t);` holds the value
            // when either element does, so each fill after the first joins it, see PathMark.
            var filledAt = new HashSet<(int Target, SyntaxNode Node)>();
            foreach (var fill in found.Fills)
            {
                if (places[fill.Target].Local is not null)
                    marks.Add(SetOf(fill, places) with { Joins = !filledAt.Add((fill.Target, fill.Node)) });
            }

            return marks;
        }

        // The Clears and releases of one place local, see EventsOf, and whether a release among
        // them hands the value on.
        private bool AddEventsOfHolder(List<PathMark> marks, ILocalSymbol holder, ILocalSymbol local, SyntaxNode start, Discovery found)
        {
            var places = found.Places;
            var own = PlacesOfLocal(places, holder);
            var setAt = found.Starts.GetValueOrDefault(holder) ?? [];
            foreach (var reference in holder.DeclaringSyntaxReferences)
            {
                var declaration = reference.GetSyntax();
                if (declaration is VariableDeclaratorSyntax { Initializer: not null } or SingleVariableDesignationSyntax
                    && !setAt.Contains(declaration) && !ReferenceEquals(declaration, start))
                {
                    AddClears(marks, declaration, own);
                }
            }

            var releaseStart = SymbolEqualityComparer.Default.Equals(holder, local) ? start : EarliestOf(setAt) ?? start;
            var hasHandOff = false;
            foreach (var (reference, write, _) in ReferencesOf(holder))
            {
                // A `ref` argument is a write of the local and a visible change of the object
                // it referred to before: `Reset(ref items)` may empty that array, which
                // another local can still refer to.
                if (VisibleChangeAt(reference) is { } change)
                {
                    foreach (var p in own)
                    {
                        if (places[p].Binding >= 0)
                            AddObjectClears(marks, change, places[p].Binding, found);
                        if (places[p].ValueContainer)
                            marks.Add(new PathMark(change.Node, PathMarkKind.Clear, Place: p));
                    }
                }

                if (write is not null)
                {
                    if (!setAt.Contains(write.Syntax) && !ReferenceEquals(write.Syntax, start))
                        AddClears(marks, write.Syntax, own);
                    continue;
                }

                // What the origin assignment reads outside a loop is an older value.
                if (start is AssignmentExpressionSyntax && start.Span.Contains(reference.Syntax.Span) && !IsInLoopAround(start, start))
                    continue;

                if (found.Feeds.Contains(reference) || ReleaseOf(reference, holder, releaseStart) is not { } release)
                    continue;
                foreach (var p in own)
                {
                    marks.Add(new PathMark(reference.Syntax, release.Kind, Requires: places[p].Requires));
                    hasHandOff |= release.HandOff || places[p].ViaConstructor;
                }
            }

            return hasHandOff;
        }

        // Whether a write of `local` other than `target` itself lies after `read` and inside
        // `target`, the declarator or assignment that takes the value: the self-wrap
        // `s = new BufferedStream(s)` is the fill, not a write between.
        private bool IsWrittenBetween(ILocalSymbol local, SyntaxNode read, SyntaxNode target)
            => ReferencesOf(local).Exists(r => r.Write is not null
                                               && !ReferenceEquals(r.Write.Syntax, target)
                                               && r.Position > read.Span.End
                                               && target.Span.Contains(r.Reference.Syntax.Span));

        // The Clears of a change of the object place `container`, see EventsOf.
        private static void AddObjectClears(List<PathMark> marks, (SyntaxNode Node, int Depth) change, int container, Discovery found)
        {
            foreach (var o in found.ObjectsAt(container, change.Depth))
                marks.Add(new PathMark(change.Node, PathMarkKind.Clear, Place: o));
        }

        private static void AddClears(List<PathMark> marks, SyntaxNode node, List<int> own)
        {
            foreach (var p in own)
                marks.Add(new PathMark(node, PathMarkKind.Clear, Place: p));
        }

        private static SyntaxNode? EarliestOf(HashSet<SyntaxNode> nodes)
        {
            SyntaxNode? earliest = null;
            foreach (var node in nodes)
            {
                if (earliest is null || node.SpanStart < earliest.SpanStart)
                    earliest = node;
            }

            return earliest;
        }

        private static PathMark SetOf(in Fill fill, List<Place> places)
            => new(fill.Node, PathMarkKind.Set, Place: fill.Target, From: places[fill.Source].Requires, Wrapped: fill.Wrapped, Joins: fill.Joins);

        private static List<int> PlacesOfLocal(List<Place> places, ILocalSymbol local)
        {
            var own = new List<int>();
            for (var i = 0; i < places.Count; i++)
            {
                if (SymbolEqualityComparer.Default.Equals(places[i].Local, local))
                    own.Add(i);
            }

            return own;
        }

        // What a null test can read: each local whose places are null exactly when they do not
        // hold the value, see NonNullOf. A local that got the value through a call or a
        // user-defined conversion, directly or through a copy, may hold null or another object
        // at a null test. Every local place reaches the value with what it requires.
        private static PlaceMap PlaceMapOf(List<Place> places)
        {
            var localPlaces = new Dictionary<ILocalSymbol, ulong>(SymbolEqualityComparer.Default);
            var mixed = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
            var reaches = new List<ulong>();
            for (var i = 0; i < places.Count; i++)
            {
                if (places[i].Local is not { } holder)
                    continue;
                reaches.Add(places[i].Requires);
                if (!places[i].NonNull)
                    mixed.Add(holder);
                localPlaces[holder] = localPlaces.GetValueOrDefault(holder) | (1UL << i);
            }

            foreach (var holder in mixed)
                localPlaces.Remove(holder);
            return new PlaceMap(localPlaces, reaches);
        }

        // What one reference that reads the value does with it, as a release mark kind, and
        // whether that hands the value on rather than disposing it, or null for neither. A
        // constructor argument whose creation is owned is a wrapper hand-off. A disposal in the
        // local's own function is a full release. A return, store or hand-on, see
        // IsOwned(IOperation), or a delegate that takes the value along, see
        // IsReleasedByDelegate, is a full release that hands it on. A disposal inside a lambda
        // runs only when the delegate does, so it counts only as a delegate release.
        private (PathMarkKind Kind, bool HandOff)? ReleaseOf(IOperation reference, ILocalSymbol local, SyntaxNode start)
        {
            if (ResultConsumerOf(reference).Consumer is IArgumentOperation { Parent: IObjectCreationOperation creation })
                return IsOwned(creation) ? (PathMarkKind.WrapperHandOff, true) : null;

            var (child, consumer) = ConsumerOf(reference);
            if (DisposalOf(child, consumer) is not null && IsInHome(reference, local))
                return (PathMarkKind.FullRelease, false);

            return IsOwned(reference) || IsReleasedByDelegate(reference, local, start)
                ? (PathMarkKind.FullRelease, true)
                : null;
        }

        // Whether a reference of the local changes its contents inside a lambda or local
        // function, where the search cannot place the change, see VisibleChangeAt.
        private bool IsChangedElsewhere(ILocalSymbol local)
            => ReferencesOf(local).Exists(r => VisibleChangeAt(r.Reference) is not null && !IsInHome(r.Reference, local));

        // Whether the value read by `reference` reaches its target unchanged: only identity and
        // reference conversions keep it. A user-defined conversion, `Ticket? t = s;`, can return
        // null or another object, and a try-cast, `var f = s as FileStream;`, gives null when it
        // fails, so `f` may be null while `s` still holds the value.
        private static bool KeepsValue(IOperation reference)
        {
            for (var node = reference.Parent; node is IConversionOperation conversion; node = conversion.Parent)
            {
                if (conversion.OperatorMethod is not null
                    || conversion.IsTryCast
                    || !(conversion.Conversion.IsIdentity || conversion.Conversion.IsReference))
                {
                    return false;
                }
            }

            return true;
        }
    }
}
