using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using RoslynCodeLens.Models;
using RoslynCodeLens.Tests.Fixtures;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests.Tools;

/// <summary>
/// A bare statement that drops the result of a fluent call, one that returns the instance it was
/// called on, discards nothing and is not a <see cref="DisposableMisusePattern.DisposableDiscarded"/>.
/// The cases with source are in DisposableFixture/Fluent.cs; the ones without source call a
/// compiled image.
/// </summary>
[Collection("TestSolution")]
public class FindDisposableMisuseFluentTests
{
    private readonly LoadedSolution _loaded;
    private readonly SymbolResolver _resolver;

    public FindDisposableMisuseFluentTests(TestSolutionFixture fixture)
    {
        _loaded = fixture.Loaded;
        _resolver = fixture.Resolver;
    }

    // A "not reported" case passes on code that does not bind, so the fixture must compile.
    [Fact]
    public void FluentFixture_Compiles()
    {
        var fluentTrees = _loaded.Compilations.Values
            .SelectMany(c => c.SyntaxTrees.Select(tree => (Compilation: c, Tree: tree)))
            .Where(x => x.Tree.FilePath.EndsWith(Path.Combine("DisposableFixture", "Fluent.cs"), StringComparison.Ordinal))
            .ToList();

        Assert.NotEmpty(fluentTrees);
        Assert.Empty(fluentTrees
            .SelectMany(x => x.Compilation.GetSemanticModel(x.Tree).GetDiagnostics())
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.ToString()));
    }

    [Theory]
    [InlineData("FluentInstanceCall")]
    [InlineData("FluentExpressionBodiedCall")]
    [InlineData("FluentThroughParenthesesAndCasts")]
    [InlineData("FluentIgnoringNestedReturns")]
    [InlineData("FluentThroughConversion")]
    [InlineData("FluentExtensionCall")]
    [InlineData("FluentExtensionStaticForm")]
    [InlineData("FluentPartialMethod")]
    [InlineData("FluentChain")]
    [InlineData("FluentGenericExtension")]
    [InlineData("FluentOnParameter")]
    [InlineData("FluentOnField")]
    [InlineData("FluentOnStaticField")]
    [InlineData("FluentOnProperty")]
    [InlineData("FluentOnArrayElement")]
    [InlineData("FluentOnCapturedLocal")]
    [InlineData("FluentOnFieldOfField")]
    [InlineData("FluentOnPropertyOfField")]
    [InlineData("FluentOnListIndexer")]
    [InlineData("FluentOnIndexFromEnd")]
    [InlineData("FluentOnStaticProperty")]
    [InlineData("FluentOnRowIndexFromEnd")]
    public void SourceFluentCall_IsNotReported(string methodName)
    {
        var result = FindDisposableMisuseLogic.Execute(_loaded, _resolver);

        Assert.DoesNotContain(result.Violations, v => string.Equals(v.ContainingMethod, "FluentUse." + methodName, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("FluentOnThis")]
    [InlineData("FluentOnImplicitThis")]
    public void SourceFluentCallOnThis_IsNotReported(string methodName)
    {
        var result = FindDisposableMisuseLogic.Execute(_loaded, _resolver);

        Assert.DoesNotContain(result.Violations, v => string.Equals(v.ContainingMethod, "FluentWidget." + methodName, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("DiscardedNewWidget")]
    [InlineData("DiscardedWidgetFactory")]
    [InlineData("DiscardedCopy")]
    [InlineData("DiscardedMixedReturns")]
    [InlineData("DiscardedEnumerator")]
    [InlineData("DiscardedFreshFromExtension")]
    [InlineData("DiscardedOtherParameter")]
    [InlineData("DiscardedStaticPassThrough")]
    [InlineData("DiscardedFluentOnNewWidget")]
    [InlineData("DiscardedFluentOnFactory")]
    [InlineData("DiscardedFluentOnAwaited")]
    [InlineData("DiscardedFluentOnCoalesce")]
    [InlineData("DiscardedFluentOnConditional")]
    [InlineData("DiscardedFluentOnSwitch")]
    [InlineData("DiscardedFluentOnTypeParameterCreation")]
    [InlineData("DiscardedFluentOnFieldOfNewHolder")]
    [InlineData("DiscardedFluentOnPropertyOfAwaited")]
    [InlineData("DiscardedFluentOnElementOfNewArray")]
    [InlineData("DiscardedFluentOnIndexFromEndOfNewList")]
    [InlineData("DiscardedFluentOnRange")]
    public void DiscardOfAnInstanceTheCallMayCreate_IsStillReported(string methodName)
    {
        var result = FindDisposableMisuseLogic.Execute(_loaded, _resolver);

        var violation = Assert.Single(result.Violations, v => string.Equals(v.ContainingMethod, "FluentUse." + methodName, StringComparison.Ordinal));
        Assert.Equal(DisposableMisusePattern.DisposableDiscarded, violation.Pattern);
        Assert.Equal(DisposableMisuseSeverity.Error, violation.Severity);
    }

    [Fact]
    public void SourceFluentMethod_InAReferencedProject_IsNotReported()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(
            ("Lib", [("Widget.cs", """
                namespace Lib;
                public sealed class Widget : System.IDisposable
                {
                    public Widget WithSize(int size) => this;
                    public Widget Copy() => new Widget();
                    public void Dispose() { }
                }
                """)]),
            ("App", [("Use.cs", """
                namespace App;
                public class Use
                {
                    public void Fluent(Lib.Widget widget) { widget.WithSize(1); }
                    public void Copied(Lib.Widget widget) { widget.Copy(); }
                }
                """)]));

        var result = FindDisposableMisuseLogic.Execute(loaded, resolver);

        var violation = Assert.Single(result.Violations);
        Assert.Equal("Use.Copied", violation.ContainingMethod);
        Assert.Equal(DisposableMisusePattern.DisposableDiscarded, violation.Pattern);
    }

    [Theory]
    // The ICacheEntry.RegisterPostEvictionCallback shape: an extension returning its `this` type.
    [InlineData("ExtensionReturningItsThisType")]
    [InlineData("ExtensionReturningItsArgumentType")]
    [InlineData("GenericExtension")]
    [InlineData("InstanceMethodReturningItsReceiverType")]
    // The heuristic's known limit: a metadata method that returns a NEW instance of its receiver's
    // type looks the same as a fluent one, so its discard is missed.
    [InlineData("KnownMiss_InstanceMethodReturningNewOfItsReceiverType")]
    public void MetadataMethodReturningItsReceiverType_IsNotReported(string methodName)
    {
        var result = FindDisposableMisuseLogic.Execute(MetadataWorkspace.Value.Loaded, MetadataWorkspace.Value.Resolver);

        Assert.DoesNotContain(result.Violations, v => string.Equals(v.ContainingMethod, "Use." + methodName, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("StaticFactory")]
    [InlineData("ExtensionReturningAnotherType")]
    [InlineData("InstanceMethodReturningAnotherType")]
    [InlineData("FluentOnNewInstance")]
    public void MetadataMethodNotReturningItsReceiverType_IsStillReported(string methodName)
    {
        var result = FindDisposableMisuseLogic.Execute(MetadataWorkspace.Value.Loaded, MetadataWorkspace.Value.Resolver);

        var violation = Assert.Single(result.Violations, v => string.Equals(v.ContainingMethod, "Use." + methodName, StringComparison.Ordinal));
        Assert.Equal(DisposableMisusePattern.DisposableDiscarded, violation.Pattern);
    }

    private const string LibrarySource = """
        namespace Lib;

        public interface IEntry : System.IDisposable { }

        public sealed class Entry : IEntry
        {
            public Entry Touch() => this;
            public Entry Clone() => new Entry();
            public IEntry AsEntry() => this;
            public static Entry Open() => new Entry();
            public void Dispose() { }
        }

        public static class EntryExtensions
        {
            public static IEntry Register(this IEntry entry, int value) => entry;
            public static Entry Concrete(this IEntry entry) => (Entry)entry;
            public static T Tagged<T>(this T entry) where T : IEntry => entry;
        }
        """;

    private const string ConsumerSource = """
        using Lib;

        namespace App;

        public class Use
        {
            public void ExtensionReturningItsThisType(Lib.IEntry entry) { entry.Register(1); }
            public void ExtensionReturningItsArgumentType(Lib.Entry entry) { entry.Concrete(); }
            public void GenericExtension(Lib.Entry entry) { entry.Tagged(); }
            public void InstanceMethodReturningItsReceiverType(Lib.Entry entry) { entry.Touch(); }
            public void KnownMiss_InstanceMethodReturningNewOfItsReceiverType(Lib.Entry entry) { entry.Clone(); }

            public void StaticFactory() { Lib.Entry.Open(); }
            public void ExtensionReturningAnotherType(Lib.IEntry entry) { entry.Concrete(); }
            public void InstanceMethodReturningAnotherType(Lib.Entry entry) { entry.AsEntry(); }
            public void FluentOnNewInstance() { new Lib.Entry().Touch(); }
        }
        """;

    // The library is seen only as a compiled image, so its methods have no source.
    private static readonly Lazy<(LoadedSolution Loaded, SymbolResolver Resolver)> MetadataWorkspace =
        new(CreateMetadataWorkspace);

    private static (LoadedSolution Loaded, SymbolResolver Resolver) CreateMetadataWorkspace()
    {
        var corlib = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary);

        var library = CSharpCompilation.Create(
            "Lib", [CSharpSyntaxTree.ParseText(LibrarySource)], [corlib], options);
        using var stream = new MemoryStream();
        var emitted = library.Emit(stream);
        Assert.True(emitted.Success, string.Join("\n", emitted.Diagnostics.Select(d => d.ToString())));
        var libraryImage = MetadataReference.CreateFromImage(stream.ToArray());

        var appId = ProjectId.CreateNewId();
        var solution = new AdhocWorkspace().CurrentSolution
            .AddProject(ProjectInfo.Create(appId, VersionStamp.Create(), "App", "App",
                    LanguageNames.CSharp, compilationOptions: options)
                .WithMetadataReferences([corlib, libraryImage]))
            .AddDocument(DocumentId.CreateNewId(appId), "Use.cs", ConsumerSource, filePath: "Use.cs");

        var compilations = new ConcurrentDictionary<ProjectId, Compilation>();
        var compilation = solution.GetProject(appId)!.GetCompilationAsync().GetAwaiter().GetResult()!;
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        compilations[appId] = compilation;

        var loaded = new LoadedSolution { Solution = solution, Compilations = compilations };
        return (loaded, new SymbolResolver(loaded));
    }
}
