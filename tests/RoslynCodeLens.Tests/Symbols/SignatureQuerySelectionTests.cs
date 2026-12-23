using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tests.Fixtures;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests.Symbols;

/// <summary>
/// Requests that must select exactly the overload, constructor or member they describe: qualified parameter types,
/// by-value against by-reference overloads, constructors in find_references, and documentation ids of conversion
/// operators and members of generic types.
/// </summary>
public class SignatureQuerySelectionTests
{
    private const string Source = """
        namespace Demo.A { public class Item { } }
        namespace Demo.B { public class Item { } }

        namespace Demo
        {
            public static class Picker
            {
                public static void Take(Demo.A.Item item) { }
                public static void Take(Demo.B.Item item) { }
                public static void Put(int value) { }
                public static void Put(ref int value) { }
                public static void Only(ref int value) { }
                public static void Pair(ref int a, int b) { }
                public static void Pair(int a, ref int b) { }
                public static void Mixed(ref Demo.A.Item item, int count) { }
                public static void Mixed(Demo.B.Item item, ref int count) { }
                public static void Either(Demo.A.Item item) { }
                public static void Either(ref Demo.B.Item item) { }
            }

            public class Widget
            {
                public Widget(int size) { }
                public Widget(string name) { }
            }

            public class Unused
            {
                public Unused(int size) { }
            }

            public class Money
            {
                public static implicit operator int(Money m) => 0;
                public static implicit operator long(Money m) => 0;
            }

            public class Box
            {
                public void Run(int times) { }
            }

            public class Box<T>
            {
                public void Run(int times) { }
                public void Run(string label) { }
            }

            public static class Use
            {
                public static void Go()
                {
                    var size = 1;
                    Picker.Take(new Demo.A.Item());
                    Picker.Take(new Demo.B.Item());
                    Picker.Put(1);
                    Picker.Put(ref size);
                    var w = new Widget(7);
                    var n = new Widget("x");
                    int i = new Money();
                    new Box<int>().Run(2);
                    new Box().Run(3);
                    new Box<int>().Run("y");
                }
            }
        }
        """;

    private static (LoadedSolution Loaded, SymbolResolver Resolver, MetadataSymbolResolver Metadata) Create()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Demo.cs", Source));
        return (loaded, resolver, new MetadataSymbolResolver(loaded, resolver));
    }

    private static int LineOf(string text) =>
        Source.Split('\n').Select((line, index) => (line, index)).First(l => l.line.Contains(text, StringComparison.Ordinal)).index + 1;

    private static List<int> ReferenceLines(string symbol)
    {
        var (loaded, resolver, metadata) = Create();
        return FindReferencesLogic.Execute(loaded, resolver, metadata, symbol).References
            .Select(r => r.Line).Distinct().Order().ToList();
    }

    [Theory]
    [InlineData("Demo.Picker.Take(Demo.A.Item)", "new Demo.A.Item()")]
    [InlineData("Demo.Picker.Take(A.Item)", "new Demo.A.Item()")]
    [InlineData("Demo.Picker.Take(Demo.B.Item)", "new Demo.B.Item()")]
    public void QualifiedParameterType_SelectsOnlyThatOverload(string symbol, string callSite)
    {
        Assert.Equal([LineOf(callSite)], ReferenceLines(symbol));
    }

    [Fact]
    public void SimpleParameterTypeName_MatchesEveryOverloadItNames()
    {
        Assert.Equal(2, Create().Resolver.FindMethods("Demo.Picker.Take(Item)").Count);
    }

    [Fact]
    public void QualifiedParameterType_ThatEndsNoParameterType_MatchesNothing()
    {
        Assert.Empty(Create().Resolver.FindMethods("Demo.Picker.Take(C.Item)"));
    }

    [Fact]
    public void ParameterWithoutModifier_PrefersTheByValueOverload()
    {
        var method = Assert.Single(Create().Resolver.FindMethods("Demo.Picker.Put(int)"));

        Assert.Equal(RefKind.None, method.Parameters[0].RefKind);
    }

    [Fact]
    public void ParameterWithModifier_SelectsTheByReferenceOverload()
    {
        var method = Assert.Single(Create().Resolver.FindMethods("Demo.Picker.Put(ref int)"));

        Assert.Equal(RefKind.Ref, method.Parameters[0].RefKind);
    }

    [Fact]
    public void ParameterWithoutModifier_StillMatchesAByReferenceOnlyMethod()
    {
        Assert.Single(Create().Resolver.FindMethods("Demo.Picker.Only(int)"));
    }

    [Fact]
    public void ParametersWithoutModifiers_MatchingOverloadsThatDifferOnlyInRefKinds_AreAmbiguous()
    {
        var error = Assert.Throws<McpToolException>(() => Create().Resolver.FindMethods("Demo.Picker.Pair(int, int)"));

        Assert.Equal(ToolErrorCode.AmbiguousMatch, error.Code);
        Assert.Contains("Pair(ref int, int)", error.Message, StringComparison.Ordinal);
        Assert.Contains("Pair(int, ref int)", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RefKindRules_OnlyCompareOverloadsThatDifferInNothingElse()
    {
        var resolver = Create().Resolver;

        Assert.Equal(2, resolver.FindMethods("Demo.Picker.Mixed(Item, int)").Count);
        Assert.Equal(2, resolver.FindMethods("Demo.Picker.Either(Item)").Count);
    }

    [Theory]
    [InlineData("Demo.Picker.Pair(ref int, int)", 0)]
    [InlineData("Demo.Picker.Pair(int, ref int)", 1)]
    public void ParametersWithModifiers_SelectOneOfTheOverloadsThatDifferOnlyInRefKinds(string symbol, int refParameter)
    {
        var method = Assert.Single(Create().Resolver.FindMethods(symbol));

        Assert.Equal(RefKind.Ref, method.Parameters[refParameter].RefKind);
    }

    [Fact]
    public void TypesOfOneNameInTwoProjects_EachKeepTheOverloadTheRequestMatches()
    {
        // Each project declares its own Demo.Helper: one takes the value by value, the other only by reference.
        var (_, resolver) = RenameTestWorkspace.Create(
            ("First", [("Helper.cs", "namespace Demo; public class Helper { public void Run(int value) { } }")]),
            ("Second", [("Helper.cs", "namespace Demo; public class Helper { public void Run(ref int value) { } }")]));

        var methods = resolver.FindMethods("Demo.Helper.Run(int)");

        Assert.Equal(2, methods.Select(m => m.ContainingAssembly.Name).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void TypesOfOneNameInTwoProjects_WithDifferentRefLayouts_AreNotAmbiguous()
    {
        var (_, resolver) = RenameTestWorkspace.Create(
            ("First", [("Helper.cs", "namespace Demo; public class Helper { public void Run(ref int a, int b) { } }")]),
            ("Second", [("Helper.cs", "namespace Demo; public class Helper { public void Run(int a, ref int b) { } }")]));

        Assert.Equal(2, resolver.FindMethods("Demo.Helper.Run(int, int)").Count);
    }

    [Fact]
    public void GenericAndArrayParameters_StillGroupWithTheirByReferenceOverloads()
    {
        var (_, resolver) = RenameTestWorkspace.Create(("Lists.cs", """
            using System.Collections.Generic;
            namespace Demo;
            public static class Lists
            {
                public static void Fill(List<int> items) { }
                public static void Fill(ref List<int> items) { }
                public static void Copy<T>(T[] items) { }
                public static void Copy<T>(ref T[] items) { }
            }
            """));

        Assert.Equal(RefKind.None, Assert.Single(resolver.FindMethods("Demo.Lists.Fill(List<int>)")).Parameters[0].RefKind);
        Assert.Equal(RefKind.None, Assert.Single(resolver.FindMethods("Demo.Lists.Copy<T>(T[])")).Parameters[0].RefKind);
    }

    [Theory]
    [InlineData("Demo.Shapes.Nest(Outer<Item>.Inner<int>)")]
    [InlineData("Demo.Shapes.Flat(Outer<Item>.Plain)")]
    [InlineData("Demo.Shapes.Point(delegate*<Item, void>)")]
    public void OverloadsWhoseParameterTypesDifferOnlyInTheAssemblyOfANestedType_AreNotOneGroup(string symbol)
    {
        // Two assemblies each declare Lib.Item; each pair of overloads takes one of them inside a generic outer type or a
        // function pointer, so the parameter types differ although their names are the same.
        var resolver = ResolverWithTwoItemAssemblies("""
            extern alias one;
            extern alias two;
            namespace Demo
            {
                public class Outer<T> { public class Inner<U> { } public class Plain { } }

                public static unsafe class Shapes
                {
                    public static void Nest(Outer<one::Lib.Item>.Inner<int> value) { }
                    public static void Nest(ref Outer<two::Lib.Item>.Inner<int> value) { }
                    public static void Flat(Outer<one::Lib.Item>.Plain value) { }
                    public static void Flat(ref Outer<two::Lib.Item>.Plain value) { }
                    public static void Point(delegate*<one::Lib.Item, void> value) { }
                    public static void Point(ref delegate*<two::Lib.Item, void> value) { }
                }
            }
            """);

        Assert.Equal(2, resolver.FindMethods(symbol).Count);
    }

    private static SymbolResolver ResolverWithTwoItemAssemblies(string source)
    {
        var solution = new AdhocWorkspace().CurrentSolution;
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true);
        ProjectId AddProject(Solution current, string name, string text, out Solution updated, params ProjectReference[] references)
        {
            var id = ProjectId.CreateNewId();
            updated = current.AddProject(ProjectInfo.Create(id, VersionStamp.Create(), name, name, LanguageNames.CSharp,
                    filePath: $"{name}/{name}.csproj", compilationOptions: options)
                .WithMetadataReferences([TestReferences.CoreLib])
                .WithProjectReferences(references))
                .AddDocument(DocumentId.CreateNewId(id), $"{name}.cs", text, filePath: $"{name}/{name}.cs");
            return id;
        }

        var one = AddProject(solution, "One", "namespace Lib { public class Item { } }", out solution);
        var two = AddProject(solution, "Two", "namespace Lib { public class Item { } }", out solution);
        var three = AddProject(solution, "Three", source, out solution,
            new ProjectReference(one, aliases: ["one"]), new ProjectReference(two, aliases: ["two"]));

        var loaded = new LoadedSolution
        {
            Solution = solution,
            Compilations = new ConcurrentDictionary<ProjectId, Compilation>(new[] { one, two, three }.Select(
                id => KeyValuePair.Create(id, solution.GetProject(id)!.GetCompilationAsync().GetAwaiter().GetResult()!))),
        };
        Assert.Empty(loaded.Compilations[three].GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        return new SymbolResolver(loaded);
    }

    [Fact]
    public void FindCallers_ParameterWithoutModifier_ReportsOnlyTheByValueCall()
    {
        var (loaded, resolver, metadata) = Create();

        var callers = FindCallersLogic.Execute(loaded, resolver, metadata, "Demo.Picker.Put(int)").Callers;

        Assert.Equal([LineOf("Picker.Put(1)")], callers.Select(c => c.Line).ToList());
    }

    [Theory]
    [InlineData("Demo.Widget.Widget(int)")]
    [InlineData("Widget.Widget(int)")]
    [InlineData("M:Demo.Widget.#ctor(System.Int32)")]
    public void FindReferences_Constructor_FindsItsCreationSites(string symbol)
    {
        Assert.Equal([LineOf("new Widget(7)")], ReferenceLines(symbol));
    }

    [Fact]
    public void FindReferences_ConstructorWithoutSignature_FindsEveryOverload()
    {
        Assert.Equal([LineOf("new Widget(7)"), LineOf("new Widget(\"x\")")], ReferenceLines("Demo.Widget.Widget"));
    }

    [Fact]
    public void AnalyzeChangeImpact_UnusedConstructor_IsAnEmptyImpact()
    {
        var (loaded, resolver, metadata) = Create();

        var impact = AnalyzeChangeImpactLogic.Execute(loaded, resolver, metadata, "Demo.Unused.Unused(int)");

        Assert.NotNull(impact);
        Assert.Equal(0, impact.DirectReferenceCount);
        Assert.Equal(0, impact.CallerCount);
    }

    [Theory]
    [InlineData("M:Demo.Money.op_Implicit(Demo.Money)~System.Int32", SpecialType.System_Int32)]
    [InlineData("M:Demo.Money.op_Implicit(Demo.Money)~System.Int64", SpecialType.System_Int64)]
    public void ConversionOperatorDocumentationId_SelectsTheOperatorByReturnType(string symbol, SpecialType returnType)
    {
        var method = Assert.IsAssignableFrom<IMethodSymbol>(Assert.Single(Create().Resolver.FindMembers(symbol)));

        Assert.Equal(returnType, method.ReturnType.SpecialType);
    }

    [Fact]
    public void DocumentationId_MemberOfAGenericSourceType_IsFound()
    {
        var method = Assert.IsAssignableFrom<IMethodSymbol>(
            Assert.Single(Create().Resolver.FindMembers("M:Demo.Box`1.Run(System.Int32)")));

        Assert.Equal(SpecialType.System_Int32, method.Parameters[0].Type.SpecialType);
        Assert.Equal([LineOf("Run(2)")], ReferenceLines("M:Demo.Box`1.Run(System.Int32)"));
    }

    [Theory]
    [InlineData("M:Demo.Box`1.Run(System.Int32)", 1, "Run(2)")]
    [InlineData("M:Demo.Box.Run(System.Int32)", 0, "Run(3)")]
    public void DocumentationId_GenericAndNonGenericTypeOfOneName_SelectsByArity(string symbol, int arity, string callSite)
    {
        var method = Assert.IsAssignableFrom<IMethodSymbol>(Assert.Single(Create().Resolver.FindMembers(symbol)));

        Assert.Equal(arity, method.ContainingType.Arity);
        Assert.Equal([LineOf(callSite)], ReferenceLines(symbol));
    }

    [Theory]
    [InlineData("T:Demo.Box`1", 1)]
    [InlineData("T:Demo.Box", 0)]
    public void DocumentationId_TypeWithAGenericNamesake_SelectsByArity(string symbol, int arity)
    {
        var type = Assert.IsAssignableFrom<INamedTypeSymbol>(Assert.Single(Create().Resolver.FindSymbols(symbol)));

        Assert.Equal(arity, type.Arity);
    }

    [Fact]
    public void DocumentationId_GenericSourceType_IsFound()
    {
        var type = Assert.IsAssignableFrom<INamedTypeSymbol>(Assert.Single(Create().Resolver.FindSymbols("T:Demo.Box`1")));

        Assert.Equal(1, type.Arity);
    }

    [Theory]
    [InlineData("M:System.Collections.Generic.List`1.Add(`0)", "Add")]
    [InlineData("T:System.Collections.Generic.List`1", "List")]
    public void MetadataDocumentationId_KeepsTheArityForTheMetadataLookup(string symbol, string name)
    {
        var (_, _, metadata) = Create();

        Assert.Equal(name, metadata.Resolve(symbol)?.Symbol.Name);
    }

    [Fact]
    public void Parse_DocumentationId_SeparatesTheSourceAndMetadataNames()
    {
        var query = SignatureQuery.Parse("M:Demo.Box`1.Run``2(System.Int32)");

        Assert.Equal("Demo.Box.Run", query.Name);
        Assert.Equal("Demo.Box`1.Run", query.MetadataName);
    }

    [Fact]
    public async Task DetachedProject_KeepsItsIntermediateAssemblyPath()
    {
        var workspace = new AdhocWorkspace();
        var projectId = ProjectId.CreateNewId();
        var intermediate = Path.Combine(Path.GetTempPath(), "artifacts", "obj", "Demo", "debug", "Demo.dll");
        var project = workspace.AddProject(
            ProjectInfo.Create(projectId, VersionStamp.Create(), "Demo", "Demo", LanguageNames.CSharp)
                .WithCompilationOutputInfo(default(CompilationOutputInfo).WithAssemblyPath(intermediate))
                .WithDocuments([
                    DocumentInfo.Create(
                        DocumentId.CreateNewId(projectId), "Use.cs",
                        loader: TextLoader.From(TextAndVersion.Create(SourceText.From("class Use { }"), VersionStamp.Create()))),
                ]));

        var detached = await SolutionLoader.ToDetachedInfoAsync(project, loader: null);

        Assert.Equal(intermediate, detached.CompilationOutputInfo.AssemblyPath);
    }

    // Roslyn's declaration id writes the interface as IMap<...>, the compiler's id, which the server prints, as IMap{...}.
    [Theory]
    [InlineData("M:Demo.Map.Demo#IMap{System#Int32,System#String}#Get(System.Int32)")]
    [InlineData("M:Demo.Map.Demo#IMap<System#Int32,System#String>#Get(System.Int32)")]
    public void DocumentationId_OfAGenericInterfaceImplementation_SelectsIt(string id)
    {
        var (_, resolver) = RenameTestWorkspace.Create(("Map.cs", """
            namespace Demo;
            public interface IMap<K, V> { V Get(K key); }
            public class Map : IMap<int, string>, IMap<string, string>
            {
                string IMap<int, string>.Get(int key) => "";
                string IMap<string, string>.Get(string key) => "";
            }
            """));
        var methods = resolver.TypesBySimpleName["Map"].Single().GetMembers().OfType<IMethodSymbol>();

        var selected = Assert.Single(SignatureQuery.Parse(id).Select(methods));

        Assert.Equal(SpecialType.System_Int32, selected.Parameters.Single().Type.SpecialType);
    }
}
