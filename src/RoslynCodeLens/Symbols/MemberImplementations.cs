using Microsoft.CodeAnalysis;

namespace RoslynCodeLens.Symbols;

/// <summary>A member that a request names through <paramref name="Type"/>, which declares or inherits it.</summary>
internal readonly record struct RequestedMember(INamedTypeSymbol Type, ISymbol Member);

/// <summary>The overloads that a request fits in <paramref name="Type"/>, declared by it or by one type it inherits from.</summary>
internal readonly record struct RequestedOverloads(INamedTypeSymbol Type, IReadOnlyList<ISymbol> Members);

/// <summary>
/// The members that implement or override a member, in every type the solution knows, compiled ones included.
/// </summary>
internal static class MemberImplementations
{
    /// <summary>
    /// The definitions that implement or override one of <paramref name="targets"/>, each declaration once: for an interface member
    /// the implementations, implicit and explicit, with their overrides; for a class member the overrides at every level.
    /// A default interface member that a type leaves as it is does not count as its own implementation. For a member of a
    /// constructed type, those of the other constructions are left out. A type can inherit the member in one instance and
    /// override it in another: that override is the member asked for, and no answer.
    /// </summary>
    public static IReadOnlyList<ISymbol> Find(SymbolResolver resolver, IReadOnlyList<RequestedMember> targets)
    {
        var found = new List<ISymbol>();
        foreach (var request in targets
                     .Where(t => t.Member is IMethodSymbol or IPropertySymbol or IEventSymbol && t.Member.ContainingType is not null)
                     .GroupBy(t => t.Type, t => t.Member, resolver.TypeComparer))
        {
            var requested = request.Select(m => m.OriginalDefinition).ToHashSet(resolver.SymbolComparer);
            foreach (var group in request.GroupBy(m => m.ContainingType.OriginalDefinition, resolver.TypeComparer))
            {
                var members = new MembersOfType(resolver, group);
                var isInterface = group.Key.TypeKind == TypeKind.Interface;
                found.AddRange(CandidateTypes(resolver, group.Key)
                    .SelectMany(type => isInterface
                        ? InterfaceImplementations(resolver, type, group.Key, members)
                        : Overrides(type, members))
                    .Where(m => !requested.Contains(m.OriginalDefinition)));
            }
        }

        // A multi-targeted project can declare one member separately for each target framework, and several versions of an
        // assembly can have it: each declaration counts. A compiled one has no location, so its assembly tells it apart.
        var declarations = new Dictionary<ISymbol, HashSet<(string File, int Line, AssemblyIdentity? Assembly)>>(resolver.SymbolComparer);

        // A type can see the member through a compiled copy of the project that declares it, without a source location.
        return found
            .SelectMany(m => resolver.GetProjectDeclarations(m.OriginalDefinition))
            .Where(m => declarations.TryAdd(m, []) | declarations[m].Add(DeclarationOf(m)))
            .ToList();

        (string, int, AssemblyIdentity?) DeclarationOf(ISymbol member)
        {
            var (file, line) = resolver.GetFileAndLine(member);
            return (file, line, file.Length > 0 ? null : member.ContainingAssembly?.Identity);
        }
    }

    /// <summary>
    /// The types to look in. The index holds one instance per type. A type can have the interface, the base type or the
    /// override on another target framework or in another referenced build only, so those instances are added.
    /// </summary>
    private static IEnumerable<INamedTypeSymbol> CandidateTypes(SymbolResolver resolver, INamedTypeSymbol type)
        => type switch
        {
            { TypeKind: TypeKind.Interface } => resolver.GetInterfaceImplementors(type).Concat(resolver.GetOtherInstancesBelow(type)),
            // The index leaves out System.Object, the base of every class.
            { SpecialType: SpecialType.System_Object } => resolver.AllTypes.Concat(resolver.OtherInstances),
            _ => resolver.GetDerivedTypes(type).Concat(resolver.GetOtherInstancesBelow(type)),
        };

    /// <summary>
    /// What <paramref name="type"/> runs for the interface members. Asked per implementing type and not per member,
    /// because a base class member can implement the interface for a derived type only. Its overrides in types that do not
    /// have the interface are then no implementations.
    /// </summary>
    private static IEnumerable<ISymbol> InterfaceImplementations(
        SymbolResolver resolver, INamedTypeSymbol type, INamedTypeSymbol @interface, MembersOfType members)
    {
        // The interface as this type binds to it: Roslyn does not recognize the instance of another compilation.
        foreach (var construction in type.AllInterfaces.Where(i => resolver.TypeComparer.Equals(i, @interface)))
        {
            foreach (var member in members.Names.SelectMany(n => construction.GetMembers(n)))
            {
                if (!members.Contains(member))
                    continue;

                // An interface that makes a default implementation abstract again has a member for it, but no implementation.
                if (type.TypeKind == TypeKind.Interface)
                {
                    foreach (var reabstraction in type.GetMembers().Where(m => m.IsAbstract && Implements(m, member)))
                        yield return reabstraction;
                }

                if (type.FindImplementationForInterfaceMember(member) is not { } implementation
                    // A default implementation that the type leaves as it is.
                    || members.Contains(implementation))
                {
                    continue;
                }

                yield return implementation;

                // The interface maps to the member of the type that lists it; a derived type runs its override.
                if (OverrideIn(type, implementation) is { } overriding)
                    yield return overriding;
            }
        }
    }

    private static bool Implements(ISymbol member, ISymbol interfaceMember)
    {
        IEnumerable<ISymbol> implemented = member switch
        {
            IMethodSymbol method => method.ExplicitInterfaceImplementations,
            IPropertySymbol property => property.ExplicitInterfaceImplementations,
            IEventSymbol @event => @event.ExplicitInterfaceImplementations,
            _ => [],
        };
        return implemented.Contains(interfaceMember, SymbolEqualityComparer.Default);
    }

    /// <summary>The override of <paramref name="member"/> nearest to <paramref name="type"/>, or null when it has none.</summary>
    private static ISymbol? OverrideIn(INamedTypeSymbol type, ISymbol member)
    {
        if (!(member.IsVirtual || member.IsAbstract || member.IsOverride))
            return null;

        for (var current = type; current is not null; current = current.BaseType)
        {
            foreach (var candidate in current.GetMembers(member.Name))
            {
                if (OverriddenMembers(candidate).Contains(member, SymbolEqualityComparer.Default))
                    return candidate;
            }
        }

        return null;
    }

    private static IEnumerable<ISymbol> Overrides(INamedTypeSymbol type, MembersOfType members)
        => members.Names
            .SelectMany(n => type.GetMembers(n))
            .Where(m => OverriddenMembers(m).Any(members.Contains));

    /// <summary>The members asked for, all of one type, each with the constructions of that type it is asked for in.</summary>
    private sealed class MembersOfType
    {
        private readonly NamedTypeSignatureComparer _typeComparer;
        private readonly Dictionary<ISymbol, List<INamedTypeSymbol>> _constructions;

        public MembersOfType(SymbolResolver resolver, IEnumerable<ISymbol> members)
        {
            _typeComparer = resolver.TypeComparer;
            _constructions = members
                .GroupBy(m => m.OriginalDefinition, resolver.SymbolComparer)
                .ToDictionary(g => g.Key, g => g.Select(m => m.ContainingType).ToList(), resolver.SymbolComparer);
            Names = _constructions.Keys.Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
        }

        public IReadOnlySet<string> Names { get; }

        public bool Contains(ISymbol member)
            => _constructions.TryGetValue(member.OriginalDefinition, out var constructions)
                && constructions.Exists(c => TypeConstructions.MayBeSame(c, member.ContainingType, _typeComparer));
    }

    /// <summary>The members that <paramref name="member"/> overrides, the nearest first.</summary>
    internal static IEnumerable<ISymbol> OverriddenMembers(ISymbol member)
    {
        for (var current = Overridden(member); current is not null; current = Overridden(current))
            yield return current;
    }

    private static ISymbol? Overridden(ISymbol member) => member switch
    {
        IMethodSymbol method => method.OverriddenMethod,
        IPropertySymbol property => property.OverriddenProperty,
        IEventSymbol @event => @event.OverriddenEvent,
        _ => null,
    };
}
