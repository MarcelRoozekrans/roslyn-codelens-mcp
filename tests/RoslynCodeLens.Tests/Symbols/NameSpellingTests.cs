using RoslynCodeLens.Symbols;

namespace RoslynCodeLens.Tests.Symbols;

public class NameSpellingTests
{
    [Theory]
    [InlineData("N.Outer.Go", "N.Outer.Go")]
    [InlineData("N.@event.Pair<K, @in>", "N.event.Pair<K,in>")]
    [InlineData("Pair< K , V >.Pair<K,V>", "Pair<K,V>.Pair<K,V>")]
    [InlineData("@class..ctor", "class..ctor")]
    public void Normalize_LeavesOutWhatCSharpMakesOptional(string name, string expected)
        => Assert.Equal(expected, NameSpelling.Normalize(name));

    // An "@" that a compiler put in a name is part of it, and two of them escape nothing.
    [Theory]
    [InlineData("clo@12")]
    [InlineData("a@b")]
    [InlineData("@@class")]
    [InlineData("Pa ir<K V>")]
    public void Normalize_KeepsWhatIsNotOptional(string name)
        => Assert.Equal(name, NameSpelling.Normalize(name));
}
