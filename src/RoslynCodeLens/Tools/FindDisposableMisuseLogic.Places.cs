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
        // the place itself and the object places it reaches the value through.
        private sealed class Place(ILocalSymbol? local, int binding, IOperation? creation)
        {
            public ILocalSymbol? Local { get; } = local;
            public int Binding { get; } = binding;
            public IOperation? Creation { get; } = creation;
            public bool ValueContainer { get; set; }
            public bool DirectCopiesOnly { get; set; } = true;
            public bool ViaConstructor { get; set; }
            public ulong Requires { get; set; }
        }

        // A fill found by place discovery: `Target` holds the value exactly when `Source` does,
        // from where `Node` ends on. For an object place `Node` is its creation.
        private readonly record struct Fill(SyntaxNode Node, int Target, int Source, bool Wrapped);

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
        // IsWrittenOutOfOrder, leave the decision to the source order.
        private LocalMarks? PlacesOf(ILocalSymbol local, SyntaxNode start)
        {
            var places = new List<Place> { new(local, -1, null) };
            var localKeys = new Dictionary<(ILocalSymbol Local, int Binding), int> { [(local, -1)] = 0 };
            var objectKeys = new Dictionary<(IOperation Creation, int Source), int>();
            var assigned = new Dictionary<int, int>();
            var fills = new List<Fill>();
            var feeds = new HashSet<IOperation>();
            var starts = new Dictionary<ILocalSymbol, HashSet<SyntaxNode>>(SymbolEqualityComparer.Default);
            var pending = new Queue<int>([0]);

            int? LocalPlace(ILocalSymbol target, int binding)
            {
                if (localKeys.TryGetValue((target, binding), out var known))
                    return known;
                if (places.Count == MaxPlaces)
                    return null;
                places.Add(new Place(target, binding, null));
                localKeys[(target, binding)] = places.Count - 1;
                pending.Enqueue(places.Count - 1);
                return places.Count - 1;
            }

            while (pending.Count > 0)
            {
                var source = pending.Dequeue();
                var from = places[source];
                foreach (var (reference, write, _) in ReferencesOf(from.Local!))
                {
                    if (write is not null
                        || TargetOf(reference, wrapped: false) is not { } target
                        || !SymbolEqualityComparer.Default.Equals(target.Local.ContainingSymbol, local.ContainingSymbol)
                        || (SymbolEqualityComparer.Default.Equals(target.Local, local) && ReferenceEquals(target.Start, start)))
                    {
                        continue;
                    }

                    var container = target.Container is { Type.IsValueType: false } ? target.Container : null;
                    if ((target.Contained || from.Binding >= 0 || from.ValueContainer) && IsChangedElsewhere(target.Local))
                        continue;
                    if (IsWrittenOutOfOrder(target.Local, ReferencesOf(target.Local)))
                        return null;

                    int filled;
                    if (container is not null)
                    {
                        if (!objectKeys.TryGetValue((container, source), out var created))
                        {
                            if (places.Count == MaxPlaces)
                                return null;
                            places.Add(new Place(null, -1, container));
                            created = objectKeys[(container, source)] = places.Count - 1;
                            fills.Add(new Fill(container.Syntax, created, source, target.Wrapped));
                        }

                        if (LocalPlace(target.Local, created) is not { } bound)
                            return null;
                        assigned[created] = bound;
                        fills.Add(new Fill(target.Start, bound, created, Wrapped: false));
                        filled = bound;
                        places[filled].DirectCopiesOnly = false;
                    }
                    else
                    {
                        if (LocalPlace(target.Local, from.Binding) is not { } copy)
                            return null;
                        filled = copy;
                        var direct = !target.Wrapped && !target.ThroughCall && target.Container is null && KeepsValue(reference);
                        places[filled].DirectCopiesOnly &= direct;
                        places[filled].ValueContainer |= target.Container is not null || (direct && from.ValueContainer);
                        fills.Add(new Fill(target.Start, filled, source, target.Wrapped));
                    }

                    // A self-wrap, `s = new BufferedStream(s)`, does not make `s` a place reached
                    // through a constructor: it still holds the value, inside the wrapper.
                    if (filled != source)
                        places[filled].ViaConstructor |= target.Wrapped || from.ViaConstructor;
                    feeds.Add(reference);
                    if (!starts.TryGetValue(target.Local, out var at))
                        starts[target.Local] = at = [];
                    at.Add(target.Start);
                }
            }

            RequiresOf(places, fills);
            return new LocalMarks(
                EventsOf(local, start, places, fills, assigned, feeds, starts, out var hasHandOff),
                hasHandOff,
                PlaceMapOf(local, places));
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
        // and needs no Clear: the local is written before any read in the same pass. A visible change through a place local, see VisibleChangeAt, clears each
        // object it is bound to, whether or not it still refers to that object on the path, and
        // a tuple local's own place. Every other reference that releases, hands on or wraps the
        // value, see ReleaseOf, is a release that requires the place it reads.
        private List<PathMark> EventsOf(
            ILocalSymbol local,
            SyntaxNode start,
            List<Place> places,
            List<Fill> fills,
            Dictionary<int, int> assigned,
            HashSet<IOperation> feeds,
            Dictionary<ILocalSymbol, HashSet<SyntaxNode>> starts,
            out bool hasHandOff)
        {
            var marks = new List<PathMark>();
            foreach (var fill in fills.Where(f => places[f.Target].Local is null))
            {
                marks.Add(SetOf(fill, places));
                for (var i = 0; i < places.Count; i++)
                {
                    if (places[i].Binding == fill.Target && i != assigned.GetValueOrDefault(fill.Target, -1))
                        marks.Add(new PathMark(fill.Node, PathMarkKind.Clear, Place: i));
                }
            }

            foreach (var group in fills.Where(f => places[f.Target].Local is not null).GroupBy(f => (places[f.Target].Local!, f.Node)))
            {
                var set = group.Select(f => f.Target).ToHashSet();
                foreach (var other in PlacesOfLocal(places, group.Key.Item1))
                {
                    if (!set.Contains(other))
                        marks.Add(new PathMark(group.Key.Node, PathMarkKind.Clear, Place: other));
                }

                marks.AddRange(group.Select(f => SetOf(f, places)));
            }

            hasHandOff = false;
            foreach (var holder in places.Select(p => p.Local).OfType<ILocalSymbol>().Distinct<ILocalSymbol>(SymbolEqualityComparer.Default))
            {
                var own = PlacesOfLocal(places, holder);
                var setAt = starts.GetValueOrDefault(holder) ?? [];
                foreach (var declaration in holder.DeclaringSyntaxReferences.Select(r => r.GetSyntax()))
                {
                    if (declaration is VariableDeclaratorSyntax { Initializer: not null } or SingleVariableDesignationSyntax
                        && !setAt.Contains(declaration) && !ReferenceEquals(declaration, start))
                    {
                        marks.AddRange(own.Select(p => new PathMark(declaration, PathMarkKind.Clear, Place: p)));
                    }
                }

                var releaseStart = SymbolEqualityComparer.Default.Equals(holder, local)
                    ? start
                    : setAt.OrderBy(n => n.SpanStart).FirstOrDefault() ?? start;
                foreach (var (reference, write, _) in ReferencesOf(holder))
                {
                    if (write is not null)
                    {
                        if (!setAt.Contains(write.Syntax) && !ReferenceEquals(write.Syntax, start))
                            marks.AddRange(own.Select(p => new PathMark(write.Syntax, PathMarkKind.Clear, Place: p)));
                        continue;
                    }

                    if (VisibleChangeAt(reference) is { } change)
                    {
                        foreach (var p in own)
                        {
                            if (places[p].Binding >= 0)
                                marks.Add(new PathMark(change, PathMarkKind.Clear, Place: places[p].Binding));
                            if (places[p].ValueContainer)
                                marks.Add(new PathMark(change, PathMarkKind.Clear, Place: p));
                        }
                    }

                    if (feeds.Contains(reference) || ReleaseOf(reference, holder, releaseStart) is not { } release)
                        continue;
                    foreach (var p in own)
                    {
                        marks.Add(new PathMark(reference.Syntax, release.Kind, Requires: places[p].Requires));
                        hasHandOff |= release.HandOff || places[p].ViaConstructor;
                    }
                }
            }

            return marks;
        }

        private static PathMark SetOf(Fill fill, List<Place> places)
            => new(fill.Node, PathMarkKind.Set, Place: fill.Target, From: places[fill.Source].Requires, Wrapped: fill.Wrapped);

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

        // What a null test can read: the origin local, and each local whose every fill is a
        // direct copy, see KeepsValue, so that it is null exactly when it does not hold the
        // value. A local that got the value through a call or a user-defined conversion may
        // hold null or another object at a null test. Every local place reaches the value with
        // what it requires.
        private static PlaceMap PlaceMapOf(ILocalSymbol local, List<Place> places)
        {
            var localPlaces = new Dictionary<ILocalSymbol, ulong>(SymbolEqualityComparer.Default);
            var mixed = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
            var reaches = new List<ulong>();
            for (var i = 0; i < places.Count; i++)
            {
                if (places[i].Local is not { } holder)
                    continue;
                reaches.Add(places[i].Requires);
                if (!places[i].DirectCopiesOnly && !SymbolEqualityComparer.Default.Equals(holder, local))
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
        // null or another object.
        private static bool KeepsValue(IOperation reference)
        {
            for (var node = reference.Parent; node is IConversionOperation conversion; node = conversion.Parent)
            {
                if (conversion.OperatorMethod is not null || !(conversion.Conversion.IsIdentity || conversion.Conversion.IsReference))
                    return false;
            }

            return true;
        }
    }
}
