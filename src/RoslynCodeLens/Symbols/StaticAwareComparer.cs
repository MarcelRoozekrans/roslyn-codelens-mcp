using Microsoft.CodeAnalysis;

namespace RoslynCodeLens.Symbols;

/// <summary>
/// <paramref name="inner"/>, which ignores IsStatic, with a static member kept apart from an instance one. One type
/// cannot declare both with the same signature, but two target frameworks can declare one each under <c>#if</c>.
/// </summary>
internal sealed class StaticAwareComparer(IEqualityComparer<ISymbol> inner) : IEqualityComparer<ISymbol>
{
    public bool Equals(ISymbol? x, ISymbol? y) => x?.IsStatic == y?.IsStatic && inner.Equals(x, y);

    public int GetHashCode(ISymbol obj) => inner.GetHashCode(obj);
}
