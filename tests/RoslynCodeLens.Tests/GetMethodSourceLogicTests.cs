using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tests.Fixtures;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests;

public class GetMethodSourceLogicTests
{
    private const string DemoSource = """
        using System;
        namespace Demo;

        public class Widget
        {
            static Widget() { }
            public Widget(string name) { }

            /// <summary>Adds one.</summary>
            [Obsolete("use ComputeV2")]
            public int Compute(int value) => value + 1;
            public int Compute(int a, int b)
            {
                return a + b;
            }

            public string Name { get; set; } = "w";
            public int _count = 42;
            public event EventHandler? Changed;
        }

        public partial class Split { public partial void Run(); }
        public partial class Split { public partial void Run() { } }
        """;

    private static IReadOnlyList<MemberSourceInfo> Execute(params string[] symbols)
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Demo.cs", DemoSource));
        var metadata = new MetadataSymbolResolver(loaded, resolver);
        return GetMethodSourceLogic.Execute(resolver, metadata, symbols);
    }

    [Fact]
    public void XmlDocAndAttribute_IncludedInSource()
    {
        var items = Execute("Widget.Compute");

        var first = items[0];
        Assert.Equal("ok", first.Status);
        Assert.NotNull(first.Source);
        Assert.Contains("/// <summary>Adds one.</summary>", first.Source, StringComparison.Ordinal);
        Assert.Contains("[Obsolete(\"use ComputeV2\")]", first.Source, StringComparison.Ordinal);
        Assert.Contains("=> value + 1;", first.Source, StringComparison.Ordinal);

        // StartLine must point at the first line actually present in Source —
        // here the XML doc line, not the method's first token.
        var lines = DemoSource.Split('\n');
        var xmlDocLine = Array.FindIndex(lines,
            l => l.Contains("/// <summary>Adds one.</summary>", StringComparison.Ordinal)) + 1;
        Assert.True(xmlDocLine > 0, "XML doc line not found in DemoSource");
        Assert.Equal(xmlDocLine, first.StartLine);
    }

    [Fact]
    public void OverloadGroup_ExpandsToAdjacentItems()
    {
        var items = Execute("Widget.Compute");

        Assert.Equal(2, items.Count);
        Assert.All(items, i => Assert.Equal("ok", i.Status));
        Assert.All(items, i => Assert.Equal("method", i.Kind));
        Assert.Contains("int a, int b", items[1].Source, StringComparison.Ordinal);
    }

    [Fact]
    public void Property_ReturnsWholeDeclaration()
    {
        var item = Assert.Single(Execute("Widget.Name"));

        Assert.Equal("ok", item.Status);
        Assert.Equal("property", item.Kind);
        Assert.Contains("{ get; set; }", item.Source, StringComparison.Ordinal);
    }

    [Fact]
    public void Field_ReturnsDeclarationStatement()
    {
        var item = Assert.Single(Execute("Widget._count"));

        Assert.Equal("ok", item.Status);
        Assert.Equal("field", item.Kind);
        Assert.Contains("public int _count = 42;", item.Source, StringComparison.Ordinal);
    }

    [Fact]
    public void Event_Returns()
    {
        var item = Assert.Single(Execute("Widget.Changed"));

        Assert.Equal("ok", item.Status);
        Assert.Equal("event", item.Kind);
        Assert.Contains("event EventHandler? Changed;", item.Source, StringComparison.Ordinal);
    }

    [Fact]
    public void CtorRequestForm_ReturnsInstanceAndStatic()
    {
        var items = Execute("Widget.Widget");

        Assert.Equal(2, items.Count);
        Assert.All(items, i => Assert.Equal("ok", i.Status));
        Assert.All(items, i => Assert.Equal("constructor", i.Kind));
        Assert.Contains(items, i => i.Source!.Contains("string name", StringComparison.Ordinal));
        Assert.Contains(items, i => i.Source!.Contains("static Widget()", StringComparison.Ordinal));
    }

    [Fact]
    public void CtorRequest_AmbiguousAcrossNamespaces_SingleAmbiguousItem()
    {
        const string firstSource = """
            namespace First;
            public class Dup { public Dup(int x) { } }
            """;
        const string secondSource = """
            namespace Second;
            public class Dup { public Dup(string s) { } }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(
            ("First.cs", firstSource), ("Second.cs", secondSource));
        var metadata = new MetadataSymbolResolver(loaded, resolver);

        var item = Assert.Single(GetMethodSourceLogic.Execute(resolver, metadata, ["Dup.Dup"]));

        Assert.Equal("ambiguous", item.Status);
        Assert.Null(item.Source);
        Assert.NotNull(item.Candidates);
        Assert.Equal(2, item.Candidates!.Count);
        Assert.Equal(["First.Dup.Dup", "Second.Dup.Dup"], item.Candidates.Order(StringComparer.Ordinal));
        Assert.Equal(["public Dup(int x) { }", "public Dup(string s) { }"],
            GetMethodSourceLogic.Execute(resolver, metadata, item.Candidates).Select(i => i.Source).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void CtorRequest_MetadataType_SingleMetadataItem()
    {
        var item = Assert.Single(Execute("System.Text.StringBuilder.StringBuilder"));

        Assert.Equal("metadata", item.Status);
        Assert.Equal("constructor", item.Kind);
        Assert.Null(item.Source);
        Assert.NotNull(item.Note);
    }

    [Fact]
    public void CtorRequest_ImplicitCtorsOnly_NotFoundWithNote()
    {
        const string source = """
            namespace Plainville;
            public class Plain { public void M() { } }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(("Plain.cs", source));
        var metadata = new MetadataSymbolResolver(loaded, resolver);

        var item = Assert.Single(GetMethodSourceLogic.Execute(resolver, metadata, ["Plain.Plain"]));

        Assert.Equal("notFound", item.Status);
        Assert.Null(item.Source);
        Assert.NotNull(item.Note);
        Assert.Contains("compiler-generated", item.Note, StringComparison.Ordinal);
    }

    [Fact]
    public void PartialMethod_OneItemPerPart()
    {
        var items = Execute("Split.Run");

        Assert.Equal(2, items.Count);
        Assert.All(items, i => Assert.Equal("ok", i.Status));
        Assert.NotEqual(items[0].Source, items[1].Source);
        Assert.Contains(items, i => i.Source!.Contains("Run();", StringComparison.Ordinal));
        Assert.Contains(items, i => i.Source!.Contains("Run() { }", StringComparison.Ordinal));
    }

    [Fact]
    public void PartialProperty_OneItemPerPart()
    {
        const string source = """
            public partial class PSplit
            {
                public partial int Value { get; set; }
            }
            public partial class PSplit
            {
                private int _v;
                public partial int Value { get => _v; set => _v = value; }
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(("PSplit.cs", source));
        var metadata = new MetadataSymbolResolver(loaded, resolver);

        var items = GetMethodSourceLogic.Execute(resolver, metadata, ["PSplit.Value"]);

        Assert.Equal(2, items.Count);
        Assert.All(items, i => Assert.Equal("ok", i.Status));
        Assert.All(items, i => Assert.Equal("property", i.Kind));
        Assert.Contains(items, i => i.Source!.Contains("{ get; set; }", StringComparison.Ordinal));
        Assert.Contains(items, i => i.Source!.Contains("get => _v", StringComparison.Ordinal));
    }

    [Fact]
    public void PartialEvent_OneItemPerPart()
    {
        const string source = """
            using System;
            public partial class ESplit
            {
                public partial event EventHandler? Changed;
            }
            public partial class ESplit
            {
                public partial event EventHandler? Changed { add { } remove { } }
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(("ESplit.cs", source));
        var metadata = new MetadataSymbolResolver(loaded, resolver);

        var items = GetMethodSourceLogic.Execute(resolver, metadata, ["ESplit.Changed"]);

        Assert.Equal(2, items.Count);
        Assert.All(items, i => Assert.Equal("ok", i.Status));
        Assert.All(items, i => Assert.Equal("event", i.Kind));
        Assert.Contains(items, i => i.Source!.Contains("Changed;", StringComparison.Ordinal));
        Assert.Contains(items, i => i.Source!.Contains("add { } remove { }", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Run", "Run();", "Run() { }")]
    [InlineData("Value", "{ get; set; }", "get => _v")]
    [InlineData("Changed", "Changed;", "add { } remove { }")]
    public void DeclarationReferences_ImplementationPart_ListsTheDefinitionFirst(
        string member, string definitionText, string implementationText)
    {
        // The resolver hands out the definition part, but a symbol reached another way can be the implementation part;
        // its parts must come out in the same order.
        const string source = """
            using System;
            public partial class Parts
            {
                public partial void Run();
                public partial int Value { get; set; }
                public partial event EventHandler? Changed;
            }
            public partial class Parts
            {
                private int _v;
                public partial void Run() { }
                public partial int Value { get => _v; set => _v = value; }
                public partial event EventHandler? Changed { add { } remove { } }
            }
            """;
        var (loaded, _) = RenameTestWorkspace.Create(("Parts.cs", source));
        var definition = loaded.Compilations.Values.Single().GetTypeByMetadataName("Parts")!.GetMembers(member).Single();
        var implementation = definition switch
        {
            IMethodSymbol m => (ISymbol)m.PartialImplementationPart!,
            IPropertySymbol p => p.PartialImplementationPart!,
            IEventSymbol e => e.PartialImplementationPart!,
            _ => throw new InvalidOperationException(member),
        };

        var refs = GetMethodSourceLogic.DeclarationReferences(implementation);

        Assert.Equal(2, refs.Count);
        Assert.Contains(definitionText, Declaration(refs[0]), StringComparison.Ordinal);
        Assert.Contains(implementationText, Declaration(refs[1]), StringComparison.Ordinal);

        // A field-like event's reference is its variable declarator; the declaration holds the ';'.
        static string Declaration(SyntaxReference reference)
            => reference.GetSyntax().FirstAncestorOrSelf<MemberDeclarationSyntax>()!.ToString();
    }

    [Fact]
    public void ExplicitInterfaceImplementation_ReachableByMemberName()
    {
        const string source = """
            using System;
            namespace Gadgets;
            public class Widget : IDisposable
            {
                void IDisposable.Dispose() { }
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(("Widget.cs", source));
        var metadata = new MetadataSymbolResolver(loaded, resolver);

        var items = GetMethodSourceLogic.Execute(resolver, metadata, ["Widget.Dispose"]);

        var item = Assert.Single(items);
        Assert.Equal("ok", item.Status);
        Assert.Equal("method", item.Kind);
        Assert.Contains(".Dispose()", item.Source, StringComparison.Ordinal);
    }

    [Fact]
    public void Ambiguous_ExplicitInterfaceImplementations_OffersTheMemberNameAsSelector()
    {
        // The full names A.Widget.System.IDisposable.Dispose and B.Widget.System.IDisposable.Dispose select nothing, but
        // the member name each was requested by selects it alone.
        var (loaded, resolver) = RenameTestWorkspace.Create(
            ("A.cs", "namespace A; public class Widget : System.IDisposable { void System.IDisposable.Dispose() { } }"),
            ("B.cs", "namespace B; public class Widget : System.IDisposable { void System.IDisposable.Dispose() => _ = 2; }"));
        var metadata = new MetadataSymbolResolver(loaded, resolver);

        var ambiguous = Assert.Single(GetMethodSourceLogic.Execute(resolver, metadata, ["Widget.Dispose"]));
        Assert.Equal("ambiguous", ambiguous.Status);
        Assert.Equal(["A.Widget.Dispose", "B.Widget.Dispose"], ambiguous.Candidates!.Order(StringComparer.Ordinal), StringComparer.Ordinal);
        var retry = Assert.Single(GetMethodSourceLogic.Execute(resolver, metadata, ["B.Widget.Dispose"]));
        Assert.Equal(("ok", "void System.IDisposable.Dispose() => _ = 2;"), (retry.Status, retry.Source));
    }

    [Fact]
    public void Indexer_ReachableViaBothRequestForms()
    {
        const string source = """
            namespace Storage;
            public class Box
            {
                public int this[int i] => i * 2;
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(("Box.cs", source));
        var metadata = new MetadataSymbolResolver(loaded, resolver);

        var items = GetMethodSourceLogic.Execute(resolver, metadata, ["Box.this", "Box.this[]"]);

        Assert.Equal(2, items.Count);
        Assert.All(items, i => Assert.Equal("ok", i.Status));
        Assert.All(items, i => Assert.Equal("indexer", i.Kind));
        Assert.All(items, i => Assert.Contains("this[int i]", i.Source, StringComparison.Ordinal));
        // Items echo the exact requested form.
        Assert.Equal("Box.this", items[0].RequestedSymbol);
        Assert.Equal("Box.this[]", items[1].RequestedSymbol);
    }

    [Fact]
    public void NotFound_PerItem()
    {
        var items = Execute("Widget.Nope", "Widget.Name");

        Assert.Equal(2, items.Count);
        Assert.Equal("Widget.Nope", items[0].RequestedSymbol);
        Assert.Equal("notFound", items[0].Status);
        Assert.Null(items[0].Source);
        Assert.Equal("Widget.Name", items[1].RequestedSymbol);
        Assert.Equal("ok", items[1].Status);
    }

    [Fact]
    public void Ambiguous_ListsCandidates()
    {
        const string firstSource = """
            namespace First;
            public class Dup { public void Go() { } }
            """;
        const string secondSource = """
            namespace Second;
            public class Dup { public void Go() { } }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(
            ("First.cs", firstSource), ("Second.cs", secondSource));
        var metadata = new MetadataSymbolResolver(loaded, resolver);

        var item = Assert.Single(GetMethodSourceLogic.Execute(resolver, metadata, ["Dup.Go"]));

        Assert.Equal("ambiguous", item.Status);
        Assert.Null(item.Source);
        Assert.NotNull(item.Candidates);
        Assert.Equal(2, item.Candidates!.Count);
    }

    private const string AlphaHelper = "namespace Duplicate; public class Helper { public int Common() => 1; }";
    private const string BetaHelper = "namespace Duplicate; public class Helper { public int Common() => 2; }";

    [Fact]
    public void FullNameDeclaredInTwoProjects_ReturnsTheSourceOfEach()
    {
        // No name selects one of two types that share a full name, so a read-only answer returns both rather than
        // an ambiguity the caller cannot resolve.
        var (loaded, resolver) = RenameTestWorkspace.Create(
            ("Alpha", [("Alpha/Helper.cs", AlphaHelper)]),
            ("Beta", [("Beta/Helper.cs", BetaHelper)]));
        var metadata = new MetadataSymbolResolver(loaded, resolver);

        var items = GetMethodSourceLogic.Execute(resolver, metadata, ["Duplicate.Helper.Common"]);

        Assert.Equal(
            [
                ("ok", "Alpha", "public int Common() => 1;"),
                ("ok", "Beta", "public int Common() => 2;"),
            ],
            items.Select(i => (i.Status, i.Project, i.Source)).Order());
    }

    [Fact]
    public void Ambiguous_FullNameDeclaredInTwoProjects_NamesTheProjectOfThoseCandidates()
    {
        // "Helper.Common" also matches Other.Helper, so the request stays ambiguous; only the two candidates that
        // share a full name need their project to be told apart.
        var (loaded, resolver) = RenameTestWorkspace.Create(
            ("Alpha", [("Alpha/Helper.cs", AlphaHelper), ("Alpha/Other.cs", "namespace Other; public class Helper { public int Common() => 3; }")]),
            ("Beta", [("Beta/Helper.cs", BetaHelper)]));
        var metadata = new MetadataSymbolResolver(loaded, resolver);

        var item = Assert.Single(GetMethodSourceLogic.Execute(resolver, metadata, ["Helper.Common"]));

        Assert.Equal("ambiguous", item.Status);
        Assert.Equal(
            ["Duplicate.Helper.Common() (project Alpha)", "Duplicate.Helper.Common() (project Beta)", "Other.Helper.Common"],
            item.Candidates!.Order(StringComparer.Ordinal),
            StringComparer.Ordinal);
    }

    [Fact]
    public void Ambiguous_LinkedFileCompiledIntoTwoNamespaces_IsNotAnsweredAsOneFullName()
    {
        // The linked file compiles into First in Alpha and into Third in Beta (as #if around the namespace would do), so
        // its declaration can be selected as Third.Helper.Common. Only Gamma's First.Helper shares the full name.
        var (loaded, resolver) = RenameTestWorkspace.Create(
            ("Alpha", [("Shared/Helper.cs", "namespace First; public class Helper { public int Common() => 1; }")]),
            ("Beta", [("Shared/Helper.cs", "namespace Third; public class Helper { public int Common() => 1; }")]),
            ("Gamma", [("Gamma/Helper.cs", "namespace First; public class Helper { public int Common() => 3; }")]));
        var metadata = new MetadataSymbolResolver(loaded, resolver);

        var item = Assert.Single(GetMethodSourceLogic.Execute(resolver, metadata, ["Helper.Common"]));

        Assert.Equal("ambiguous", item.Status);
        // The linked declaration is listed under the name only it has. First.Helper.Common would select it too, so
        // Gamma's candidate keeps its project label.
        Assert.Equal(
            ["First.Helper.Common() (project Gamma)", "Third.Helper.Common"],
            item.Candidates!.Order(StringComparer.Ordinal),
            StringComparer.Ordinal);
    }

    [Fact]
    public void Execute_TypeShadowsQualifiedMethod_OffersOnlyReusableSelectors()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(
            ("Alpha", [("Alpha.cs", "namespace Api; public class Helper { public int Common() => 1; }")]),
            ("Beta", [("Beta.cs", "namespace Other; public class Helper { public int Common() => 2; }")]),
            ("Gamma", [("Gamma.cs", "namespace Api.Helper; public class Common { }")]));
        var metadata = new MetadataSymbolResolver(loaded, resolver);

        var ambiguous = Assert.Single(GetMethodSourceLogic.Execute(resolver, metadata, ["Helper.Common"]));
        Assert.Equal(["Api.Helper.Common() (project Alpha)", "Other.Helper.Common"], ambiguous.Candidates);
        var retry = Assert.Single(GetMethodSourceLogic.Execute(resolver, metadata, [ambiguous.Candidates![1]]));
        Assert.Equal(("ok", "Beta", "public int Common() => 2;"), (retry.Status, retry.Project, retry.Source));
    }

    [Fact]
    public void Execute_TypeNameInConstructorForm_IsNotOfferedAsSelector()
    {
        // "Api.Widget.Widget" is the full name of Beta's type, but get_method_source reads that spelling as a request for
        // the constructor of Alpha's Api.Widget, so it cannot select Beta's type.
        var (loaded, resolver) = RenameTestWorkspace.Create(
            ("Alpha", [("Alpha.cs", "namespace Api; public class Widget { public Widget(int size) { } }")]),
            ("Beta", [("Beta.cs", "namespace Api.Widget; public class Widget { }")]));
        var metadata = new MetadataSymbolResolver(loaded, resolver);

        var ambiguous = Assert.Single(GetMethodSourceLogic.Execute(resolver, metadata, ["Widget"]));
        Assert.Equal("ambiguous", ambiguous.Status);
        Assert.Equal(["Api.Widget", "Api.Widget.Widget (project Beta)"], ambiguous.Candidates!.Order(StringComparer.Ordinal));
        var retry = Assert.Single(GetMethodSourceLogic.Execute(resolver, metadata, ["Api.Widget"]));
        Assert.Equal(("unsupportedKind", "Api.Widget"), (retry.Status, retry.Symbol));
    }

    [Fact]
    public void Execute_LinkedTypeWhoseNameInOneProjectIsConstructorForm_OffersTheTypeSelector()
    {
        // One linked declaration, compiled as Api.Widget.Widget in Alpha and as Api.Widget in Beta. A retry with
        // "Api.Widget.Widget" would find Beta's instance of the same type, but as a constructor request, so only
        // "Api.Widget" selects the type.
        const string shared = """
            #if NESTED
            namespace Api.Widget;
            #else
            namespace Api;
            #endif
            public class Widget { public Widget(int size) { } }
            """;
        var (loaded, resolver) = RenameTestWorkspace.WithPreprocessorSymbols(RenameTestWorkspace.Create(
            ("Alpha", [("Shared.cs", shared)]),
            ("Beta", [("Shared.cs", shared)]),
            ("Gamma", [("Gamma.cs", "namespace Other; public class Widget { }")])), "Alpha", "NESTED");
        var metadata = new MetadataSymbolResolver(loaded, resolver);

        var ambiguous = Assert.Single(GetMethodSourceLogic.Execute(resolver, metadata, ["Widget"]));
        Assert.Equal("ambiguous", ambiguous.Status);
        Assert.Equal(["Api.Widget", "Other.Widget"], ambiguous.Candidates!.Order(StringComparer.Ordinal));
        var retry = Assert.Single(GetMethodSourceLogic.Execute(resolver, metadata, ["Api.Widget"]));
        Assert.Equal(("unsupportedKind", "Api.Widget"), (retry.Status, retry.Symbol));
    }

    [Fact]
    public void CtorRequest_FullNameDeclaredInTwoProjects_ReturnsTheSourceOfEach()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(
            ("Alpha", [("Alpha/Helper.cs", "namespace Duplicate; public class Helper { public Helper() { } }")]),
            ("Beta", [("Beta/Helper.cs", "namespace Duplicate; public class Helper { public Helper(int a) { } }")]));
        var metadata = new MetadataSymbolResolver(loaded, resolver);

        var items = GetMethodSourceLogic.Execute(resolver, metadata, ["Duplicate.Helper.Helper"]);

        Assert.Equal(
            [
                ("ok", "Alpha", "public Helper() { }"),
                ("ok", "Beta", "public Helper(int a) { }"),
            ],
            items.Select(i => (i.Status, i.Project, i.Source)).Order());
    }

    [Fact]
    public void CtorRequest_Ambiguous_FullNameDeclaredInTwoProjects_NamesTheProjectOfThoseCandidates()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(
            ("Alpha", [
                ("Alpha/Helper.cs", "namespace Duplicate; public class Helper { public Helper() { } }"),
                ("Alpha/Other.cs", "namespace Other; public class Helper { public Helper() { } }")]),
            ("Beta", [("Beta/Helper.cs", "namespace Duplicate; public class Helper { public Helper(int a) { } }")]));
        var metadata = new MetadataSymbolResolver(loaded, resolver);

        var item = Assert.Single(GetMethodSourceLogic.Execute(resolver, metadata, ["Helper.Helper"]));

        Assert.Equal("ambiguous", item.Status);
        Assert.Equal(
            ["Duplicate.Helper (project Alpha)", "Duplicate.Helper (project Beta)", "Other.Helper.Helper"],
            item.Candidates!.Order(StringComparer.Ordinal),
            StringComparer.Ordinal);
    }

    [Fact]
    public void Execute_GeneratedConstructorsWithIdenticalPaths_ReturnsEachDeclaringProject()
    {
        const string part = "namespace Api; public partial class Widget { }";
        const string path = "Gen/Generator/Widget.g.cs";
        var (loaded, resolver) = RenameTestWorkspace.WithGeneratedTree(RenameTestWorkspace.Create(
            ("Alpha", [("Alpha.cs", part)]), ("Beta", [("Beta.cs", part)])),
            path, "namespace Api; partial class Widget { public Widget() { } }");

        var items = GetMethodSourceLogic.Execute(resolver, new MetadataSymbolResolver(loaded, resolver), ["Api.Widget.Widget"]);

        Assert.Equal([("Alpha", path, "public Widget() { }"), ("Beta", path, "public Widget() { }")],
            items.Select(i => (i.Project, i.File, i.Source)).Order());
    }

    [Fact]
    public void CtorRequest_LinkedFile_ReturnsTheSourceOfTheOneConstructor()
    {
        // The same file path in two projects stands for a file linked into both: one declaration compiled twice.
        // Like the member form, the answer carries that declaration once per compilation.
        const string widget = "namespace Shared; public class Widget { public Widget(int size) { } }";
        var (loaded, resolver) = RenameTestWorkspace.Create(
            ("Alpha", [("Shared/Widget.cs", widget)]),
            ("Beta", [("Shared/Widget.cs", widget)]));
        var metadata = new MetadataSymbolResolver(loaded, resolver);

        var items = GetMethodSourceLogic.Execute(resolver, metadata, ["Shared.Widget.Widget"]);

        Assert.Equal(
            [("Alpha", "ok", "Shared/Widget.cs", "public Widget(int size) { }"), ("Beta", "ok", "Shared/Widget.cs", "public Widget(int size) { }")],
            items.Select(i => (i.Project, i.Status, i.File, i.Source)).Order());
    }

    [Fact]
    public void Metadata_Status_OneItemPerRequest()
    {
        // String.Concat has ~16 overloads; a metadata-only logical group must
        // collapse to ONE item for the request, not one stub per overload.
        var item = Assert.Single(Execute("System.String.Concat"));

        Assert.Equal("metadata", item.Status);
        Assert.Null(item.Source);
        Assert.NotNull(item.Note);
    }

    [Fact]
    public void Metadata_Item_CarriesOrigin()
    {
        var item = Assert.Single(Execute("System.String.Concat"));

        Assert.NotNull(item.Origin);
        Assert.NotNull(item.Origin!.AssemblyName);
    }

    [Fact]
    public void MetadataType_ViaMetadataNameFallback_UnsupportedKind()
    {
        // The backtick metadata-name form misses the source index and resolves via
        // Compilation.GetTypeByMetadataName — a TYPE must not surface as a
        // kind='method' metadata item.
        var item = Assert.Single(Execute("System.Collections.Generic.List`1"));

        Assert.Equal("unsupportedKind", item.Status);
        Assert.Null(item.Kind);
        Assert.Null(item.Source);
        Assert.NotNull(item.Note);
    }

    [Fact]
    public void TypeName_UnsupportedKind()
    {
        var item = Assert.Single(Execute("Widget"));

        Assert.Equal("unsupportedKind", item.Status);
        Assert.Null(item.Source);
    }

    [Fact]
    public void EmptyInput_Throws()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Demo.cs", DemoSource));
        var metadata = new MetadataSymbolResolver(loaded, resolver);

        var ex = Assert.Throws<McpToolException>(
            () => GetMethodSourceLogic.Execute(resolver, metadata, []));
        Assert.Equal(ToolErrorCode.InvalidArgument, ex.Code);
    }

    [Fact]
    public void LineSpan_IsAccurate()
    {
        var item = Assert.Single(Execute("Widget.Name"));

        // 1-based line of the property declaration inside DemoSource.
        var lines = DemoSource.Split('\n');
        var propertyLine = Array.FindIndex(lines,
            l => l.Contains("public string Name", StringComparison.Ordinal)) + 1;
        Assert.True(propertyLine > 0, "property line not found in DemoSource");

        Assert.Equal("Demo.cs", item.File);
        // The emitted Source is exactly the single property line, so both ends of
        // the span must be that line.
        Assert.Equal(propertyLine, item.StartLine);
        Assert.Equal(propertyLine, item.EndLine);
    }
}
