using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace RoslynCodeLens.Symbols;

/// <summary>
/// Shared grouping of resolver matches into logical targets: all overloads of one method form a single
/// group (same containing type and name); every other symbol is its own group. Types are compared as the
/// resolver's <see cref="SymbolResolver.TypeComparer"/> does, so the instances of one type across
/// compilations (multi-targeting, referencing projects) form one group, while same-named types declared in
/// different projects or assemblies stay apart. Groups that share a source declaration (a file linked into
/// several projects) are merged, because they are one declaration, unless two of them are distinct targets of
/// one compilation. Used by rename_symbol, change_signature and get_method_source so their ambiguity
/// semantics stay identical.
/// </summary>
internal static class LogicalMemberGroups
{
    private const string OriginHint = "Candidates marked with their origin cannot be selected by the listed name.";
    private const string QualifyHint = "Use a more qualified name.";

    public static List<IReadOnlyList<ISymbol>> GroupLogicalTargets(IReadOnlyList<ISymbol> symbols, SymbolResolver resolver)
    {
        var groups = symbols
            .GroupBy(s => s, new LogicalTargetComparer(resolver))
            .Select(g => (IReadOnlyList<ISymbol>)g.ToList())
            .ToList();
        return MergeSharedDeclarations(groups, resolver);
    }

    /// <summary>
    /// One symbol per overload of each logical target of <paramref name="symbols"/>: the instances of one method in
    /// several compilations or target frameworks count once, its overloads and same-named methods of another assembly
    /// each on their own. The declaration id has the return type of every conversion operator; the documentation comment
    /// id lacks it for one that implements an interface member explicitly.
    /// </summary>
    public static IReadOnlyList<ISymbol> DistinctOverloads(IReadOnlyList<ISymbol> symbols, SymbolResolver resolver)
        => GroupLogicalTargets(symbols, resolver)
            .SelectMany(group => group.DistinctBy(DocumentationCommentId.CreateDeclarationId, StringComparer.Ordinal))
            .ToList();

    /// <summary>
    /// One symbol per source declaration of <paramref name="symbols"/>: a declaration in a file linked into several
    /// projects appears once per compilation. Symbols without a source declaration are all kept, and so are distinct
    /// symbols of one compilation, e.g. overloads whose linked parts compile into one method in another project.
    /// </summary>
    /// <param name="symbols">A logical target as returned by <see cref="GroupLogicalTargets"/>, or the constructors
    /// of its types.</param>
    /// <param name="resolver">The resolver that tells project documents from generated ones, which only the
    /// compilations of one assembly share.</param>
    /// <returns>The first symbol of each declaration, in the order of <paramref name="symbols"/>.</returns>
    public static IReadOnlyList<ISymbol> DistinctDeclarations(IReadOnlyList<ISymbol> symbols, SymbolResolver resolver)
    {
        // Any shared key makes it the same declaration: a partial type can have one part in a linked file and further
        // parts per project, so its compilations need not share a part directly. A key shared through another compilation
        // never joins two symbols of one compilation, though, so a component keeps every symbol of its largest compilation.
        // Each compilation has its own assembly symbol, even when the compilations of a multi-targeted project share a name.
        return ConnectedComponents(symbols.Select(s => DeclarationKeys(s, resolver)).ToList())
            .SelectMany(component => component.Select(i => symbols[i])
                .GroupBy(s => s.ContainingAssembly, SymbolEqualityComparer.Default)
                .MaxBy(compilation => compilation.Count())!)
            .ToList();
    }

    /// <summary>
    /// <paramref name="symbol"/> followed by the instances of its declaration in the other compilations, whatever name each
    /// compiles to: <c>#if</c> can compile a file linked into several projects into a different namespace per project, so a
    /// qualified name finds only some of the instances. Each instance brings its copies in the other target frameworks of
    /// its project, which are the same symbol even where each framework compiles its own declaration of it. A symbol
    /// without a source declaration yields just itself and those copies.
    /// </summary>
    /// <param name="symbol">A type or member.</param>
    /// <param name="resolver">The resolver whose types and members are searched.</param>
    /// <returns>The symbols that share a declaration with <paramref name="symbol"/>, directly or through each other, and
    /// their target-framework copies, starting with <paramref name="symbol"/>.</returns>
    public static IReadOnlyList<ISymbol> LinkedInstances(ISymbol symbol, SymbolResolver resolver)
    {
        var result = new List<ISymbol>();
        var keys = new HashSet<DeclarationKey>();
        Add(symbol);
        if (keys.Count == 0)
            return result;

        var pending = SameNameCandidates(symbol, resolver)
            .Where(s => !result.Contains(s, SymbolEqualityComparer.Default))
            .Select(s => (Symbol: s, Keys: DeclarationKeys(s, resolver).ToList()))
            .ToList();

        // As in DistinctDeclarations, partial parts can connect two instances only through a third one.
        bool added;
        do
        {
            added = false;
            for (var i = 0; i < pending.Count; i++)
            {
                if (!pending[i].Keys.Exists(keys.Contains))
                    continue;

                if (!result.Contains(pending[i].Symbol, SymbolEqualityComparer.Default))
                    Add(pending[i].Symbol);
                pending.RemoveAt(i--);
                added = true;
            }
        }
        while (added);

        return result;

        void Add(ISymbol instance)
        {
            foreach (var s in resolver.GetTargetFrameworkCopies(instance).Prepend(instance))
            {
                if (result.Contains(s, SymbolEqualityComparer.Default))
                    continue;

                result.Add(s);
                keys.UnionWith(DeclarationKeys(s, resolver));
            }
        }
    }

    // A linked declaration has the same simple name in every compilation; only its containing namespace can differ.
    // The indexes hold one instance per assembly name, and only another target framework's copy of it may share the
    // declaration, so each candidate is checked with its copies.
    private static IEnumerable<ISymbol> SameNameCandidates(ISymbol symbol, SymbolResolver resolver)
    {
        var sameName = symbol is INamedTypeSymbol
            ? resolver.TypesBySimpleName.GetValueOrDefault(symbol.Name)?.Cast<ISymbol>()
            : resolver.MembersBySimpleName.GetValueOrDefault(symbol.Name);
        return (sameName ?? [])
            .SelectMany(s => resolver.GetTargetFrameworkCopies(s).Prepend(s))
            .Where(s => s.Kind == symbol.Kind && string.Equals(s.Name, symbol.Name, StringComparison.Ordinal));
    }

    /// <summary>
    /// True when every symbol of the groups has the same full name, i.e. the groups differ only in the project or
    /// assembly that declares them.
    /// </summary>
    public static bool ShareOneFullName(IReadOnlyList<IReadOnlyList<ISymbol>> groups)
        => groups.SelectMany(g => g).Select(FullName).Distinct(StringComparer.Ordinal).Count() == 1;

    /// <summary>
    /// The display strings of distinct declarations, e.g. the overloads a request matched. A display string that several
    /// declarations share is followed by the origin of each, which tells them apart.
    /// </summary>
    /// <param name="declarations">Distinct declarations, as returned by <see cref="DistinctDeclarations"/>.</param>
    /// <param name="resolver">The resolver that names the declaring projects.</param>
    /// <param name="nameOf">The name a tool reads back for a declaration. Defaults to its display string.</param>
    /// <param name="alwaysWithOrigin">Whether a declaration with a name of its own is followed by its origin too.</param>
    /// <returns>One entry per declaration, in ordinal order.</returns>
    public static IReadOnlyList<string> DescribeDeclarations(
        IReadOnlyList<ISymbol> declarations, SymbolResolver resolver, Func<ISymbol, string>? nameOf = null,
        bool alwaysWithOrigin = false)
    {
        nameOf ??= declaration => declaration.ToDisplayString();
        return declarations
            .GroupBy(nameOf, StringComparer.Ordinal)
            .SelectMany(same => alwaysWithOrigin || same.Skip(1).Any()
                ? same.Select(d => $"{same.Key} ({Origin([d], resolver)})")
                : [same.Key])
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Lists, per group, a request that selects that group alone, or the symbol's display name and origin if no request does.
    /// The full names of a group are tried first; an explicit interface implementation is then also tried under its member
    /// name (<c>Type.Dispose</c>), because its full name names the interface (<c>Type.System.IDisposable.Dispose</c>).
    /// </summary>
    /// <param name="groups">The logical targets a request matched, as returned by <see cref="GroupLogicalTargets"/>.</param>
    /// <param name="resolver">The resolver the requests are checked against.</param>
    /// <param name="requestForm">Turns a name of a group into the request a tool reads as that group, e.g. the
    /// <c>Type.Type</c> form of a constructor request. Defaults to the name itself.</param>
    /// <param name="lookup">Resolves a request the way the tool does. Defaults to <see cref="SymbolResolver.FindSymbols"/>.</param>
    /// <returns>One candidate per group, in group order, and a hint on how to use them.</returns>
    public static LogicalAmbiguity DescribeAmbiguity(IReadOnlyList<IReadOnlyList<ISymbol>> groups, SymbolResolver resolver,
        Func<string, string>? requestForm = null, Func<string, IReadOnlyList<ISymbol>>? lookup = null)
    {
        requestForm ??= name => name;
        lookup ??= resolver.FindSymbols;
        var candidates = new List<string>(groups.Count);
        var selectable = 0;
        foreach (var group in groups)
        {
            var names = group.Select(FullName).Concat(group.Select(ExplicitImplementationName).OfType<string>());
            var name = names.Distinct(StringComparer.Ordinal).Select(requestForm).FirstOrDefault(candidate =>
            {
                // A qualified retry can see a type that shadowed none of the original short-name matches.
                // A linked group may have several names; the retry need only select its instances under this name.
                var matches = lookup(candidate);
                return matches.Count > 0 && matches.All(s => group.Contains(s, SymbolEqualityComparer.Default))
                    && GroupLogicalTargets(matches, resolver).Count == 1;
            });
            if (name is null)
                candidates.Add($"{group[0].ToDisplayString()} ({Origin(group, resolver)})");
            else
            {
                candidates.Add(name);
                selectable++;
            }
        }

        var hint = selectable == candidates.Count ? QualifyHint : selectable == 0 ? OriginHint : $"{QualifyHint} {OriginHint}";
        return new LogicalAmbiguity(candidates, hint);
    }

    // A file linked into several projects is compiled into each of their assemblies, so the type comparer sees one
    // type per assembly. Groups that share a declaration are one target; the first group of a merge keeps its place.
    // Groups with symbols of one compilation are distinct targets there, so a link through another compilation does not
    // merge them: such a component keeps each of its groups in place.
    private static List<IReadOnlyList<ISymbol>> MergeSharedDeclarations(List<IReadOnlyList<ISymbol>> groups, SymbolResolver resolver)
    {
        var merged = new List<(int Index, IReadOnlyList<ISymbol> Group)>();
        foreach (var component in ConnectedComponents(groups.Select(g => g.SelectMany(s => DeclarationKeys(s, resolver))).ToList()))
        {
            if (ShareACompilation(component.Select(i => groups[i]), resolver))
                merged.AddRange(component.Select(i => (i, groups[i])));
            else
                merged.Add((component[0], component.SelectMany(i => groups[i]).ToList()));
        }

        return merged.OrderBy(m => m.Index).Select(m => m.Group).ToList();
    }

    // Each compilation has its own assembly symbol, even when the compilations of a multi-targeted project share a name.
    // The resolver represents a type by one instance per assembly name, found in the first of those compilations, so the
    // symbols' own assemblies would miss that two groups meet in another target framework: membership spans them all.
    private static bool ShareACompilation(IEnumerable<IReadOnlyList<ISymbol>> groups, SymbolResolver resolver)
        => groups
            .SelectMany(g => g.SelectMany(resolver.GetCompilationAssemblies).Distinct(SymbolEqualityComparer.Default))
            .GroupBy(a => a, SymbolEqualityComparer.Default)
            .Any(compilation => compilation.Skip(1).Any());

    // The items connected by shared keys, directly or through further items. Components are ordered by their first item,
    // and each lists its item indexes in ascending order; an item without keys is a component of its own.
    private static List<List<int>> ConnectedComponents(IReadOnlyList<IEnumerable<DeclarationKey>> keysPerItem)
    {
        var root = Enumerable.Range(0, keysPerItem.Count).ToArray();
        var owner = new Dictionary<DeclarationKey, int>();
        for (var i = 0; i < keysPerItem.Count; i++)
        {
            foreach (var key in keysPerItem[i])
            {
                if (!owner.TryAdd(key, i))
                    Union(owner[key], i);
            }
        }

        return Enumerable.Range(0, keysPerItem.Count)
            .GroupBy(Find)
            .Select(component => component.ToList())
            .ToList();

        int Find(int i)
        {
            while (root[i] != i)
                i = root[i] = root[root[i]];
            return i;
        }

        void Union(int a, int b)
        {
            var (ra, rb) = (Find(a), Find(b));
            if (ra != rb)
                root[Math.Max(ra, rb)] = Math.Min(ra, rb);
        }
    }

    // Documents without a file path (in-memory workspaces) cannot be told apart, so they never count as shared. A
    // generated document is shared only within its assembly: the compilations of a multi-targeted project generate the
    // same document, but two projects can generate the same path and span without sharing anything. A declared symbol
    // owns its location; synthesized members share theirs (both Equals overloads of a record point at the record's
    // name), so they also carry their documentation ID, whose types are namespace-qualified (a record named Object) and
    // which is the same in every compilation of a declaration. Display strings would not do: IntPtr is nint on runtimes
    // with a numeric IntPtr. A partial method, property or event is listed as its definition part, whose locations leave
    // out the implementation part's, so those are added: a definition per project with a linked implementation is one
    // target.
    private static IEnumerable<DeclarationKey> DeclarationKeys(ISymbol symbol, SymbolResolver resolver)
    {
        var synthesized = symbol.IsImplicitlyDeclared
            ? DocumentationCommentId.CreateDeclarationId(symbol) ?? symbol.MetadataName
            : "";
        var implementation = symbol switch
        {
            IMethodSymbol method => method.PartialImplementationPart,
            IPropertySymbol property => (ISymbol?)property.PartialImplementationPart,
            IEventSymbol @event => @event.PartialImplementationPart,
            _ => null,
        };
        return symbol.Locations.Concat(implementation?.Locations ?? [])
            .Where(l => l.IsInSource && !string.IsNullOrEmpty(l.SourceTree?.FilePath))
            .Select(l => new DeclarationKey(
                l.SourceTree!.FilePath,
                l.SourceSpan,
                synthesized,
                resolver.IsProjectDocument(symbol, l.SourceTree.FilePath) ? "" : symbol.ContainingAssembly?.Name ?? ""));
    }

    // The name a caller can type: containing type + name for methods (shared by all overloads), the
    // display string otherwise. Neither contains the project or assembly.
    private static string FullName(ISymbol symbol) => symbol is IMethodSymbol { ContainingType: { } type } method
        ? $"{type.ToDisplayString()}.{method.Name}"
        : symbol.ToDisplayString();

    // Containing type + the member name without its interface, for an explicit interface implementation; null otherwise. A
    // tool that resolves "Type.Dispose" to "Type.System.IDisposable.Dispose" accepts it, which DescribeAmbiguity verifies.
    private static string? ExplicitImplementationName(ISymbol symbol)
    {
        var isExplicit = symbol switch
        {
            IMethodSymbol method => method.ExplicitInterfaceImplementations.Length > 0,
            IPropertySymbol property => property.ExplicitInterfaceImplementations.Length > 0,
            IEventSymbol @event => @event.ExplicitInterfaceImplementations.Length > 0,
            _ => false,
        };
        return isExplicit && symbol.ContainingType is { } type
            ? $"{type.ToDisplayString()}.{symbol.Name[(symbol.Name.LastIndexOf('.') + 1)..]}"
            : null;
    }

    // The projects whose compilations declare the group, in group order. A file path cannot tell them: a linked file
    // belongs to several projects, and generators can give their documents the same path in every project. One project can
    // have several file-local types of a name, so those get their file as well.
    private static string Origin(IReadOnlyList<ISymbol> group, SymbolResolver resolver)
    {
        var projects = group
            .Select(resolver.GetDeclaringProjectName)
            .Where(name => name.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var origin = projects.Count switch
        {
            0 => $"assembly {group[0].ContainingAssembly?.Name}",
            1 => $"project {projects[0]}",
            _ => $"projects {string.Join(", ", projects)}",
        };
        var type = group[0] as INamedTypeSymbol ?? group[0].ContainingType;
        return type is not null && FileLocalTypeMap.IsInFileLocalType(type) && resolver.GetFileAndLine(group[0]).File is { Length: > 0 } file
            ? $"{origin}, file {file}"
            : origin;
    }

    // GeneratedIn is the assembly of a generated document and empty for a project document, which a link can share. Paths
    // compare as the file system does: on Windows, links that differ only in casing name one file. Generated paths need no
    // exception, because a generator's hint names are unique regardless of casing.
    private readonly record struct DeclarationKey(string FilePath, TextSpan Span, string SynthesizedSignature, string GeneratedIn)
    {
        public bool Equals(DeclarationKey other)
            => SolutionLoader.PathComparer.Equals(FilePath, other.FilePath)
                && Span == other.Span
                && SynthesizedSignature == other.SynthesizedSignature
                && GeneratedIn == other.GeneratedIn;

        public override int GetHashCode()
            => HashCode.Combine(SolutionLoader.PathComparer.GetHashCode(FilePath), Span, SynthesizedSignature, GeneratedIn);
    }

    /// <summary>
    /// <see cref="LinkedInstances"/> for many symbols of one resolver. It finds the same instances, as a set, whenever the
    /// copies of a symbol in the other target frameworks are transitive; the order is not defined. They are not transitive
    /// for two overloads whose parameter types share a full name but come from different assemblies, which only extern
    /// aliases allow and <see cref="SymbolSignatureComparer"/> lists as a known limitation. Then which instances a result holds
    /// depends on the order in which they are reached, here and in <see cref="LinkedInstances"/>, whose order is that of
    /// the documents. <see cref="LinkedInstances"/> rebuilds the candidates of a symbol's name on every call, so asking it
    /// for each of a thousand declarations with one name costs a million key constructions. This index builds the
    /// candidates of a name once, groups them by declaration key, and walks from a symbol along the keys it shares, so a
    /// lookup costs the instances that share a key with the symbol, not every candidate of its name. Instances are not
    /// rediscovered when the solution changes: use one index per resolver. The caches are not thread-safe.
    /// </summary>
    internal sealed class LinkedInstanceIndex(SymbolResolver resolver)
    {
        private readonly Dictionary<(bool IsType, SymbolKind Kind, string Name), Dictionary<DeclarationKey, List<ISymbol>>> _candidatesByKey = [];
        private readonly Dictionary<ISymbol, DeclarationKey[]> _keys = new(SymbolEqualityComparer.Default);
        private readonly Dictionary<ISymbol, IReadOnlyList<ISymbol>> _copies = new(SymbolEqualityComparer.Default);

        /// <summary>
        /// <paramref name="symbol"/>, the instances that share a declaration with it directly or through each other, and the
        /// copies of each in the other target frameworks, as <see cref="LinkedInstances"/> returns them when copies are
        /// transitive.
        /// </summary>
        /// <param name="symbol">A type or member.</param>
        /// <returns>The symbols of one declaration, starting with <paramref name="symbol"/>.</returns>
        public IReadOnlyList<ISymbol> Instances(ISymbol symbol)
        {
            var result = new List<ISymbol>();
            var seen = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            var expanded = new HashSet<DeclarationKey>();
            var candidatesByKey = CandidatesByKey(symbol);
            Add(symbol);

            // The list grows while it is walked: each instance that shares a key with an earlier one is added with its copies.
            // The instances of one declaration share its keys, so each key's candidates are added once.
            for (var i = 0; i < result.Count; i++)
            {
                foreach (var key in KeysOf(result[i]))
                {
                    if (!expanded.Add(key) || !candidatesByKey.TryGetValue(key, out var sharing))
                        continue;

                    foreach (var candidate in sharing)
                        Add(candidate);
                }
            }

            return result;

            void Add(ISymbol instance)
            {
                // Copies are not transitive: a copy that matches an unrelated overload in its own framework would bring that
                // overload in when it is expanded again. LinkedInstances expands only the candidates it adds, so an instance
                // that is already present is not expanded. Which instance reaches a copy first can still decide the result.
                if (seen.Contains(instance))
                    return;

                foreach (var s in CopiesOf(instance).Prepend(instance))
                {
                    if (seen.Add(s))
                        result.Add(s);
                }
            }
        }

        /// <summary>
        /// Whether the two are declared at the same place, by the position of the name: the declaration itself starts
        /// elsewhere in each target framework when its modifiers are under <c>#if</c>.
        /// </summary>
        public bool ShareADeclaration(ISymbol x, ISymbol y) => KeysOf(x).Intersect(KeysOf(y)).Any();

        private Dictionary<DeclarationKey, List<ISymbol>> CandidatesByKey(ISymbol symbol)
        {
            var bucket = (symbol is INamedTypeSymbol, symbol.Kind, symbol.Name);
            if (_candidatesByKey.TryGetValue(bucket, out var byKey))
                return byKey;

            byKey = [];
            foreach (var candidate in SameNameCandidates(symbol, resolver))
            {
                foreach (var key in KeysOf(candidate).Distinct())
                {
                    if (!byKey.TryGetValue(key, out var list))
                        byKey[key] = list = [];
                    list.Add(candidate);
                }
            }

            return _candidatesByKey[bucket] = byKey;
        }

        private DeclarationKey[] KeysOf(ISymbol symbol)
        {
            if (!_keys.TryGetValue(symbol, out var keys))
                _keys[symbol] = keys = DeclarationKeys(symbol, resolver).ToArray();
            return keys;
        }

        private IReadOnlyList<ISymbol> CopiesOf(ISymbol symbol)
        {
            if (!_copies.TryGetValue(symbol, out var copies))
                _copies[symbol] = copies = resolver.GetTargetFrameworkCopies(symbol);
            return copies;
        }
    }

    private sealed class LogicalTargetComparer(SymbolResolver resolver) : IEqualityComparer<ISymbol>
    {
        public bool Equals(ISymbol? x, ISymbol? y)
        {
            if (ReferenceEquals(x, y)) return true;
            if (x is null || y is null) return false;
            if (x is IMethodSymbol { ContainingType: { } xType } xMethod && y is IMethodSymbol { ContainingType: { } yType } yMethod)
            {
                return string.Equals(xMethod.Name, yMethod.Name, StringComparison.Ordinal)
                    && resolver.TypeComparer.Equals(xType, yType);
            }
            if (x is IMethodSymbol || y is IMethodSymbol) return false;
            return resolver.SymbolComparer.Equals(x, y);
        }

        public int GetHashCode(ISymbol obj) => obj is IMethodSymbol { ContainingType: { } type } method
            ? HashCode.Combine(StringComparer.Ordinal.GetHashCode(method.Name), resolver.TypeComparer.GetHashCode(type))
            : resolver.SymbolComparer.GetHashCode(obj);
    }
}