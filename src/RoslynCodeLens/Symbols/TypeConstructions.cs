using Microsoft.CodeAnalysis;

namespace RoslynCodeLens.Symbols;

/// <summary>
/// Compares constructions of a generic type by their type arguments, by signature, as symbols of different compilations.
/// </summary>
/// <remarks>
/// A type parameter matches any argument that a construction can supply for it, and the same one wherever it occurs:
/// <c>Base&lt;T, T&gt;</c> can be <c>Base&lt;int, int&gt;</c> and not <c>Base&lt;int, string&gt;</c>. The two constructions
/// are supplied apart. Inside <c>Box&lt;T&gt;</c> both can hold the same T, and <c>IBox&lt;T&gt;</c> of one <c>Box</c> can
/// still be the <c>IBox&lt;Box&lt;T&gt;&gt;</c> of another.
/// </remarks>
internal sealed class TypeConstructions
{
    private readonly NamedTypeSignatureComparer _comparer;
    // What each type parameter of a side stands for so far, which can be a type parameter of the other side.
    private readonly Dictionary<ITypeParameterSymbol, Operand> _left = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<ITypeParameterSymbol, Operand> _right = new(SymbolEqualityComparer.Default);

    private TypeConstructions(NamedTypeSignatureComparer comparer) => _comparer = comparer;

    /// <summary>A type and the construction it comes from, whose type parameters it holds.</summary>
    private readonly record struct Operand(ITypeSymbol Type, bool IsLeft)
    {
        public Operand With(ITypeSymbol type) => new(type, IsLeft);

        public bool IsSameParameterAs(Operand other)
            => IsLeft == other.IsLeft && Type is ITypeParameterSymbol && SymbolEqualityComparer.Default.Equals(Type, other.Type);
    }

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
            if (!mayConvert && !MayBeIdentical(new Operand(a, IsLeft: true), new Operand(b, IsLeft: false)))
                return false;
        }

        // Outer<int>.Inner and Outer<string>.Inner share a definition and differ only in the containing type.
        return x.ContainingType is null || y.ContainingType is null || MayBeSame(x.ContainingType, y.ContainingType);
    }

    private bool MayBeIdentical(Operand a, Operand b)
    {
        a = Resolve(a);
        b = Resolve(b);
        if (a.IsSameParameterAs(b) || a.Type.TypeKind == TypeKind.Error || b.Type.TypeKind == TypeKind.Error)
            return true;

        // Of two type parameters the unconstrained one is bound, so that a constraint applies to what the other stands for.
        if (a.Type is ITypeParameterSymbol && !(b.Type is ITypeParameterSymbol && IsConstrained(a.Type) && !IsConstrained(b.Type)))
            return TryBind(a, b);
        if (b.Type is ITypeParameterSymbol)
            return TryBind(b, a);

        if (IsObjectOrDynamic(a.Type) && IsObjectOrDynamic(b.Type))
            return true;

        switch (a.Type, b.Type)
        {
            case (IArrayTypeSymbol x, IArrayTypeSymbol y):
                return x.Rank == y.Rank && MayBeIdentical(a.With(x.ElementType), b.With(y.ElementType));
            case (INamedTypeSymbol x, INamedTypeSymbol y):
                return MayBeIdenticalNamed(a, x.TupleUnderlyingType ?? x, b, y.TupleUnderlyingType ?? y);
            default:
                return false;
        }
    }

    private bool MayBeIdenticalNamed(Operand a, INamedTypeSymbol x, Operand b, INamedTypeSymbol y)
    {
        if (!_comparer.Equals(x.OriginalDefinition, y.OriginalDefinition))
            return false;

        for (var i = 0; i < x.TypeArguments.Length; i++)
        {
            if (!MayBeIdentical(a.With(x.TypeArguments[i]), b.With(y.TypeArguments[i])))
                return false;
        }

        return x.ContainingType is null || y.ContainingType is null || MayBeIdenticalNamed(a, x.ContainingType, b, y.ContainingType);
    }

    private Dictionary<ITypeParameterSymbol, Operand> ArgumentsOf(Operand operand) => operand.IsLeft ? _left : _right;

    private Operand Resolve(Operand operand)
    {
        while (operand.Type is ITypeParameterSymbol parameter && ArgumentsOf(operand).TryGetValue(parameter, out var argument))
            operand = argument;
        return operand;
    }

    private bool TryBind(Operand parameter, Operand argument)
    {
        if ((parameter.Type.IsReferenceType && argument.Type.IsValueType) || (parameter.Type.IsValueType && argument.Type.IsReferenceType))
            return false;

        // No type is a construction over itself, as T = List<T> would be. Binding it would also never end.
        if (Contains(argument, parameter))
            return false;

        ArgumentsOf(parameter)[(ITypeParameterSymbol)parameter.Type] = argument;
        return true;
    }

    private bool Contains(Operand operand, Operand parameter)
    {
        operand = Resolve(operand);
        return operand.Type switch
        {
            ITypeParameterSymbol => operand.IsSameParameterAs(parameter),
            IArrayTypeSymbol array => Contains(operand.With(array.ElementType), parameter),
            INamedTypeSymbol named => named.TypeArguments.Any(a => Contains(operand.With(a), parameter))
                || (named.ContainingType is { } outer && Contains(operand.With(outer), parameter)),
            _ => false,
        };
    }

    private static bool IsConstrained(ITypeSymbol parameter) => parameter.IsReferenceType || parameter.IsValueType;

    private static bool IsObjectOrDynamic(ITypeSymbol type)
        => type.TypeKind == TypeKind.Dynamic || type.SpecialType == SpecialType.System_Object;
}
