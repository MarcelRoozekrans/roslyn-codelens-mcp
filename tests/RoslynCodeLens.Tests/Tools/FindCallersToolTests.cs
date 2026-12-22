using RoslynCodeLens;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tools;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests.Tools;

[Collection("TestSolution")]
public class FindCallersToolTests
{
    private readonly LoadedSolution _loaded;
    private readonly SymbolResolver _resolver;
    private readonly MetadataSymbolResolver _metadata;

    public FindCallersToolTests(TestSolutionFixture fixture)
    {
        _loaded = fixture.Loaded;
        _resolver = fixture.Resolver;
        _metadata = fixture.Metadata;
    }

    [Fact]
    public void FindCallers_ForMethod_ReturnsCallSites()
    {
        var results = FindCallersLogic.Execute(_loaded, _resolver, _metadata, "IGreeter.Greet").Callers;

        Assert.Contains(results, r => r.Caller.Contains("GreeterConsumer", StringComparison.Ordinal));
    }

    [Fact]
    public void FindCallers_MetadataExtensionMethod_FindsSourceInvocations()
    {
        var results = FindCallersLogic.Execute(
            _loaded, _resolver, _metadata,
            "Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddScoped").Callers;

        Assert.NotEmpty(results);
    }

    [Fact]
    public void FindCallers_InterfaceMethod_FindsCallersInReferencingProject()
    {
        // IGreeter.Greet is defined in TestLib; GreeterConsumer in TestLib2 calls it via the interface.
        // Without cross-compilation symbol normalisation, the interface dispatch check uses
        // reference-equality symbols, missing callers from other projects.
        var results = FindCallersLogic.Execute(_loaded, _resolver, _metadata, "IGreeter.Greet").Callers;

        Assert.Contains(results, r => r.File.Contains("TestLib2", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("CallerWidget.CallerWidget")]
    [InlineData("TestLib.CallerWidget.CallerWidget")]
    [InlineData("TestLib.CallerWidget..ctor")]
    public void FindCallers_Constructor_ReturnsCreationSitesOfEveryOverload(string symbol)
    {
        var results = FindCallersLogic.Execute(_loaded, _resolver, _metadata, symbol).Callers;

        Assert.Contains(results, r => IsCaller(r, "CallerWidgetFactory.Make", "new CallerWidget(1)"));
        Assert.Contains(results, r => IsCaller(r, "CallerWidgetFactory.MakeTargetTyped", "new(2)"));
        Assert.Contains(results, r => IsCaller(r, "CallerWidgetFactory.MakeFromLabel", "new CallerWidget(\"label\")"));
        // The `: this(label.Length)` initializer of the string overload calls the int overload.
        Assert.Contains(results, r => IsCaller(r, "CallerWidget..ctor", ": this(label.Length)"));
        Assert.Equal(4, results.Count(r => r.File.EndsWith("ConstructorCallerSamples.cs", StringComparison.Ordinal)));
    }

    private static bool IsCaller(CallerInfo info, string caller, string snippet)
        => string.Equals(info.Caller, caller, StringComparison.Ordinal)
           && string.Equals(info.Snippet, snippet, StringComparison.Ordinal);

    [Theory]
    [InlineData("TestLib.CallerBox<T>.CallerBox")]
    [InlineData("TestLib.CallerBox.CallerBox")]
    [InlineData("TestLib.CallerBox<T>..ctor")]
    [InlineData("CallerBox<T>.CallerBox")]
    [InlineData("CallerBox<Dictionary<string, int>>.CallerBox")]
    [InlineData("CallerBox<(int, int)>.CallerBox")]
    [InlineData("CallerBox<(int, int)>..ctor")]
    [InlineData("CallerBox<int[,]>.CallerBox")]
    [InlineData("CallerBox<int[,]>..ctor")]
    public void FindCallers_GenericTypeConstructor_ReturnsCreationSites(string symbol)
    {
        var result = FindCallersLogic.Execute(_loaded, _resolver, _metadata, symbol);

        Assert.True(result.Found);
        Assert.Contains(result.Callers, r => IsCaller(r, "CallerWidgetFactory.Box", "new CallerBox<int>(3)"));
    }

    [Fact]
    public void FindCallers_Constructor_IsFound()
    {
        var result = FindCallersLogic.Execute(_loaded, _resolver, _metadata, "TestLib.CallerWidget.CallerWidget");

        Assert.True(result.Found);
    }

    [Fact]
    public void FindCallers_MetadataConstructor_ReturnsSourceCreationSites()
    {
        var results = FindCallersLogic.Execute(
            _loaded, _resolver, _metadata, "System.Text.StringBuilder.StringBuilder").Callers;

        Assert.Contains(results, r => IsCaller(r, "CallerWidgetFactory.Describe", "new System.Text.StringBuilder(\"widget\")"));
    }

    [Fact]
    public void FindCallers_ConstructorByMetadataName_ReturnsCreationSites()
    {
        // The display-name index knows List<T>; only the metadata fallback reaches the List`1 spelling.
        var result = FindCallersLogic.Execute(_loaded, _resolver, _metadata, "System.Collections.Generic.List`1..ctor");

        Assert.True(result.Found);
        Assert.Contains(result.Callers, r => string.Equals(r.Snippet, "new List<Entry>()", StringComparison.Ordinal));
    }

    [Fact]
    public void FindCallers_MethodByMetadataName_IsFound()
    {
        var result = FindCallersLogic.Execute(_loaded, _resolver, _metadata, "System.Collections.Generic.List`1.Add");

        Assert.True(result.Found);
    }

    [Fact]
    public void FindCallers_MethodGroupReference_ReportsTheReference()
    {
        var results = FindCallersLogic.Execute(_loaded, _resolver, _metadata, "EventSubscriberSamples.OnClicked").Callers;

        Assert.Contains(results, r => IsCaller(r, "EventSubscriberSamples.SubscribeMethodGroup", "OnClicked"));
    }

    [Theory]
    [InlineData("..ctor")]
    [InlineData("CallerWidget")]
    [InlineData("TestLib.CallerBox>.CallerBox")]
    [InlineData("CallerBox<K, V>.CallerBox")]
    [InlineData("TestLib.CallerBox<K, V>.CallerBox")]
    [InlineData("TestLib.CallerWidget.NoSuchMethod")]
    [InlineData("NoSuchType.NoSuchMethod")]
    [InlineData("NoSuchType.NoSuchType")]
    public void FindCallers_UnknownName_IsReportedNotFound(string symbol)
    {
        var result = FindCallersLogic.Execute(_loaded, _resolver, _metadata, symbol);

        Assert.False(result.Found);
        Assert.Empty(result.Callers);
    }

    [Fact]
    public void FindCallers_GenericInterfaceImplementation_DropsCallsThroughAnotherConstruction()
    {
        var results = FindCallersLogic.Execute(_loaded, _resolver, _metadata, "TestLib.CallerBag.GetEnumerator").Callers;
        var samples = results
            .Where(r => r.File.EndsWith("GenericInterfaceCallerSamples.cs", StringComparison.Ordinal))
            .ToList();

        Assert.Contains(samples, r => string.Equals(r.Caller, "CallerBagUsers.SumBag", StringComparison.Ordinal));
        Assert.Contains(samples, r => string.Equals(r.Caller, "CallerBagUsers.CountInts", StringComparison.Ordinal));
        Assert.DoesNotContain(samples, r => string.Equals(r.Caller, "CallerBagUsers.CountSequence", StringComparison.Ordinal));
    }

    [Fact]
    public void FindCallers_Foreach_SnippetIsTheLoopHeader()
    {
        var results = FindCallersLogic.Execute(_loaded, _resolver, _metadata, "TestLib.CallerBag.GetEnumerator").Callers;

        var sumBag = Assert.Single(results, r => string.Equals(r.Caller, "CallerBagUsers.SumBag", StringComparison.Ordinal));
        Assert.Equal("foreach (var i in bag)", sumBag.Snippet);
    }

    [Fact]
    public void FindCallers_MethodWithoutCallers_IsFoundWithNoCallers()
    {
        var result = FindCallersLogic.Execute(_loaded, _resolver, _metadata, "OverloadSamples.Paint");

        Assert.True(result.Found);
        Assert.Empty(result.Callers);
    }

    [Fact]
    public void Sort_OrdersByFileThenLine()
    {
        var input = new List<CallerInfo>
        {
            new("Caller", "b.cs", 1, "x", "P"),
            new("Caller", "a.cs", 9, "x", "P"),
            new("Caller", "a.cs", 2, "x", "P"),
        };

        var sorted = FindCallersTool.Sort(input);

        Assert.Collection(sorted,
            c => { Assert.Equal("a.cs", c.File); Assert.Equal(2, c.Line); },
            c => { Assert.Equal("a.cs", c.File); Assert.Equal(9, c.Line); },
            c => { Assert.Equal("b.cs", c.File); Assert.Equal(1, c.Line); });
    }

    [Fact]
    public void BuildSummary_GroupsByProject()
    {
        var input = new List<CallerInfo>
        {
            new("Caller", "a.cs", 1, "x", "Foo"),
            new("Caller", "a.cs", 2, "x", "Foo"),
            new("Caller", "b.cs", 1, "x", "Bar"),
        };

        var summary = FindCallersTool.BuildSummary(new FindCallersResult(true, input));
        var json = System.Text.Json.JsonSerializer.Serialize(summary);

        Assert.Contains("\"Foo\":2", json, StringComparison.Ordinal);
        Assert.Contains("\"Bar\":1", json, StringComparison.Ordinal);
        Assert.Contains("\"status\":\"ok\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildResult_UnknownName_IsAnEmptyEnvelopeWithNotFoundStatus()
    {
        var result = FindCallersTool.BuildResult(
            FindCallersLogic.Execute(_loaded, _resolver, _metadata, "TestLib.CallerWidget.NoSuchMethod"), limit: 500);

        Assert.Empty(result.Items);
        Assert.Equal(0, result.TotalCount);
        Assert.Contains("\"status\":\"notFound\"", System.Text.Json.JsonSerializer.Serialize(result.Summary), StringComparison.Ordinal);
    }

    [Fact]
    public void BuildResult_Constructor_ReturnsSortedCreationSitesWithOkStatus()
    {
        var result = FindCallersTool.BuildResult(
            FindCallersLogic.Execute(_loaded, _resolver, _metadata, "TestLib.CallerWidget.CallerWidget"), limit: 2);

        Assert.True(result.Truncated);
        Assert.Equal(4, result.TotalCount);
        Assert.Equal(2, result.Items.Count);
        Assert.True(result.Items[0].Line < result.Items[1].Line);
        Assert.Contains("\"status\":\"ok\"", System.Text.Json.JsonSerializer.Serialize(result.Summary), StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSummary_NotFound_ReportsStatus()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(FindCallersTool.BuildSummary(FindCallersResult.NotFound));

        Assert.Contains("\"status\":\"notFound\"", json, StringComparison.Ordinal);
    }
}
