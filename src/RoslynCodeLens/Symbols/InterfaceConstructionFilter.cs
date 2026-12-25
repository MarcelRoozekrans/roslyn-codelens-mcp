using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace RoslynCodeLens.Symbols;

/// <summary>
/// Drops the sites that reach a member through a construction of a generic interface its type cannot be behind.
/// <para>
/// SymbolFinder links a call through an interface member to every implementation by the member's original definition,
/// without comparing type arguments: for <c>Bag : IEnumerable&lt;int&gt;</c> a <c>foreach</c> over an
/// <c>IEnumerable&lt;string&gt;</c> comes back as a caller and a reference of <c>Bag.GetEnumerator</c>, although no
/// <c>Bag</c> can be behind it (#747). A site is dropped only when the interface it calls through belongs to a generic
/// interface the target's type implements, and none of the target's constructions of it can be that interface.
/// </para>
/// <para>
/// <see cref="TypeConstructions"/> compares the type arguments.
/// </para>
/// </summary>
internal sealed class InterfaceConstructionFilter
{
    private readonly NamedTypeSignatureComparer _comparer;
    private readonly IReadOnlyList<INamedTypeSymbol> _implemented;
    private readonly IReadOnlySet<string> _memberNames;

    private InterfaceConstructionFilter(
        NamedTypeSignatureComparer comparer, IReadOnlyList<INamedTypeSymbol> implemented, IReadOnlySet<string> memberNames)
    {
        _comparer = comparer;
        _implemented = implemented;
        _memberNames = memberNames;
    }

    /// <summary>
    /// The filter for a target, or null when no site of it can be dropped: the target is not a member of a type, or
    /// that type implements no generic interface. A null filter spares the caller the semantic models it would need.
    /// </summary>
    public static InterfaceConstructionFilter? Create(ISymbol target, NamedTypeSignatureComparer comparer)
    {
        if (target is not (IMethodSymbol or IPropertySymbol or IEventSymbol) || target.ContainingType is not { } type)
            return null;

        var interfaces = type.AllInterfaces.AsEnumerable();
        if (type.TypeKind == TypeKind.Interface)
            interfaces = interfaces.Prepend(type);

        var implemented = interfaces.Where(i => i.IsGenericType).ToList();
        return implemented.Count > 0 ? new InterfaceConstructionFilter(comparer, implemented, MemberNames(target)) : null;
    }

    /// <summary>
    /// The names under which an interface member can stand for the target: its own name, and for an explicit
    /// implementation, whose name is qualified, the names of the members it implements.
    /// </summary>
    private static HashSet<string> MemberNames(ISymbol target)
    {
        var explicitImplementations = target switch
        {
            IMethodSymbol m => m.ExplicitInterfaceImplementations.Cast<ISymbol>(),
            IPropertySymbol p => p.ExplicitInterfaceImplementations,
            IEventSymbol e => e.ExplicitInterfaceImplementations,
            _ => [],
        };

        return explicitImplementations.Select(i => i.Name).Append(target.Name).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Whether the site at <paramref name="node"/> calls through a construction of an implemented generic interface
    /// that the target's type cannot be behind. A site whose called member is unknown is kept.
    /// </summary>
    public bool IsUnreachable(SyntaxNode node, SemanticModel model)
        => CalledMembers(node, model).Any(IsUnreachableThrough);

    /// <summary>
    /// The members a site calls. A <c>foreach</c> calls several, and the one that matters depends on the target: the
    /// enumerable's GetEnumerator for a collection type, the enumerator's Current or MoveNext for an enumerator type.
    /// </summary>
    private static IEnumerable<ISymbol> CalledMembers(SyntaxNode node, SemanticModel model)
    {
        if (node is CommonForEachStatementSyntax loop)
        {
            var info = model.GetForEachStatementInfo(loop);
            return new ISymbol?[] { info.GetEnumeratorMethod, info.MoveNextMethod, info.CurrentProperty, info.DisposeMethod }
                .OfType<ISymbol>();
        }

        return model.GetSymbolInfo(node).Symbol is { } symbol ? [symbol] : [];
    }

    private bool IsUnreachableThrough(ISymbol called)
    {
        // A loop is judged only by the member that stands for the target: for Bag.GetEnumerator its GetEnumerator,
        // not the Current of an enumerator interface that Bag may implement as well.
        if (!_memberNames.Contains(called.Name))
            return false;

        if (called.ContainingType is not { TypeKind: TypeKind.Interface, IsGenericType: true } calledInterface)
            return false;

        var sameInterface = _implemented
            .Where(i => _comparer.Equals(i.OriginalDefinition, calledInterface.OriginalDefinition))
            .ToList();

        // An interface the target's type does not implement at all says nothing about the target: a foreach over a
        // collection of Bag enumerators calls IEnumerable<T>.GetEnumerator, which a Bag enumerator does not implement.
        return sameInterface.Count > 0 && !sameInterface.Any(i => TypeConstructions.MayBeSame(i, calledInterface, _comparer));
    }
}
