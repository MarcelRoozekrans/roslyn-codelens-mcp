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
/// Type arguments are compared by signature, as symbols of different compilations. A type parameter matches anything,
/// since a construction of a generic target type can supply that argument. Two reference types under a variant type
/// parameter are kept as a possible match: variance can convert one to the other, and deciding that needs the
/// conversion rules of a single compilation.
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
        return sameInterface.Count > 0 && !sameInterface.Any(i => MayBeSameConstruction(i, calledInterface));
    }

    private bool MayBeSameConstruction(INamedTypeSymbol implemented, INamedTypeSymbol called)
    {
        var parameters = implemented.OriginalDefinition.TypeParameters;
        for (var i = 0; i < parameters.Length; i++)
        {
            var a = implemented.TypeArguments[i];
            var b = called.TypeArguments[i];
            var variantReferences = parameters[i].Variance != VarianceKind.None && a.IsReferenceType && b.IsReferenceType;
            if (!variantReferences && !MayBeIdentical(a, b))
                return false;
        }

        return true;
    }

    private bool MayBeIdentical(ITypeSymbol a, ITypeSymbol b)
    {
        if (a is ITypeParameterSymbol || b is ITypeParameterSymbol
            || a.TypeKind == TypeKind.Error || b.TypeKind == TypeKind.Error)
            return true;

        if (IsObjectOrDynamic(a) && IsObjectOrDynamic(b))
            return true;

        switch (a, b)
        {
            case (IArrayTypeSymbol x, IArrayTypeSymbol y):
                return x.Rank == y.Rank && MayBeIdentical(x.ElementType, y.ElementType);
            case (INamedTypeSymbol x, INamedTypeSymbol y):
                return MayBeIdenticalNamed(x.TupleUnderlyingType ?? x, y.TupleUnderlyingType ?? y);
            default:
                return false;
        }
    }

    private bool MayBeIdenticalNamed(INamedTypeSymbol a, INamedTypeSymbol b)
    {
        if (!_comparer.Equals(a.OriginalDefinition, b.OriginalDefinition))
            return false;

        for (var i = 0; i < a.TypeArguments.Length; i++)
        {
            if (!MayBeIdentical(a.TypeArguments[i], b.TypeArguments[i]))
                return false;
        }

        // Outer<int>.Inner and Outer<string>.Inner share a definition and differ only in the containing type.
        return a.ContainingType is null || b.ContainingType is null
            || MayBeIdenticalNamed(a.ContainingType, b.ContainingType);
    }

    private static bool IsObjectOrDynamic(ITypeSymbol type)
        => type.TypeKind == TypeKind.Dynamic || type.SpecialType == SpecialType.System_Object;
}
