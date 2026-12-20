using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using RoslynCodeLens.StackTrace;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests;

public class FrameParametersTests
{
    private const string Source = """
        using System;
        using System.Collections.Generic;
        public unsafe class C
        {
            public void Keywords(int a, string b, bool c, long d, double e, object f) { }
            public void Clr(Int32 a, String b) { }
            public void Generic(Dictionary<string, int> map, List<int> list) { }
            public void Arrays(int[] one, int[,] two, string[][] jagged) { }
            public void Refs(ref int a, out string b, in long c, params object[] rest) { b = ""; }
            public void Nullable(int? a) { }
            public void Tuple((int, string) pair) { }
            public void Pointer(int* p, char** pp) { }
            public void Dyn(dynamic d) { }
            public void Param<T>(T item, T[] items) { }
            public void FnPtr(delegate*<int, void> f) { }
            public void Plain(int a) { }
            public void Text(string s) { }
            public void ReadOnlyRef(ref readonly int a, scoped ref int b) { }
            public class Inner { }
            public void Nested(Inner inner) { }
            public void NestedGeneric(Outer<int>.Inner a) { }
        }
        public class Outer<T>
        {
            public class Inner { }
        }
        """;

    private static readonly INamedTypeSymbol Type = CreateType();

    private static INamedTypeSymbol CreateType()
    {
        var compilation = CSharpCompilation.Create(
            "Frames", [CSharpSyntaxTree.ParseText(Source)], [TestReferences.CoreLib],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
        return compilation.GetTypeByMetadataName("C")!;
    }

    private static IMethodSymbol Method(string name) => (IMethodSymbol)Type.GetMembers(name).Single();

    [Theory]
    [InlineData("Keywords", "Int32 a, String b, Boolean c, Int64 d, Double e, Object f")]
    [InlineData("Keywords", "int a, string b, bool c, long d, double e, object f")]
    [InlineData("Clr", "System.Int32 a, System.String b")]
    [InlineData("Generic", "Dictionary`2 map, List`1 list")]
    [InlineData("Generic", "Dictionary<string, int> map, List<int> list")]
    [InlineData("Generic", "Dictionary`2[System.String,System.Int32] map, List`1[System.Int32] list")]
    [InlineData("Arrays", "Int32[] one, Int32[,] two, String[][] jagged")]
    [InlineData("Arrays", "int[] one, int[,] two, string[][] jagged")]
    [InlineData("Refs", "Int32& a, String& b, Int64& c, Object[] rest")]
    [InlineData("Refs", "ref int a, out string b, in long c, params object[] rest")]
    [InlineData("Nullable", "Nullable`1 a")]
    [InlineData("Nullable", "int? a")]
    [InlineData("Tuple", "ValueTuple`2 pair")]
    [InlineData("Tuple", "(int, string) pair")]
    [InlineData("Pointer", "Int32* p, Char** pp")]
    [InlineData("Dyn", "Object d")]
    [InlineData("Dyn", "dynamic d")]
    [InlineData("Param", "T item, T[] items")]
    [InlineData("Param", "Int32 item, Int32[] items")]
    [InlineData("Param", "List`1 item, String[] items")]
    [InlineData("FnPtr", "IntPtr f")]
    [InlineData("Keywords", "Int32, String, Boolean, Int64, Double, Object")]
    [InlineData("Text", "string? s")]
    [InlineData("ReadOnlyRef", "ref readonly int a, scoped ref int b")]
    [InlineData("Nested", "C+Inner inner")]
    [InlineData("Nested", "C.Inner inner")]
    [InlineData("NestedGeneric", "Outer<int>.Inner a")]
    [InlineData("NestedGeneric", "Outer`1+Inner a")]
    [InlineData("NestedGeneric", "Outer`1[System.Int32]+Inner a")]
    public void Matches_TheTypesAFrameWrites(string method, string parameters)
        => Assert.True(FrameParameters.Parse(parameters).Matches(Method(method)));

    // A long run of suffixes is read in one pass; the key keeps every one, so it is no match for "char**".
    [Fact]
    public void LongSuffixRun_IsReadWhole()
    {
        var deep = "Char" + new string('*', 200_000) + new string('&', 200_000);
        Assert.False(FrameParameters.Parse("Int32* p, " + deep + " pp").Matches(Method("Pointer")));
        Assert.True(FrameParameters.Parse("Int32*& p, Char**& pp").Matches(Method("Pointer")));
    }

    [Theory]
    [InlineData("Clr", "String a, Int32 b")]
    [InlineData("Arrays", "Int32 one, Int32[,] two, String[][] jagged")]
    [InlineData("Arrays", "Int32[] one, Int32[] two, String[][] jagged")]
    [InlineData("Pointer", "Int32 p, Char* pp")]
    [InlineData("Nullable", "Int64 a")]
    [InlineData("Nullable", "Int32 a")]
    [InlineData("Plain", "int? a")]
    [InlineData("Plain", "Nullable`1 a")]
    [InlineData("NestedGeneric", "Outer<int> a")]
    [InlineData("NestedGeneric", "Outer`1 a")]
    [InlineData("Param", "Int32 item, Int32 items")]
    [InlineData("Clr", "Int32 a")]
    [InlineData("Clr", "Int32 a, String b, Int32 c")]
    public void DoesNotMatch_OtherTypesOrCounts(string method, string parameters)
        => Assert.False(FrameParameters.Parse(parameters).Matches(Method(method)));

    [Theory]
    [InlineData(null, 0)]
    [InlineData("", 0)]
    [InlineData("  ", 0)]
    [InlineData("Int32 id", 1)]
    [InlineData("Dictionary<string, int> map, (int, string) pair, Int32[,] grid", 3)]
    public void Count_IsTheNumberOfTopLevelEntries(string? parameters, int expected)
        => Assert.Equal(expected, FrameParameters.Parse(parameters).Count);

    [Theory]
    [InlineData("Int32 a, ")]
    [InlineData("<>f__AnonymousType0`2 a, String b")]
    [InlineData("C+<>c__DisplayClass0_0 a, String b")]
    [InlineData("<>f__AnonymousType0`1[System.Int32] a, String b")]
    public void AnEntryWhoseTypeCannotBeRead_MatchesAnyParameter(string parameters)
        => Assert.True(FrameParameters.Parse(parameters).Matches(Method("Clr")));
}
