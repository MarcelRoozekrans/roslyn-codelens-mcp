using Microsoft.CodeAnalysis;

namespace RoslynCodeLens.Symbols;

/// <summary>
/// Compares constructions of a generic type by their type arguments, by signature, as symbols of different compilations.
/// A type parameter matches anything, since a construction can supply that argument.
/// </summary>
internal static class TypeConstructions
{
    /// <summary>
    /// Whether two constructions of one type can be the same. Two reference types under a variant type parameter are kept
    /// as a possible match: variance can convert one to the other, and deciding that needs the conversion rules of a
    /// single compilation.
    /// </summary>
    public static bool MayBeSame(INamedTypeSymbol x, INamedTypeSymbol y, NamedTypeSignatureComparer comparer)
    {
        var parameters = x.OriginalDefinition.TypeParameters;
        for (var i = 0; i < parameters.Length; i++)
        {
            var a = x.TypeArguments[i];
            var b = y.TypeArguments[i];
            var variantReferences = parameters[i].Variance != VarianceKind.None && a.IsReferenceType && b.IsReferenceType;
            if (!variantReferences && !MayBeIdentical(a, b, comparer))
                return false;
        }

        // Outer<int>.Inner and Outer<string>.Inner share a definition and differ only in the containing type.
        return x.ContainingType is null || y.ContainingType is null || MayBeSame(x.ContainingType, y.ContainingType, comparer);
    }

    private static bool MayBeIdentical(ITypeSymbol a, ITypeSymbol b, NamedTypeSignatureComparer comparer)
    {
        if (a is ITypeParameterSymbol || b is ITypeParameterSymbol
            || a.TypeKind == TypeKind.Error || b.TypeKind == TypeKind.Error)
            return true;

        if (IsObjectOrDynamic(a) && IsObjectOrDynamic(b))
            return true;

        switch (a, b)
        {
            case (IArrayTypeSymbol x, IArrayTypeSymbol y):
                return x.Rank == y.Rank && MayBeIdentical(x.ElementType, y.ElementType, comparer);
            case (INamedTypeSymbol x, INamedTypeSymbol y):
                return MayBeIdenticalNamed(x.TupleUnderlyingType ?? x, y.TupleUnderlyingType ?? y, comparer);
            default:
                return false;
        }
    }

    private static bool MayBeIdenticalNamed(INamedTypeSymbol a, INamedTypeSymbol b, NamedTypeSignatureComparer comparer)
    {
        if (!comparer.Equals(a.OriginalDefinition, b.OriginalDefinition))
            return false;

        for (var i = 0; i < a.TypeArguments.Length; i++)
        {
            if (!MayBeIdentical(a.TypeArguments[i], b.TypeArguments[i], comparer))
                return false;
        }

        return a.ContainingType is null || b.ContainingType is null
            || MayBeIdenticalNamed(a.ContainingType, b.ContainingType, comparer);
    }

    private static bool IsObjectOrDynamic(ITypeSymbol type)
        => type.TypeKind == TypeKind.Dynamic || type.SpecialType == SpecialType.System_Object;
}
