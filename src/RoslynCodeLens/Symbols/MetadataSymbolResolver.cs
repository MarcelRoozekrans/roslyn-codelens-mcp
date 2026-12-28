using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Symbols;

public sealed class MetadataSymbolResolver
{
    private readonly SymbolResolver _source;
    // In the order of the index, so that which of several versions a name means does not change with every load.
    private readonly List<Compilation> _compilations;

    public MetadataSymbolResolver(LoadedSolution loaded, SymbolResolver source)
    {
        _source = source;
        _compilations = SymbolResolver.CompilationsInStableOrder(loaded);
    }

    /// <summary>
    /// The symbol <paramref name="name"/> names: from source first, else from metadata. A symbol that
    /// <paramref name="accept"/> rejects is skipped, so a later member of the same name, such as an overload of
    /// another arity in the base chain, can still match.
    /// </summary>
    /// <param name="name">The name, which can carry a signature.</param>
    /// <param name="accept">The symbols to consider. Defaults to all.</param>
    /// <param name="firstOfAmbiguous">Whether overloads that differ only in ref kinds the name leaves out give the first of
    /// them, for a caller that still chooses the type. By default they are an error.</param>
    public ResolvedSymbol? Resolve(string name, Func<ISymbol, bool>? accept = null, bool firstOfAmbiguous = false)
    {
        accept ??= static _ => true;
        // 1. Source first — matches how the compilation binds. The source resolver's
        //    indexes are built from Compilation.GlobalNamespace, which is a merged view
        //    including referenced metadata, so a hit here may still be a metadata symbol;
        //    ToOrigin inspects Locations to classify accurately.
        var sourceMatches = (firstOfAmbiguous ? _source.FindSymbols(name, out _) : _source.FindSymbols(name)).Where(accept).ToList();
        foreach (var match in sourceMatches)
        {
            if (match.Locations.Any(l => l.IsInSource))
                return new ResolvedSymbol(match, SourceOrigin);
        }

        if (sourceMatches.Count > 0)
        {
            var first = sourceMatches[0];
            return new ResolvedSymbol(first, ToOrigin(first));
        }

        // 2. Metadata fallback via Compilation.GetTypeByMetadataName (handles names the
        //    source index does not reach, e.g. when SymbolResolver's display-string key
        //    differs from the metadata name).
        // A parameter list or documentation id selects the overload (SignatureQuery); the lookup uses the bare name.
        var query = SignatureQuery.Parse(name);
        var lookupName = query.MetadataName;
        foreach (var compilation in _compilations)
        {
            var type = compilation.GetTypeByMetadataName(lookupName);
            if (type != null && type.Locations.All(l => !l.IsInSource) && query.Matches(type) && accept(type))
                return new ResolvedSymbol(type, ToOrigin(type));

            if (SplitMember(lookupName) is not var (typeName, memberName))
                continue;

            var container = compilation.GetTypeByMetadataName(typeName);
            if (container == null || container.Locations.Any(l => l.IsInSource))
                continue;

            var member = FindMemberIncludingInherited(
                container, memberName, members => firstOfAmbiguous ? query.Select(members, out _) : query.Select(members), accept);
            if (member != null)
                return new ResolvedSymbol(member, ToOrigin(member));
        }

        return null;
    }

    /// <summary>"Ns.Type.Member" and "Ns.Type..ctor" as the type and the member; null for a name without a type.</summary>
    private static (string TypeName, string MemberName)? SplitMember(string name)
    {
        var lastDot = name.LastIndexOf('.');
        if (lastDot <= 0)
            return null;

        var typeName = name[..lastDot];
        var memberName = name[(lastDot + 1)..];
        return typeName.EndsWith('.') && memberName is "ctor"
            ? (typeName[..^1], WellKnownMemberNames.InstanceConstructorName)
            : (typeName, memberName);
    }

    /// <summary>
    /// The member "Type.Member" names in each assembly, and each build of one, that declares the type. As
    /// <see cref="Resolve"/>, it gives one overload of each, and one that the type inherits if it declares none. Where the
    /// name fits overloads it cannot choose between, that is the first of them: the caller can still leave out the type.
    /// </summary>
    /// <param name="name">The name, which can carry a signature.</param>
    /// <param name="accept">The members to consider.</param>
    /// <param name="inScope">The types to look in.</param>
    /// <param name="declaredIn">The assemblies whose members to consider. A type's member that is declared in another
    /// assembly is passed over for one it inherits, unless it hides or overrides that one. Null for the first member that
    /// fits, even if a member that does not fit hides it.</param>
    internal IReadOnlyList<RequestedMember> ResolveInEachAssembly(
        string name, Func<ISymbol, bool> accept, Func<INamedTypeSymbol, bool> inScope, Func<IAssemblySymbol, bool>? declaredIn = null)
    {
        var query = SignatureQuery.Parse(name);
        if (SplitMember(query.Name) is not var (typeName, memberName) || SplitMember(query.MetadataName) is not var (metadataName, _))
            return [];

        // The index does not hold a type under its metadata name, such as List`1 or Outer+Inner. Each assembly is asked for
        // that itself, because a compilation answers with none when two of its references declare the type.
        return _source.FindNamedTypes(query, typeName).SelectMany(type => InstancesIn(type, inScope))
            .Concat(ReferencedAssemblies().Select(assembly => assembly.GetTypeByMetadataName(metadataName)).OfType<INamedTypeSymbol>())
            .Where(inScope)
            .Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default)
            .Select(type => (Type: type, Member: FindMemberIncludingInherited(
                type, memberName, members => query.Select(members, out _),
                member => accept(member)
                    && (declaredIn == null || (declaredIn(member.ContainingAssembly) && !IsHidden(member, type))))))
            .Where(found => found.Member != null)
            .Select(found => new RequestedMember(found.Type, found.Member!))
            .ToList();
    }

    /// <summary>
    /// The instances of <paramref name="type"/> that are in scope, compiled ones first. Those include the compiled
    /// copies of a loaded project, which the index leaves out because the project's own declarations are current.
    /// </summary>
    internal IEnumerable<INamedTypeSymbol> InstancesIn(INamedTypeSymbol type, Func<INamedTypeSymbol, bool> inScope)
    {
        var metadataName = SymbolResolver.FullMetadataName(type);
        return InstancesInAllBuilds(type)
            .Concat(ReferencedAssemblies()
                .Select(assembly => assembly.GetTypeByMetadataName(metadataName)).OfType<INamedTypeSymbol>())
            .Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default)
            .Where(inScope)
            .OrderBy(instance => instance.Locations.Any(l => l.IsInSource));
    }

    /// <summary>
    /// <paramref name="type"/> and its instances in other assemblies, target frameworks and referenced builds.
    /// </summary>
    internal IEnumerable<INamedTypeSymbol> InstancesInAllBuilds(INamedTypeSymbol type)
        => _source.GetAllInstances(type).Concat(_source.GetOtherBuilds(type));

    /// <summary>
    /// Every member "Type.Member" names, whether the type declares or inherits it, in each instance of the type.
    /// <see cref="Resolve"/> gives one symbol, so one overload. A member that is inherited from a constructed type is the
    /// member of that construction.
    /// </summary>
    internal IReadOnlyList<RequestedMember> FindMembers(string name)
    {
        var query = SignatureQuery.Parse(name);
        var lastDot = query.Name.LastIndexOf('.');
        if (lastDot <= 0)
            return [];

        var memberName = query.Name[(lastDot + 1)..];
        var types = _source.FindNamedTypes(query, query.Name[..lastDot]);
        // A documentation id has lost its arity in Name, so another type can have been found, as ValueTuple for ValueTuple`2.
        if (types.Count == 0 || query.IsDocumentationId)
            types = types.Union(FindTypesByMetadataName(query.MetadataName), _source.TypeComparer).ToList();

        return types
            .SelectMany(InstancesInAllBuilds)
            // A documentation id names the declaring type, and spells the member in its own way: Item for an indexer,
            // Demo#IWorker#Run for an explicit implementation.
            .SelectMany(t => query
                .Select(
                    query.IsDocumentationId ? t.GetMembers().Where(m => m is not INamedTypeSymbol) : MembersIn(t, memberName),
                    ofOneType: true)
                .Select(m => new RequestedMember(t, m)))
            .ToList();
    }

    // The type part of "Type.Member" as metadata spells it, such as List`1, which the source index does not hold.
    // A compilation can reference another version of the type than the index holds, whose instances the callers ask for.
    private IEnumerable<INamedTypeSymbol> FindTypesByMetadataName(string name)
    {
        var typeName = name[..name.LastIndexOf('.')];
        return _compilations.Select(c => c.GetTypeByMetadataName(typeName)).OfType<INamedTypeSymbol>()
            .Select(_source.GetIndexed);
    }

    /// <summary>
    /// The members of that name which <paramref name="type"/> declares or inherits, as constructed for it. A member that a
    /// nearer type overrides or hides is left out, and so is one that is private to a base type.
    /// </summary>
    private static List<ISymbol> MembersIn(INamedTypeSymbol type, string name)
    {
        var found = VisibleMembersOfEachLevel(type, name).ToList();
        return found.Where(m => m is not INamedTypeSymbol && !found.Exists(other => Hides(other, m))).ToList();
    }

    /// <summary>Whether a type nearer to <paramref name="type"/> overrides or hides its member <paramref name="member"/>.</summary>
    private static bool IsHidden(ISymbol member, INamedTypeSymbol type)
        => VisibleMembersOfEachLevel(type, member.Name).Any(other => Hides(other, member));

    // Including the hidden ones and nested types, which hide members too, but not those that are private to a base type.
    private static IEnumerable<ISymbol> VisibleMembersOfEachLevel(INamedTypeSymbol type, string name)
        => (type.TypeKind == TypeKind.Interface ? type.AllInterfaces.Prepend(type) : BaseTypesAndSelf(type))
            .SelectMany(level => level.GetMembers(name)
                .Where(m => m.DeclaredAccessibility != Accessibility.Private || ReferenceEquals(level, type)));

    private static IEnumerable<INamedTypeSymbol> BaseTypesAndSelf(INamedTypeSymbol type)
    {
        for (var current = type; current is not null; current = current.BaseType)
            yield return current;
    }

    /// <summary>Whether a member of the same name overrides or hides <paramref name="inherited"/>.</summary>
    private static bool Hides(ISymbol member, ISymbol inherited)
    {
        var derives = member.ContainingType.AllInterfaces.Contains(inherited.ContainingType, SymbolEqualityComparer.Default)
            || BaseTypesAndSelf(member.ContainingType).Skip(1).Contains(inherited.ContainingType, SymbolEqualityComparer.Default);
        if (!derives)
            return false;

        // Also when the override spells a type in another way, such as dynamic for object.
        if (MemberImplementations.OverriddenMembers(member).Contains(inherited, SymbolEqualityComparer.Default))
            return true;

        // Methods and indexers hide by signature; every other member hides by name, a nested type by name and arity.
        return (member, inherited) switch
        {
            (INamedTypeSymbol nested, _) => nested.Arity == ((inherited as IMethodSymbol)?.Arity ?? 0),
            (IMethodSymbol method, IMethodSymbol other) => method.Arity == other.Arity
                && HaveSameTypes(method.Parameters, WithTypeParametersOf(other, method).Parameters),
            (IPropertySymbol { IsIndexer: true } indexer, IPropertySymbol { IsIndexer: true } other)
                => HaveSameTypes(indexer.Parameters, other.Parameters),
            _ => true,
        };
    }

    // Each declaration has its own type parameters, so M<T>(T[]) and M<U>(U[]) compare equal only with the same ones.
    private static IMethodSymbol WithTypeParametersOf(IMethodSymbol method, IMethodSymbol other)
        => method.Arity == 0 ? method : method.Construct([.. other.TypeParameters]);

    // One type cannot have overloads that differ in ref, out and in alone, but a method hides an inherited one of the same
    // ref kind only.
    private static bool HaveSameTypes(ImmutableArray<IParameterSymbol> parameters, ImmutableArray<IParameterSymbol> others)
        => parameters.Length == others.Length
            && parameters.Zip(others).All(p => HidingRefKind(p.First) == HidingRefKind(p.Second)
                && SymbolEqualityComparer.Default.Equals(p.First.Type, p.Second.Type));

    // The compiler takes in and ref readonly as one here.
    private static RefKind HidingRefKind(IParameterSymbol parameter)
        => parameter.RefKind == RefKind.RefReadOnlyParameter ? RefKind.In : parameter.RefKind;

    /// <summary>
    /// The first member of that name of <paramref name="container"/> or the types it inherits from that
    /// <paramref name="select"/> selects by signature and <paramref name="accept"/> takes.
    /// </summary>
    private static ISymbol? FindMemberIncludingInherited(
        INamedTypeSymbol container, string memberName, Func<IEnumerable<ISymbol>, IReadOnlyList<ISymbol>> select, Func<ISymbol, bool> accept)
    {
        var direct = select(container.GetMembers(memberName)).FirstOrDefault(accept);
        if (direct != null)
            return direct;

        // Constructors are not inherited.
        if (string.Equals(memberName, WellKnownMemberNames.InstanceConstructorName, StringComparison.Ordinal))
            return null;

        // For interfaces, search AllInterfaces for the member. For classes/structs,
        // walk the base chain. Matches how the compiler resolves member-access on
        // the static type.
        if (container.TypeKind == TypeKind.Interface)
        {
            foreach (var iface in container.AllInterfaces)
            {
                var member = select(iface.GetMembers(memberName)).FirstOrDefault(accept);
                if (member != null)
                    return member;
            }
        }
        else
        {
            var current = container.BaseType;
            while (current != null)
            {
                var member = select(current.GetMembers(memberName)).FirstOrDefault(accept);
                if (member != null)
                    return member;
                current = current.BaseType;
            }
        }

        return null;
    }

    /// <summary>The referenced assemblies, one per identity.</summary>
    public IEnumerable<IAssemblySymbol> EnumerateMetadataAssemblies()
        => ReferencedAssemblies().DistinctBy(assembly => assembly.Identity.GetDisplayName(), StringComparer.Ordinal);

    // Each build of an assembly and, where projects bind its references differently, each project's symbol for it.
    private IEnumerable<IAssemblySymbol> ReferencedAssemblies()
        => _compilations.SelectMany(compilation => compilation.SourceModule.ReferencedAssemblySymbols)
            .Distinct<IAssemblySymbol>(SymbolEqualityComparer.Default);

    /// <summary>The first referenced assembly that <paramref name="request"/> names.</summary>
    /// <exception cref="ArgumentException">No project references such an assembly.</exception>
    internal IAssemblySymbol FindAssembly(AssemblyRequest request, string parameterName)
        => ReferencedAssemblies().FirstOrDefault(request.Matches) ?? throw NotReferenced(request, parameterName);

    /// <summary>Whether <paramref name="request"/> names a referenced assembly or that of a loaded project.</summary>
    internal bool HasAssembly(AssemblyRequest request)
        => _compilations.Exists(compilation => request.Matches(compilation.Assembly)) || ReferencedAssemblies().Any(request.Matches);

    internal ArgumentException NotReferenced(AssemblyRequest request, string parameterName)
    {
        var sameName = EnumerateMetadataAssemblies()
            .Where(assembly => string.Equals(assembly.Identity.Name, request.Name, StringComparison.OrdinalIgnoreCase))
            .Select(assembly => $"'{assembly.Identity.GetDisplayName()}'")
            .ToList();
        return new ArgumentException(
            $"Assembly '{request}' is not referenced by any project in the solution. "
                + (sameName.Count > 0
                    ? $"Referenced under that name: {string.Join(", ", sameName)}."
                    : "Use get_nuget_dependencies to list referenced assemblies."),
            parameterName);
    }

    public static SymbolOrigin ToOrigin(ISymbol symbol)
    {
        if (symbol.Locations.Any(l => l.IsInSource))
            return SourceOrigin;

        var asm = symbol.ContainingAssembly;
        return new SymbolOrigin(
            "metadata",
            asm?.Identity.Name,
            asm?.Identity.Version.ToString(),
            symbol.GetDocumentationCommentId());
    }

    public static SymbolOrigin SourceOrigin { get; } = new("source", null, null, null);
}
