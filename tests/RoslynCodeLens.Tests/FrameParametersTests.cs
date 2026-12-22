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
            public void Texts(List<string> list) { }
            public void Nest(Dictionary<string, List<int>> map) { }
            public void RunInt<T>(int x) { }
            public void RunT<T>(T x) { }
            public void RunList<T>(List<T> x) { }
            public void Wide((int, int, int, int, int, int, int, string) t) { }
            public void ByValue(int x) { }
            public void ByRef(ref int x) { }
            public void ByOut(out int x) { x = 0; }
            public void ByIn(in int x) { }
            public void ByRefReadOnly(ref readonly int x) { }
        #nullable enable
            public void RunAnnotated<T>(T? x) { }
        #nullable restore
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
    [InlineData("NestedGeneric", "Outer`1+Inner[System.Int32] a")]
    [InlineData("Texts", "List`1 list")]
    [InlineData("Texts", "List<string> list")]
    [InlineData("Texts", "List<string?> list")]
    [InlineData("Texts", "List`1[System.String] list")]
    [InlineData("Texts", "List`1[[System.String, System.Private.CoreLib, Version=10.0.0.0]] list")]
    [InlineData("Texts", "List`1[System.__Canon] list")]
    [InlineData("Texts", "List<__Canon> list")]
    [InlineData("Nest", "Dictionary<string, List<int>> map")]
    [InlineData("Nest", "Dictionary`2[System.String,System.Collections.Generic.List`1[System.Int32]] map")]
    [InlineData("Nest", "Dictionary<string, List`1> map")]
    [InlineData("Tuple", "(int a, string b) pair")]
    [InlineData("Tuple", "ValueTuple`2[System.Int32,System.String] pair")]
    [InlineData("Wide", "(int, int, int, int, int, int, int, string) t")]
    [InlineData("Wide", "ValueTuple`8 t")]
    public void Matches_TheTypesAFrameWrites(string method, string parameters)
        => Assert.True(FrameParameters.Parse(parameters).Matches(Method(method)));

    // A long run of suffixes is read in one pass; the key keeps every one, so it is no match for "char**".
    [Fact]
    public void LongSuffixRun_IsReadWhole()
    {
        var deep = "Char" + new string('*', 200_000);
        Assert.False(FrameParameters.Parse("Int32* p, " + deep + " pp").Matches(Method("Pointer")));
        Assert.True(FrameParameters.Parse("Int32* p, Char** pp").Matches(Method("Pointer")));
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
    [InlineData("Texts", "List<int> list")]
    [InlineData("Texts", "List`1[System.Int32] list")]
    [InlineData("Texts", "List`1[[System.Int32, System.Private.CoreLib, Version=10.0.0.0]] list")]
    [InlineData("Texts", "List`2 list")]
    [InlineData("Texts", "List<string, int> list")]
    [InlineData("Nest", "Dictionary<string, List<string>> map")]
    [InlineData("Nest", "Dictionary`2[System.String,System.Collections.Generic.List`1[System.String]] map")]
    [InlineData("Generic", "Dictionary<int, int> map, List<int> list")]
    [InlineData("Tuple", "(int, int) pair")]
    [InlineData("Tuple", "(int, string, int) pair")]
    [InlineData("Tuple", "ValueTuple`2[System.Int32,System.Int32] pair")]
    [InlineData("NestedGeneric", "Outer<string>.Inner a")]
    [InlineData("NestedGeneric", "Outer`1[System.String]+Inner a")]
    [InlineData("NestedGeneric", "Outer`1+Inner[System.String] a")]
    [InlineData("Wide", "(int, int, int, int, int, int, int, int) t")]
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

    // A frame of an instantiated generic method writes its type arguments; a type parameter of the method stands for
    // the one written in its place, so "Run<bool>(int x)" is no frame of Run<T>(T x). Where none is written, or it
    // cannot be read, the type parameter takes any type.
    [Theory]
    [InlineData("RunInt", "Boolean", "Int32 x", true)]
    [InlineData("RunT", "Boolean", "Int32 x", false)]
    [InlineData("RunInt", "bool", "int x", true)]
    [InlineData("RunT", "bool", "int x", false)]
    [InlineData("RunT", "int", "int x", true)]
    [InlineData("RunInt", "int", "int x", true)]
    [InlineData("RunT", "T", "T x", true)]
    [InlineData("RunT", null, "Int32 x", true)]
    [InlineData("RunT", "__Canon", "Int32 x", true)]
    [InlineData("RunT", "<>f__AnonymousType0`1", "Int32 x", true)]
    [InlineData("RunT", "Int32, String", "Int32 x", true)]
    [InlineData("RunT", "List<int>", "List<int> x", true)]
    [InlineData("RunT", "List<int>", "List<string> x", false)]
    [InlineData("RunList", "Boolean", "List`1 x", true)]
    [InlineData("RunList", "bool", "List<int> x", false)]
    [InlineData("RunList", "int", "List<int> x", true)]
    [InlineData("RunList", "Int32", "List`1[System.String] x", false)]
    [InlineData("Param", "Int32", "Int32 item, Int32[] items", true)]
    [InlineData("Param", "Int32", "Int32 item, String[] items", false)]
    [InlineData("Param", "Int32[]", "Int32[] item, Int32[][] items", true)]
    [InlineData("Param", "Int32[]", "Int32[] item, Int32[] items", false)]
    [InlineData("RunT", "int?", "Nullable<int> x", true)]
    [InlineData("RunT", "Nullable`1[System.Int32]", "int? x", true)]
    [InlineData("RunT", "Nullable`1", "int? x", true)]
    [InlineData("RunT", "int?", "Nullable`1 x", true)]
    [InlineData("RunT", "Nullable<int>[]", "int?[] x", true)]
    [InlineData("RunT", "int?", "int x", false)]
    [InlineData("RunT", "Nullable<int>", "int x", false)]
    [InlineData("RunT", "Nullable`1", "int x", false)]
    [InlineData("RunT", "Nullable<int>", "long? x", false)]
    [InlineData("RunT", "Nullable", "Nullable<int> x", true)]
    [InlineData("RunT", "Nullable", "Nullable`1 x", true)]
    [InlineData("RunT", "Nullable`1", "Nullable x", true)]
    [InlineData("RunT", "Nullable`1[]", "int?[] x", true)]
    [InlineData("RunT", "Nullable`1[]", "int[]? x", false)]
    [InlineData("RunT", "string", "string? x", false)]
    [InlineData("RunT", "string?", "string x", false)]
    [InlineData("RunT", "string?", "string? x", true)]
    [InlineData("RunT", null, "string? x", true)]
    [InlineData("RunAnnotated", "string", "string? x", true)]
    [InlineData("RunAnnotated", "string", "string x", true)]
    public void MethodTypeArguments_StandInForTheMethodsTypeParameters(
        string method, string? typeArguments, string parameters, bool expected)
        => Assert.Equal(expected, FrameParameters.Parse(parameters, typeArguments).Matches(Method(method)));

    // Type arguments nested past a fixed depth are not read: they stay unknown, without one stack frame per level.
    [Fact]
    public void DeeplyNestedTypeArguments_AreReadToABoundedDepth()
    {
        const int Depth = 100_000;
        var angle = string.Concat(Enumerable.Repeat("List<", Depth)) + "int" + new string('>', Depth) + " list";
        var tuple = new string('(', Depth) + "int" + string.Concat(Enumerable.Repeat(", int)", Depth)) + " pair";

        Assert.False(FrameParameters.Parse(angle).Matches(Method("Texts")));
        Assert.False(FrameParameters.Parse(tuple).Matches(Method("Tuple")));
    }

    // Arities that overflow when added up hand out no type arguments.
    [Theory]
    [InlineData("A`2147483647+B`2147483647+List`3[System.String] list")]
    [InlineData("A`2147483647+B`2147483647+List`2[System.String] list")]
    public void OverflowingArities_HandOutNoTypeArguments(string parameters)
        => Assert.False(FrameParameters.Parse(parameters).Matches(Method("Texts")));

    // A frame states whether a parameter is passed by reference: the runtime writes "Int32&", Demystifier "ref int".
    [Theory]
    [InlineData("ByValue", "Int32 x", true)]
    [InlineData("ByValue", "int x", true)]
    [InlineData("ByValue", "Int32& x", false)]
    [InlineData("ByValue", "ref int x", false)]
    [InlineData("ByRef", "Int32& x", true)]
    [InlineData("ByRef", "ref int x", true)]
    [InlineData("ByRef", "scoped ref int x", true)]
    [InlineData("ByRef", "Int32 x", false)]
    [InlineData("ByRef", "int x", false)]
    [InlineData("ByOut", "out int x", true)]
    [InlineData("ByOut", "Int32& x", true)]
    [InlineData("ByOut", "int x", false)]
    [InlineData("ByIn", "in int x", true)]
    [InlineData("ByIn", "Int32& x", true)]
    [InlineData("ByIn", "int x", false)]
    [InlineData("ByRef", "<>f__AnonymousType0& x", true)]
    [InlineData("ByValue", "<>f__AnonymousType0& x", false)]
    [InlineData("ByValue", "params int x", true)]
    [InlineData("ByValue", "this int x", true)]
    [InlineData("ByRef", "out int x", false)]
    [InlineData("ByRef", "in int x", false)]
    [InlineData("ByOut", "ref int x", false)]
    [InlineData("ByOut", "in int x", false)]
    [InlineData("ByIn", "ref int x", false)]
    [InlineData("ByIn", "out int x", false)]
    [InlineData("ByIn", "ref readonly int x", true)]
    [InlineData("ByRefReadOnly", "ref readonly int x", true)]
    [InlineData("ByRefReadOnly", "in int x", true)]
    [InlineData("ByRefReadOnly", "ref int x", true)]
    [InlineData("ByRefReadOnly", "Int32& x", true)]
    [InlineData("ByRefReadOnly", "out int x", false)]
    [InlineData("ByRefReadOnly", "int x", false)]
    public void ByReference_IsAStatedDistinction(string method, string parameters, bool expected)
        => Assert.Equal(expected, FrameParameters.Parse(parameters).Matches(Method(method)));

    // An arity too large to read is one no type has.
    [Theory]
    [InlineData("List`2147483648[System.String] list")]
    [InlineData("List`99999999999999999999 list")]
    public void UnreadablyLargeArity_MatchesNoType(string parameters)
        => Assert.False(FrameParameters.Parse(parameters).Matches(Method("Texts")));
}
