using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tests.Fixtures;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests.Symbols;

/// <summary>
/// A method name with a parameter list selects that overload (#765). The forms are the ones the server prints itself
/// (get_overloads, go_to_definition) plus metadata names and documentation comment ids.
/// </summary>
public class SignatureQueryTests
{
    private const string Printer = """
        using System.Collections.Generic;

        namespace Demo;

        public static class Printer
        {
            public static int Print(int n) => n;
            public static int Print(string s) => s.Length;
            public static int Print(List<int> items, ref int total) => total;
            public static T Echo<T>(T value) => value;
            public static int Echo(int value) => value;
            public static int Count() => 0;
            public static int Count(int n) => n;
        }

        public class Widget
        {
            public Widget() { }
            public Widget(int size) { }
        }
        """;

    private const string Use = """
        using System.Collections.Generic;

        namespace Demo;

        public class Use
        {
            public int First() => Printer.Print(1);
            public int Second() => Printer.Print(2);
            public int Third() => Printer.Print("three");
            public int Fourth() { var t = 0; return Printer.Print(new List<int>(), ref t); }
            public string Fifth() => Printer.Echo("x");
            public int Sixth() => Printer.Echo(6);
            public Widget Seventh() => new Widget(7);
            public Widget Eighth() => new Widget();
            public int Ninth() => Printer.Count() + Printer.Count(9);
        }
        """;

    private static (LoadedSolution Loaded, SymbolResolver Resolver, MetadataSymbolResolver Metadata) Create()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Printer.cs", Printer), ("Use.cs", Use));
        return (loaded, resolver, new MetadataSymbolResolver(loaded, resolver));
    }

    private static int[] ReferenceLines(string symbol)
    {
        var (loaded, resolver, metadata) = Create();
        return FindReferencesLogic.Execute(loaded, resolver, metadata, symbol).References
            .Where(r => r.File.EndsWith("Use.cs", StringComparison.Ordinal))
            .Select(r => r.Line)
            .Order()
            .ToArray();
    }

    private static int[] CallerLines(string symbol)
    {
        var (loaded, resolver, metadata) = Create();
        var result = FindCallersLogic.Execute(loaded, resolver, metadata, symbol);
        Assert.True(result.Found, $"'{symbol}' was not found");
        return result.Callers.Select(c => c.Line).Order().ToArray();
    }

    [Theory]
    [InlineData("Printer.Print(int)")]
    [InlineData("Demo.Printer.Print(int)")]
    [InlineData("Demo.Printer.Print(System.Int32)")]
    [InlineData("Demo.Printer.Print(Int32)")]
    [InlineData("Demo.Printer.Print( int )")]
    [InlineData("M:Demo.Printer.Print(System.Int32)")]
    public void FindReferences_IntOverload_ReturnsOnlyItsSites(string symbol)
    {
        Assert.Equal([7, 8], ReferenceLines(symbol));
    }

    [Theory]
    [InlineData("Printer.Print(string)")]
    [InlineData("Demo.Printer.Print(System.String)")]
    public void FindReferences_StringOverload_ReturnsOnlyItsSite(string symbol)
    {
        Assert.Equal([9], ReferenceLines(symbol));
    }

    [Theory]
    [InlineData("Printer.Print(List<int>, ref int)")]
    [InlineData("Printer.Print(List<int>,int)")]
    [InlineData("Demo.Printer.Print(System.Collections.Generic.List<System.Int32>, ref System.Int32)")]
    [InlineData("M:Demo.Printer.Print(System.Collections.Generic.List{System.Int32},System.Int32@)")]
    public void FindReferences_GenericAndRefParameters_Match(string symbol)
    {
        Assert.Equal([10], ReferenceLines(symbol));
    }

    [Theory]
    [InlineData("Printer.Echo<T>(T)")]
    [InlineData("M:Demo.Printer.Echo``1(``0)")]
    public void FindReferences_GenericMethod_SelectedByTypeParameter(string symbol)
    {
        Assert.Equal([11], ReferenceLines(symbol));
    }

    [Fact]
    public void FindReferences_EmptyParameterList_SelectsParameterlessOverload()
    {
        var (loaded, resolver, metadata) = Create();

        var sites = FindReferencesLogic.Execute(loaded, resolver, metadata, "Demo.Printer.Count()").References
            .Where(r => r.File.EndsWith("Use.cs", StringComparison.Ordinal))
            .Select(r => (r.Line, r.Column));

        Assert.Equal([(15, 35)], sites);
    }

    [Fact]
    public void FindReferences_NoMatchingOverload_FindsNothing()
    {
        var (_, resolver, _) = Create();

        Assert.Empty(resolver.FindSymbols("Printer.Print(double)"));
    }

    [Theory]
    [InlineData("Printer.Print(int)", new[] { 7, 8 })]
    [InlineData("Demo.Printer.Print(System.String)", new[] { 9 })]
    [InlineData("M:Demo.Printer.Print(System.Int32)", new[] { 7, 8 })]
    [InlineData("Demo.Widget.Widget(int)", new[] { 13 })]
    [InlineData("Demo.Widget..ctor(System.Int32)", new[] { 13 })]
    [InlineData("M:Demo.Widget.#ctor(System.Int32)", new[] { 13 })]
    [InlineData("Demo.Widget.Widget()", new[] { 14 })]
    public void FindCallers_ParameterList_SelectsOverload(string symbol, int[] expected)
    {
        Assert.Equal(expected, CallerLines(symbol));
    }

    [Fact]
    public void FindCallers_NoMatchingOverload_IsNotFound()
    {
        var (loaded, resolver, metadata) = Create();

        Assert.False(FindCallersLogic.Execute(loaded, resolver, metadata, "Printer.Print(double)").Found);
    }

    [Fact]
    public void GetOverloadsSignature_RoundTripsIntoFindReferences()
    {
        var (loaded, resolver, metadata) = Create();
        var overloads = GetOverloadsLogic.Execute(resolver, metadata, "Printer.Print");

        foreach (var overload in overloads.Overloads)
        {
            Assert.NotEmpty(FindReferencesLogic.Execute(loaded, resolver, metadata, overload.Signature).References
                .Where(r => r.File.EndsWith("Use.cs", StringComparison.Ordinal)));
        }
    }

    [Fact]
    public void FrameworkMethod_ParameterList_ResolvesThroughMetadata()
    {
        var (_, _, metadata) = Create();

        var resolved = metadata.Resolve("System.Math.Abs(System.Int32)");

        Assert.NotNull(resolved);
        Assert.Equal("int", ((Microsoft.CodeAnalysis.IMethodSymbol)resolved.Symbol).Parameters[0].Type.ToDisplayString());
    }
}
