using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;

namespace RoslynCodeLens.Analysis;

/// <summary>
/// The solution-wide reference searches of one request. A search for a member also covers the members it overrides or
/// implements and their other overrides and implementations, so a later target of the same hierarchy reuses the result.
/// </summary>
/// <remarks>
/// <para>
/// That an earlier search lists the target among its definitions is not enough. SymbolFinder picks the projects to
/// search once, from the members it starts with: the start symbol and what is above it. It adds the rest of the hierarchy
/// project by project. When the target implements a second interface, the earlier search learns of that interface only at
/// the target's project, and misses its uses in projects searched before that one or not selected at all.
/// </para>
/// <para>
/// So a result is reused only if the target's own search would find the same. Both must start from the same roots, the
/// start members that are not below another one: a source member below a root is found in the project that declares it,
/// before any project that uses it. A root that only the earlier search has would add references that have nothing to do
/// with the target. And the target's search must select no project that the earlier one left out, such as one that
/// references the target's project but not the project of the shared member.
/// </para>
/// </remarks>
internal sealed class ReferenceSearches(Solution solution)
{
    private readonly List<Search> _searches = [];

    public IReadOnlyList<ReferencedSymbol> Find(ISymbol target)
    {
        var covering = _searches.Where(s => IsIn(s.Definitions, target)).ToList();
        var start = new Lazy<Start>(() => StartOf(target));
        if (covering.Find(s => start.Value.IsCoveredBy(s.Start.Value)) is { } reusable)
            return reusable.References;

        var references = SymbolFinder.FindReferencesAsync(target, solution).GetAwaiter().GetResult().ToList();
        _searches.Add(new Search(references, KeysOf(references.Select(r => r.Definition)), start));
        return references;
    }

    private Start StartOf(ISymbol target)
    {
        var starts = StartSymbols(target);
        return new Start(KeysOf(starts.Where(s => !IsFoundFromAbove(s, starts))), ProjectsToSearch(starts));
    }

    /// <summary>The members a search for the target starts with. Without documents to search, SymbolFinder reports only those.</summary>
    private List<ISymbol> StartSymbols(ISymbol target)
        => SymbolFinder.FindReferencesAsync(target, solution, ImmutableHashSet<Document>.Empty)
            .GetAwaiter().GetResult().Select(r => r.Definition).ToList();

    /// <summary>
    /// The projects SymbolFinder selects for the source members among the start symbols: the declaring project and, as far
    /// as the member is visible there, the projects that reference it directly. Null when a declaring project is unknown.
    /// Compiled members are left out: they are always roots, so searches with the same roots select the same projects for
    /// them.
    /// </summary>
    private HashSet<ProjectId>? ProjectsToSearch(List<ISymbol> starts)
    {
        var projects = new HashSet<ProjectId>();
        var graph = solution.GetProjectDependencyGraph();
        foreach (var assembly in starts.Where(IsSource)
                     .GroupBy(s => s.ContainingAssembly, SymbolEqualityComparer.Default))
        {
            if (assembly.Key is not IAssemblySymbol declaring || solution.GetProject(declaring) is not { } project)
                return null;

            projects.Add(project.Id);
            var visibility = assembly.Max(VisibilityOf);
            if (visibility == Visibility.Private)
                continue;

            var dependents = graph.GetProjectsThatDirectlyDependOnThisProject(project.Id);
            if (visibility == Visibility.Internal)
            {
                var friends = FriendsOf(declaring);
                dependents = dependents.Where(id => friends.Contains(solution.GetProject(id)!.AssemblyName)).ToImmutableHashSet();
            }

            projects.UnionWith(dependents);
        }

        return projects;
    }

    private enum Visibility { Private, Internal, Public }

    private static Visibility VisibilityOf(ISymbol symbol)
    {
        var visibility = Visibility.Public;
        for (var current = symbol; current is not (null or INamespaceSymbol); current = current.ContainingSymbol)
        {
            switch (current.DeclaredAccessibility)
            {
                case Accessibility.NotApplicable or Accessibility.Private:
                    return Visibility.Private;
                case Accessibility.Internal or Accessibility.ProtectedAndInternal:
                    visibility = Visibility.Internal;
                    break;
            }
        }

        return visibility;
    }

    private static HashSet<string> FriendsOf(IAssemblySymbol assembly)
        => assembly.GetAttributes()
            .Where(a => string.Equals(a.AttributeClass?.ToDisplayString(), typeof(InternalsVisibleToAttribute).FullName, StringComparison.Ordinal))
            .Select(a => a.ConstructorArguments is [{ Value: string name }, ..] ? name.Split(',')[0].Trim() : "")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Whether a search that starts with the members above this one finds it in the project that declares it. A member that
    /// implements an interface only through a derived type is found later, in the project of that type.
    /// </summary>
    private static bool IsFoundFromAbove(ISymbol symbol, List<ISymbol> starts)
    {
        // An accessor or a backing field comes with its property or event.
        var member = (symbol as IMethodSymbol)?.AssociatedSymbol ?? (symbol as IFieldSymbol)?.AssociatedSymbol ?? symbol;
        if (!IsSource(member) || member.ContainingType is not { } type)
            return false;

        var overridden = member switch
        {
            IMethodSymbol m => (ISymbol?)m.OverriddenMethod,
            IPropertySymbol p => p.OverriddenProperty,
            IEventSymbol e => e.OverriddenEvent,
            _ => null,
        };
        if (overridden != null)
            return true;

        // The type's own view of the interface: a start symbol can be the instance of another compilation.
        var key = KeysOf(member).ToHashSet();
        var startKeys = KeysOf(starts);
        return type.AllInterfaces
            .SelectMany(i => i.GetMembers())
            .Any(m => IsIn(startKeys, m)
                && type.FindImplementationForInterfaceMember(m) is { } implementation && IsIn(key, implementation));
    }

    private static bool IsSource(ISymbol symbol) => symbol.ContainingAssembly is ISourceAssemblySymbol;

    private static HashSet<object> KeysOf(IEnumerable<ISymbol> symbols) => symbols.SelectMany(KeysOf).ToHashSet();

    private static bool IsIn(HashSet<object> keys, ISymbol symbol) => KeysOf(symbol).Any(keys.Contains);

    /// <summary>
    /// What identifies a member across compilations, where its symbols are not equal: its declarations, or for a compiled
    /// member its assembly and documentation id. A source member without a declaration, such as a default constructor, is
    /// identified by its symbol: two projects can have the same assembly name.
    /// </summary>
    private static IEnumerable<object> KeysOf(ISymbol symbol)
    {
        var definition = symbol.OriginalDefinition;
        if (!definition.DeclaringSyntaxReferences.IsEmpty)
            return definition.DeclaringSyntaxReferences.Select(r => (object)(r.SyntaxTree, r.Span, definition.Kind));

        if (IsSource(definition))
            return [definition];

        return definition.GetDocumentationCommentId() is { } id ? [(definition.ContainingAssembly?.Identity, id)] : [];
    }

    private sealed record Search(
        IReadOnlyList<ReferencedSymbol> References, HashSet<object> Definitions, Lazy<Start> Start);

    private sealed record Start(HashSet<object> Roots, HashSet<ProjectId>? Projects)
    {
        public bool IsCoveredBy(Start earlier)
            => Roots.SetEquals(earlier.Roots)
                && Projects is not null && earlier.Projects is not null && Projects.IsSubsetOf(earlier.Projects);
    }
}
