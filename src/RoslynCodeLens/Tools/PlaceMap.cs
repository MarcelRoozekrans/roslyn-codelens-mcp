using Microsoft.CodeAnalysis;

namespace RoslynCodeLens.Tools;

// The places that can hold a disposable value on a path, as the path search sees them.
// `LocalPlaces` maps each local whose null test says whether its place holds the value to the
// place's mask: the origin local, and a local that only ever gets direct copies, as `t` in
// `var t = s;`. `Reaches` lists, for every local place, the places it needs to reach the value:
// `items` in `var items = new[] { s };` needs both itself and the array object. The value
// reaches a path while some entry of `Reaches` is held in full. An array that still holds the
// value but that no local refers to does not reach it, so nothing on the path can release it.
internal sealed record PlaceMap(IReadOnlyDictionary<ILocalSymbol, ulong> LocalPlaces, IReadOnlyList<ulong> Reaches)
{
    // Only the origin local, `local`, as place 0.
    public static PlaceMap Single(ILocalSymbol local)
        => new(new Dictionary<ILocalSymbol, ulong>(SymbolEqualityComparer.Default) { [local] = 1 }, [1]);
}
