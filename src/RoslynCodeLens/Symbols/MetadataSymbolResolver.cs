using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Symbols;

public sealed class MetadataSymbolResolver
{
    private readonly LoadedSolution _loaded;
    private readonly SymbolResolver _source;

    public MetadataSymbolResolver(LoadedSolution loaded, SymbolResolver source)
    {
        _loaded = loaded;
        _source = source;
    }

    /// <summary>
    /// The symbol <paramref name="name"/> names: from source first, else from metadata. A symbol that
    /// <paramref name="accept"/> rejects is skipped, so a later member of the same name, such as an overload of
    /// another arity in the base chain, can still match.
    /// </summary>
    public ResolvedSymbol? Resolve(string name, Func<ISymbol, bool>? accept = null)
    {
        accept ??= static _ => true;
        // 1. Source first — matches how the compilation binds. The source resolver's
        //    indexes are built from Compilation.GlobalNamespace, which is a merged view
        //    including referenced metadata, so a hit here may still be a metadata symbol;
        //    ToOrigin inspects Locations to classify accurately.
        var sourceMatches = _source.FindSymbols(name).Where(accept).ToList();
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
        foreach (var compilation in _loaded.Compilations.Values)
        {
            var type = compilation.GetTypeByMetadataName(lookupName);
            if (type != null && type.Locations.All(l => !l.IsInSource) && query.Matches(type) && accept(type))
                return new ResolvedSymbol(type, ToOrigin(type));

            var lastDot = lookupName.LastIndexOf('.');
            if (lastDot <= 0)
                continue;

            var typeName = lookupName[..lastDot];
            var memberName = lookupName[(lastDot + 1)..];
            if (typeName.EndsWith('.') && memberName == "ctor")
            {
                typeName = typeName[..^1];
                memberName = WellKnownMemberNames.InstanceConstructorName;
            }

            var container = compilation.GetTypeByMetadataName(typeName);
            if (container == null || container.Locations.Any(l => l.IsInSource))
                continue;

            var member = FindMemberIncludingInherited(container, memberName, query, accept);
            if (member != null)
                return new ResolvedSymbol(member, ToOrigin(member));
        }

        return null;
    }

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
            .SelectMany(type => _source.GetAllInstances(type).Concat(_source.GetOtherBuilds(type)))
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
        return _loaded.Compilations.Values.Select(c => c.GetTypeByMetadataName(typeName)).OfType<INamedTypeSymbol>()
            .Select(_source.GetIndexed);
    }

    /// <summary>
    /// The members of that name which <paramref name="type"/> declares or inherits, as constructed for it. A member that a
    /// nearer type overrides or hides is left out, and so is one that is private to a base type.
    /// </summary>
    private static List<ISymbol> MembersIn(INamedTypeSymbol type, string name)
    {
        var found = (type.TypeKind == TypeKind.Interface ? type.AllInterfaces.Prepend(type) : BaseTypesAndSelf(type))
            .SelectMany(level => level.GetMembers(name)
                .Where(m => m is not INamedTypeSymbol
                    && (m.DeclaredAccessibility != Accessibility.Private || ReferenceEquals(level, type))))
            .ToList();
        return found.Where(m => !found.Exists(other => Hides(other, m))).ToList();
    }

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

        // Methods and indexers hide by signature; every other member hides by name.
        return (member, inherited) switch
        {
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
    /// The first member of <paramref name="container"/> or the types it inherits from with the name and the signature
    /// <paramref name="query"/> asks for, that <paramref name="accept"/> takes.
    /// </summary>
    private static ISymbol? FindMemberIncludingInherited(
        INamedTypeSymbol container, string memberName, SignatureQuery query, Func<ISymbol, bool> accept)
    {
        var direct = query.Select(container.GetMembers(memberName)).FirstOrDefault(accept);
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
                var member = query.Select(iface.GetMembers(memberName)).FirstOrDefault(accept);
                if (member != null)
                    return member;
            }
        }
        else
        {
            var current = container.BaseType;
            while (current != null)
            {
                var member = query.Select(current.GetMembers(memberName)).FirstOrDefault(accept);
                if (member != null)
                    return member;
                current = current.BaseType;
            }
        }

        return null;
    }

    public IEnumerable<IAssemblySymbol> EnumerateMetadataAssemblies()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var compilation in _loaded.Compilations.Values)
        {
            foreach (var asm in compilation.SourceModule.ReferencedAssemblySymbols)
            {
                if (seen.Add(asm.Identity.GetDisplayName()))
                    yield return asm;
            }
        }
    }

    public IAssemblySymbol? FindAssembly(string assemblyName)
    {
        foreach (var asm in EnumerateMetadataAssemblies())
        {
            if (string.Equals(asm.Identity.Name, assemblyName, StringComparison.OrdinalIgnoreCase))
                return asm;
        }
        return null;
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
