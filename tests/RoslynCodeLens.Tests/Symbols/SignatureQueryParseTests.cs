using Microsoft.CodeAnalysis;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tests.Fixtures;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests.Symbols;

/// <summary>Parsing and matching rules of <see cref="SignatureQuery"/> beyond the end-to-end lookups.</summary>
public class SignatureQueryParseTests
{
    private const string Source = """
        namespace Demo;

        public static class Modifiers
        {
            public static void Out(out int value) => value = 0;
            public static void In(in int value) { }
            public static void RefReadOnly(ref readonly int value) { }
            public static void Ref(ref int value) { }
            public static int Sum(params int[] values) => values.Length;
            public static int Ext(this string text) => text.Length;
            public static int Count() => 0;
        }
        """;

    private static SymbolResolver Resolver() => RenameTestWorkspace.Create(("Modifiers.cs", Source)).Resolver;

    [Theory]
    [InlineData("Modifiers.Out(out int)")]
    [InlineData("Modifiers.Out(int)")]
    [InlineData("Modifiers.In(in int)")]
    [InlineData("Modifiers.RefReadOnly(ref readonly int)")]
    [InlineData("Modifiers.RefReadOnly(in int)")]
    [InlineData("Modifiers.Ref(ref int)")]
    [InlineData("Modifiers.Sum(params int[])")]
    [InlineData("Modifiers.Sum(int[])")]
    [InlineData("Modifiers.Ext(this string)")]
    [InlineData("Modifiers.Ext(scoped string)")]
    public void Modifiers_SelectTheMethod(string symbol)
    {
        Assert.Single(Resolver().FindMembers(symbol));
    }

    [Theory]
    [InlineData("Modifiers.Out(ref int)")]
    [InlineData("Modifiers.Ref(out int)")]
    [InlineData("Modifiers.In(ref int)")]
    public void WrongRefKind_DoesNotMatch(string symbol)
    {
        Assert.Empty(Resolver().FindMembers(symbol));
    }

    [Fact]
    public void FindMethods_WithParameterList_KeepsTheOverloadsItDescribes()
    {
        Assert.Single(Resolver().FindMethods("Demo.Modifiers.Count()"));
        Assert.Empty(Resolver().FindMethods("Demo.Modifiers.Count(int)"));
    }

    [Theory]
    [InlineData("T:Demo.Modifiers")]
    [InlineData("M:Demo.Modifiers.Count")]
    [InlineData("M:Demo.Modifiers.Out(System.Int32@)")]
    public void DocumentationId_WithOrWithoutParameterList_SelectsTheSymbol(string symbol)
    {
        Assert.Single(Resolver().FindSymbols(symbol));
    }

    [Fact]
    public void DocumentationId_OfAnotherKind_SelectsNothing()
    {
        Assert.Empty(Resolver().FindSymbols("P:Demo.Modifiers.Count"));
    }

    [Theory]
    [InlineData("Modifiers.Count")]
    [InlineData("Print)")]
    [InlineData("(int)")]
    [InlineData("Modifiers.(int)")]
    [InlineData("Box<Item(int)")]
    [InlineData("Box<(int, int)")]
    public void TextWithoutAParameterList_IsLookedUpWhole(string symbol)
    {
        var query = SignatureQuery.Parse(symbol);

        Assert.False(query.HasSignature);
        Assert.Equal(NameSpelling.Normalize(symbol), query.Name);
    }

    [Fact]
    public void ParameterList_OnlyMatchesMethods()
    {
        var type = Resolver().FindNamedTypes("Demo.Modifiers").Single();

        Assert.False(SignatureQuery.Parse("Demo.Modifiers()").Matches(type));
    }

    [Fact]
    public void FindCallers_MetadataMethodWithParameterList_SelectsThatOverload()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Use.cs", """
            using System.Collections.Generic;
            public class Use
            {
                public void Add(List<int> items) { items.Add(1); items.AddRange(items); }
            }
            """));
        var metadata = new MetadataSymbolResolver(loaded, resolver);

        var result = FindCallersLogic.Execute(loaded, resolver, metadata, "System.Collections.Generic.List`1.Add(T)");

        Assert.True(result.Found);
        Assert.Single(result.Callers);
    }

    [Fact]
    public void MetadataResolve_InheritedInterfaceMember_IsFoundThroughTheInterfaces()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Use.cs", "public class Use { }"));

        var resolved = new MetadataSymbolResolver(loaded, resolver)
            .Resolve("System.Collections.Generic.IList`1.GetEnumerator()");

        var method = Assert.IsAssignableFrom<IMethodSymbol>(resolved?.Symbol);
        Assert.Equal("GetEnumerator", method.Name);
    }

    [Fact]
    public void MetadataResolve_MemberInheritedFromABaseClass_IsFoundByParameterList()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Use.cs", "public class Use { }"));

        var resolved = new MetadataSymbolResolver(loaded, resolver)
            .Resolve("System.Collections.Generic.List`1.Equals(object)");

        var method = Assert.IsAssignableFrom<IMethodSymbol>(resolved?.Symbol);
        Assert.Equal(SpecialType.System_Object, method.ContainingType.SpecialType);
        Assert.Single(method.Parameters);
    }
}
