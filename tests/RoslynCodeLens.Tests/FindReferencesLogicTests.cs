using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tests.Fixtures;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests;

/// <summary>
/// Per-occurrence reporting: references are keyed by (file, line, column), so several
/// references on one line survive as distinct items with their own kinds.
/// </summary>
public class FindReferencesLogicTests
{
    private static IReadOnlyList<SymbolReference> Find(string source, string symbol)
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Sample.cs", source));
        var metadata = new MetadataSymbolResolver(loaded, resolver);
        return FindReferencesLogic.Execute(loaded, resolver, metadata, symbol).References;
    }

    [Fact]
    public void SameLineMultiRef_YieldsTwoItems()
    {
        const string source = "class C { int _x; void M() { _x = _x + 1; } }";

        var results = Find(source, "C._x");

        var onLineOne = results.Where(r => r.Line == 1).ToList();
        Assert.Equal(2, onLineOne.Count);
        Assert.Equal(2, onLineOne.Select(r => r.Column).Distinct().Count());
    }

    [Fact]
    public void Write_And_Read_Classified()
    {
        const string source = "class C { int _x; void M() { _x = _x + 1; } }";

        var results = Find(source, "C._x").OrderBy(r => r.Column).ToList();

        Assert.Equal(["write", "read"], results.Select(r => r.ReferenceKind));
        Assert.True(results[0].Column < results[1].Column);
    }

    [Fact]
    public void Invocation_Classified()
    {
        const string source = "class C { void M() { } void U() { M(); } }";

        var results = Find(source, "C.M");

        Assert.Contains(results, r => string.Equals(r.ReferenceKind, "invocation", StringComparison.Ordinal));
    }

    [Fact]
    public void TypeReference_Kinds()
    {
        const string source = """
            class Foo { }
            class Bar : Foo { }
            class C
            {
                void U()
                {
                    var f = new Foo();
                    var t = typeof(Foo);
                }
            }
            """;

        var kinds = Find(source, "Foo").Select(r => r.ReferenceKind).ToList();

        Assert.Contains("base_type", kinds, StringComparer.Ordinal);
        Assert.Contains("object_creation", kinds, StringComparer.Ordinal);
        Assert.Contains("typeof", kinds, StringComparer.Ordinal);
    }

    [Fact]
    public void TargetTypedNew_IsObjectCreation()
    {
        // The repro from #644: a target-typed `new(...)` creates the type as much as `new Widget(...)`.
        const string source = """
            public class Widget
            {
                public Widget(int size) { Size = size; }
                public int Size { get; }
            }

            public static class Factory
            {
                public static Widget Explicit() => new Widget(1);
                public static Widget TargetTyped() => new(2);
                public static Widget[] InArray() => [new(3), new Widget(4)];
                public static void Local() { Widget w = new(5); }
            }
            """;

        var kinds = Find(source, "Widget").Select(r => r.ReferenceKind).ToList();

        Assert.Equal(5, kinds.Count(k => string.Equals(k, "object_creation", StringComparison.Ordinal)));
        Assert.DoesNotContain("usage", kinds, StringComparer.Ordinal);
    }

    [Fact]
    public void Column_IsOneBased()
    {
        // "class C { int _x; void M() { _x = 1; } }"
        //                               ^ index 29 (0-based) -> column 30
        const string source = "class C { int _x; void M() { _x = 1; } }";

        var write = Assert.Single(
            Find(source, "C._x"), r => string.Equals(r.ReferenceKind, "write", StringComparison.Ordinal));

        Assert.Equal(source.IndexOf("_x = 1", StringComparison.Ordinal) + 1, write.Column);
    }

    [Fact]
    public void Cref_IsXmlDoc_ForATypeAndAMember()
    {
        const string source = """
            namespace Repro;

            /// <summary>Creates <see cref="Order"/> values; see <see cref="Order.Total"/> and <see cref="Order.Add(int)"/>.</summary>
            public static class OrderFactory
            {
            }

            public class Order
            {
                public int Total { get; set; }
                public void Add(int line) { }
            }
            """;

        var type = Find(source, "Repro.Order");
        var method = Find(source, "Repro.Order.Add");

        Assert.Equal(["xml_doc", "xml_doc", "xml_doc"], type.Select(r => r.ReferenceKind));
        Assert.Equal(["xml_doc"], method.Select(r => r.ReferenceKind));
        Assert.All(type, r => Assert.DoesNotContain("class OrderFactory", r.Snippet, StringComparison.Ordinal));
    }

    /// <summary>As <see cref="Find"/>, for a source that must compile: a broken sample would prove nothing.</summary>
    private static IReadOnlyList<SymbolReference> FindInValidCode(string source, string symbol)
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Sample.cs", source));
        Assert.Empty(loaded.Compilations.Values.Single().GetDiagnostics()
            .Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));
        var metadata = new MetadataSymbolResolver(loaded, resolver);
        return FindReferencesLogic.Execute(loaded, resolver, metadata, symbol).References;
    }

    /// <summary>1-based line of the only line of <paramref name="source"/> that contains <paramref name="text"/>.</summary>
    private static int LineOf(string source, string text)
        => Assert.Single(source.Split('\n').Index(), l => l.Item.Contains(text, StringComparison.Ordinal)).Index + 1;

    [Theory]
    [InlineData("Order", "Demo.Order")]
    [InlineData("Order.Order(int)", "Demo.Order..ctor")]
    [InlineData("Order.Total", "Demo.Order.Total")]
    [InlineData("Order.Add(int)", "Demo.Order.Add")]
    [InlineData("Order.Count", "Demo.Order.Count")]
    [InlineData("Order.Changed", "Demo.Order.Changed")]
    [InlineData("State.Open", "Demo.State.Open")]
    [InlineData("Box{T}", "Demo.Box")]
    [InlineData("Box{T}.Put(T)", "Demo.Box.Put")]
    // These crefs name their member with a keyword, or an operator token, and not with a name.
    [InlineData("Order.this[int]", "Demo.Order.this[]")]
    [InlineData("Order.operator +(Order, Order)", "M:Demo.Order.op_Addition(Demo.Order,Demo.Order)")]
    // A keyword type in the signature of a cref is a reference to System.Int32.
    [InlineData("Order.Add(int)", "System.Int32")]
    public void Cref_IsXmlDoc_WithItsTagAsTheSnippet(string cref, string symbol)
    {
        var source = $$"""
            namespace Demo;

            /// <summary>See <see cref="{{cref}}"/> for more.</summary>
            public static class Docs { }

            public enum State { Open }

            public class Box<T> { public void Put(T item) { } }

            public class Order
            {
                public int Count;
                public Order(int total) { Total = total; }
                public event System.Action Changed { add { } remove { } }
                public int Total { get; set; }
                public int this[int i] => i;
                public void Add(int line) { }
                public static Order operator +(Order a, Order b) => a;
            }
            """;

        var inComment = FindInValidCode(source, symbol).Where(r => r.Line == LineOf(source, "///")).ToList();

        var reference = Assert.Single(inComment);
        Assert.Equal("xml_doc", reference.ReferenceKind);
        Assert.Equal($"<see cref=\"{cref}\"/>", reference.Snippet);
    }

    [Fact]
    public void Cref_ToAnIndexerWithoutItsType_IsXmlDoc()
    {
        const string source = """
            public class Order
            {
                public int this[int i] => i;

                /// <summary>Same as <see cref="this[int]"/>.</summary>
                public int At(int i) => i;
            }
            """;

        var reference = Assert.Single(FindInValidCode(source, "Order.this[]"));

        Assert.Equal("xml_doc", reference.ReferenceKind);
        Assert.Equal("<see cref=\"this[int]\"/>", reference.Snippet);
    }

    [Theory]
    [InlineData("<seealso cref=\"OrderException\"/>", "<seealso cref=\"OrderException\"/>")]
    [InlineData("<inheritdoc cref=\"OrderException\"/>", "<inheritdoc cref=\"OrderException\"/>")]
    [InlineData("<exception cref=\"OrderException\">The order is closed.</exception>", "<exception cref=\"OrderException\">")]
    [InlineData("<summary><see cref=\"OrderException\">this error</see></summary>", "<see cref=\"OrderException\">")]
    public void Cref_InEveryTag_IsXmlDoc_WithThatTagAsTheSnippet(string comment, string snippet)
    {
        var source = $$"""
            public class OrderException : System.Exception { }

            public class Order
            {
                /// {{comment}}
                public void Close() { }
            }
            """;

        var reference = Assert.Single(FindInValidCode(source, "OrderException"));

        Assert.Equal("xml_doc", reference.ReferenceKind);
        Assert.Equal(snippet, reference.Snippet);
    }

    [Fact]
    public void Cref_InADelimitedComment_IsXmlDoc()
    {
        const string source = """
            /**
             * <summary>Calls <see cref="Order.Clear"/>.</summary>
             */
            public static class Docs { }

            public class Order { public void Clear() { } }
            """;

        var reference = Assert.Single(FindInValidCode(source, "Order.Clear"));

        Assert.Equal("xml_doc", reference.ReferenceKind);
        Assert.Equal("<see cref=\"Order.Clear\"/>", reference.Snippet);
    }

    [Fact]
    public void Cref_OnALocalFunction_ShowsTheComment_AndTheCallShowsTheCode()
    {
        // The comment belongs to a statement here, so the statement around the cref is the local function's code.
        const string source = """
            public class Order
            {
                public void Clear() { }
                public int this[int i] => i;

                public static void Run(Order order)
                {
                    /// <summary>Calls <see cref="Clear"/> and <see cref="this[int]"/>.</summary>
                    void Local() { order.Clear(); }
                    Local();
                }
            }
            """;

        var method = FindInValidCode(source, "Order.Clear").OrderBy(r => r.Line).ToList();
        var indexer = Assert.Single(FindInValidCode(source, "Order.this[]"));

        Assert.Equal(["xml_doc", "invocation"], method.Select(r => r.ReferenceKind));
        Assert.Equal(["<see cref=\"Clear\"/>", "order.Clear();"], method.Select(r => r.Snippet));
        Assert.Equal("xml_doc", indexer.ReferenceKind);
        Assert.Equal("<see cref=\"this[int]\"/>", indexer.Snippet);
    }

    [Fact]
    public void Cref_ToAGenericInterfaceMember_FollowsTheInterfaceFilter()
    {
        // The interface filter now gets the node inside the comment. IShelf{T}.Put is the definition, which a
        // NumberShelf implements. The other two crefs name IShelf<string>.Put, which it can't be behind, as for a call.
        const string source = """
            using StringShelf = IShelf<string>;

            /// <summary>Like <see cref="IShelf{T}.Put(T)"/>.</summary>
            /// <remarks>Unlike <see cref="StringShelf.Put(string)"/>.</remarks>
            /// <remarks>Unlike <see cref="IShelf{string}.Put(string)"/>.</remarks>
            public static class Docs
            {
                public static void Call(IShelf<string> shelf) { shelf.Put("x"); }
            }

            public interface IShelf<T> { void Put(T item); }

            public class NumberShelf : IShelf<int> { public void Put(int item) { } }
            """;

        var reference = Assert.Single(FindInValidCode(source, "NumberShelf.Put"));
        var ofTheInterface = FindInValidCode(source, "IShelf.Put").OrderBy(r => r.Line).Select(r => r.ReferenceKind);

        Assert.Equal("xml_doc", reference.ReferenceKind);
        Assert.Equal("<see cref=\"IShelf{T}.Put(T)\"/>", reference.Snippet);
        // The crefs and the call do bind: the interface member itself has all four.
        Assert.Equal(["xml_doc", "xml_doc", "xml_doc", "invocation"], ofTheInterface);
    }

    [Fact]
    public void CodeBesideADocComment_KeepsItsKindAndSnippet()
    {
        const string source = """
            public class Order
            {
                public Order() { }

                /// <summary>Creates an order.</summary>
                public static string Name() { return nameof(Order); }

                /// <summary>Creates an order.</summary>
                public static Order Create() { return new(); }

                /// <summary>Creates an order.</summary>
                public static object Copy() { return new Order(); }
            }
            """;

        var references = FindInValidCode(source, "Order").OrderBy(r => r.Line).ThenBy(r => r.Column).ToList();

        Assert.Equal(
            [
                ("nameof", "return nameof(Order);"),
                ("declaration", "public static Order Create() { return new(); }"),
                ("object_creation", "return new();"),
                ("object_creation", "return new Order();"),
            ],
            references.Select(r => (r.ReferenceKind, r.Snippet)));
    }

    [Fact]
    public void ParamTag_OfAPositionalRecordProperty_IsXmlDoc()
    {
        // Not a cref: for a positional property, SymbolFinder also returns the name in the parameter's tag.
        const string source = """
            /// <param name="Total">The total.</param>
            public record Order(int Total)
            {
                public int Twice => Total * 2;
            }
            """;

        var references = FindInValidCode(source, "Order.Total").OrderBy(r => r.Line).ToList();

        Assert.Equal(["xml_doc", "read"], references.Select(r => r.ReferenceKind));
        Assert.Equal("<param name=\"Total\">", references[0].Snippet);
    }

    [Fact]
    public void ReferenceRightAfterADocComment_IsNotXmlDoc()
    {
        // The comment is leading trivia of the referenced name itself, so the lookup must not step into it.
        const string source = """
            public class Order { }

            public class Basket
            {
                /// <summary>The last <see cref="Order"/>.</summary>
                Order _last = new Order();
            }
            """;

        var references = FindInValidCode(source, "Order").OrderBy(r => r.Line).ThenBy(r => r.Column).ToList();

        Assert.Equal(
            [
                ("xml_doc", "<see cref=\"Order\"/>"),
                ("declaration", "Order _last = new Order()"),
                ("object_creation", "new Order()"),
            ],
            references.Select(r => (r.ReferenceKind, r.Snippet)));
    }
}
