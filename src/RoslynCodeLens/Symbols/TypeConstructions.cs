using Microsoft.CodeAnalysis;

namespace RoslynCodeLens.Symbols;

/// <summary>
/// Compares constructions of a generic type by their type arguments, by signature, as symbols of different compilations.
/// </summary>
/// <remarks>
/// A type parameter matches any argument that a construction can supply for it, and the same one wherever it occurs:
/// <c>Base&lt;T, T&gt;</c> can be <c>Base&lt;int, int&gt;</c> and not <c>Base&lt;int, string&gt;</c>.
/// </remarks>
internal sealed class TypeConstructions
{
    private readonly NamedTypeSignatureComparer _comparer;
    // What each type parameter stands for so far, which can be another type parameter.
    private readonly Dictionary<ITypeParameterSymbol, ITypeSymbol> _arguments = new(SymbolEqualityComparer.Default);

    private TypeConstructions(NamedTypeSignatureComparer comparer) => _comparer = comparer;

    /// <summary>
    /// Whether two constructions of one type can be the same. Two reference types under a variant type parameter are kept
    /// as a possible match: variance can convert one to the other, and deciding that needs the conversion rules of a
    /// single compilation.
    /// </summary>
    public static bool MayBeSame(INamedTypeSymbol x, INamedTypeSymbol y, NamedTypeSignatureComparer comparer)
        // The definition stands for every construction.
        => x.IsDefinition || y.IsDefinition || new TypeConstructions(comparer).MayBeSame(x, y);

    private bool MayBeSame(INamedTypeSymbol x, INamedTypeSymbol y)
    {
        var parameters = x.OriginalDefinition.TypeParameters;
        for (var i = 0; i < parameters.Length; i++)
        {
            var a = x.TypeArguments[i];
            var b = y.TypeArguments[i];
            // A type parameter without a constraint can be a reference type. Variance leaves open which one.
            var mayConvert = parameters[i].Variance != VarianceKind.None && !a.IsValueType && !b.IsValueType;
            if (!mayConvert && !MayBeIdentical(a, b))
                return false;
        }

        // Outer<int>.Inner and Outer<string>.Inner share a definition and differ only in the containing type.
        return x.ContainingType is null || y.ContainingType is null || MayBeSame(x.ContainingType, y.ContainingType);
    }

    private bool MayBeIdentical(ITypeSymbol a, ITypeSymbol b)
    {
        a = Resolve(a);
        b = Resolve(b);
        if (SymbolEqualityComparer.Default.Equals(a, b) || a.TypeKind == TypeKind.Error || b.TypeKind == TypeKind.Error)
            return true;

        if (a is ITypeParameterSymbol parameter)
            return TryBind(parameter, b);
        if (b is ITypeParameterSymbol other)
            return TryBind(other, a);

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

        return a.ContainingType is null || b.ContainingType is null || MayBeIdenticalNamed(a.ContainingType, b.ContainingType);
    }

    private ITypeSymbol Resolve(ITypeSymbol type)
    {
        while (type is ITypeParameterSymbol parameter && _arguments.TryGetValue(parameter, out var argument))
            type = argument;
        return type;
    }

    private bool TryBind(ITypeParameterSymbol parameter, ITypeSymbol argument)
    {
        if ((parameter.IsReferenceType && argument.IsValueType) || (parameter.IsValueType && argument.IsReferenceType))
            return false;

        // No type is a construction over itself, as T = List<T> would be. Binding it would also never end.
        if (Contains(argument, parameter))
            return false;

        _arguments[parameter] = argument;
        return true;
    }

    private bool Contains(ITypeSymbol? type, ITypeParameterSymbol parameter)
        => (type is null ? null : Resolve(type)) switch
        {
            ITypeParameterSymbol other => SymbolEqualityComparer.Default.Equals(other, parameter),
            IArrayTypeSymbol array => Contains(array.ElementType, parameter),
            INamedTypeSymbol named => named.TypeArguments.Any(a => Contains(a, parameter)) || Contains(named.ContainingType, parameter),
            _ => false,
        };

    private static bool IsObjectOrDynamic(ITypeSymbol type)
        => type.TypeKind == TypeKind.Dynamic || type.SpecialType == SpecialType.System_Object;
}
