using RoslynCodeLens;
using RoslynCodeLens.Models;
using RoslynCodeLens.Tools;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests.Tools;

[Collection("TestSolution")]
public class FindUnusedSymbolsToolTests
{
    private readonly LoadedSolution _loaded;
    private readonly SymbolResolver _resolver;

    public FindUnusedSymbolsToolTests(TestSolutionFixture fixture)
    {
        _loaded = fixture.Loaded;
        _resolver = fixture.Resolver;
    }

    [Fact]
    public void FindUnusedSymbols_ReturnsResults()
    {
        var (items, _) = FindUnusedSymbolsLogic.Execute(_loaded, _resolver, null, false);
        Assert.NotNull(items);
    }

    [Fact]
    public void FindUnusedSymbols_ProjectFilter_FiltersResults()
    {
        var (items, _) = FindUnusedSymbolsLogic.Execute(_loaded, _resolver, "TestLib", false);
        Assert.All(items, r => Assert.Contains("TestLib", r.Project, StringComparison.Ordinal));
    }

    [Fact]
    public void Sort_OrdersByProjectThenFile()
    {
        var input = new List<UnusedSymbolInfo>
        {
            new("X", "Class",  "z.cs", 1, "Bar"),
            new("X", "Class",  "b.cs", 1, "Foo"),
            new("X", "Method", "a.cs", 9, "Foo"),
        };

        var sorted = FindUnusedSymbolsTool.Sort(input);

        Assert.Collection(sorted,
            u => Assert.Equal("Bar", u.Project),
            u => { Assert.Equal("Foo", u.Project); Assert.Equal("a.cs", u.File); },
            u => { Assert.Equal("Foo", u.Project); Assert.Equal("b.cs", u.File); });
    }

    [Fact]
    public void FindUnusedSymbols_TypeUsedFromAnotherProject_IsNotReportedAsUnused()
    {
        // ICrossProjectOnly is defined in TestLib but has no implementations or usages
        // within TestLib itself — it is only implemented by CrossProjectGreeter in TestLib2.
        // Without cross-compilation symbol normalisation, that cross-project usage is not
        // matched in the referenced-symbol set, causing ICrossProjectOnly to be incorrectly
        // reported as unused.
        var (items, _) = FindUnusedSymbolsLogic.Execute(_loaded, _resolver, "TestLib", false);

        Assert.DoesNotContain(items, i => i.SymbolName.Contains("ICrossProjectOnly", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("TestLib.Square.Area")]
    [InlineData("TestLib.Square.Scale")]
    [InlineData("TestLib.Square.Changed")]
    public void FindUnusedSymbols_ImplicitInterfaceImplementation_IsNotReported(string symbolName)
    {
        // Every call site binds to IShape's member, so Square's members are only reached through the interface.
        var (items, _) = FindUnusedSymbolsLogic.Execute(_loaded, _resolver, "TestLib", false);

        Assert.DoesNotContain(items, i => string.Equals(i.SymbolName, symbolName, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("TestLib.SquareResource.Dispose")]
    [InlineData("TestLib.SquareResourceBase.Dispose")]
    [InlineData("TestLib.GenericSquareResourceBase<T>.Dispose")]
    public void FindUnusedSymbols_ImplementationOfMetadataInterface_IsNotReported(string symbolName)
    {
        // SquareResourceBase and its generic counterpart declare Dispose, but only their derived types declare IDisposable.
        var (items, _) = FindUnusedSymbolsLogic.Execute(_loaded, _resolver, "TestLib", false);

        Assert.DoesNotContain(items, i => string.Equals(i.SymbolName, symbolName, StringComparison.Ordinal));
    }

    [Fact]
    public void FindUnusedSymbols_StaticOverloadMatchingAConstructedImplementation_IsStillReported()
    {
        // SquareSinkBase<int>.Accept(int) implements ISquareSink<int>.Accept and has the same parameter list
        // as the static SquareSinkBase<T>.Accept(int), which implements nothing and is never called.
        var (items, _) = FindUnusedSymbolsLogic.Execute(_loaded, _resolver, "TestLib", false);

        var accept = Assert.Single(items, i => string.Equals(i.SymbolName, "TestLib.SquareSinkBase<T>.Accept", StringComparison.Ordinal));
        Assert.Contains("static", File.ReadAllLines(accept.File)[accept.Line - 1], StringComparison.Ordinal);
    }

    [Fact]
    public void FindUnusedSymbols_OverrideProperty_IsNotReported()
    {
        var (items, _) = FindUnusedSymbolsLogic.Execute(_loaded, _resolver, "TestLib", false);

        Assert.DoesNotContain(items, i => string.Equals(i.SymbolName, "TestLib.DerivedSquareResource.Label", StringComparison.Ordinal));
    }

    [Fact]
    public void FindUnusedSymbols_MemberOutsideTheInterface_IsStillReported()
    {
        var (items, _) = FindUnusedSymbolsLogic.Execute(_loaded, _resolver, "TestLib", false);

        Assert.Contains(items, i => string.Equals(i.SymbolName, "TestLib.Square.NotPartOfTheShapeContract", StringComparison.Ordinal));
    }

    [Fact]
    public void BuildSummary_GroupsByKind()
    {
        var input = new List<UnusedSymbolInfo>
        {
            new("X", "Class",  "a.cs", 1, "P"),
            new("Y", "Class",  "a.cs", 2, "P"),
            new("Z", "Method", "a.cs", 3, "P"),
        };

        var summary = FindUnusedSymbolsTool.BuildSummary(input, EmptyCounts());
        var json = System.Text.Json.JsonSerializer.Serialize(summary);

        Assert.Contains("\"Class\":2", json, StringComparison.Ordinal);
        Assert.Contains("\"Method\":1", json, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSummary_IncludesFilteredOutWithAllReasonKeys()
    {
        var items = new List<UnusedSymbolInfo>
        {
            new("X", "Class", "a.cs", 1, "P"),
        };
        var filteredCounts = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["testMethod"] = 5,
            ["testContainer"] = 2,
            ["mcpTool"] = 8,
            ["generated"] = 0,
            ["composition"] = 0,
            ["interop"] = 0,
            ["benchmark"] = 3,
        };

        var summary = FindUnusedSymbolsTool.BuildSummary(items, filteredCounts);
        var json = System.Text.Json.JsonSerializer.Serialize(summary);

        Assert.Contains("\"Class\":1", json, StringComparison.Ordinal);
        Assert.Contains("\"testMethod\":5", json, StringComparison.Ordinal);
        Assert.Contains("\"testContainer\":2", json, StringComparison.Ordinal);
        Assert.Contains("\"mcpTool\":8", json, StringComparison.Ordinal);
        Assert.Contains("\"generated\":0", json, StringComparison.Ordinal);
        Assert.Contains("\"composition\":0", json, StringComparison.Ordinal);
        Assert.Contains("\"interop\":0", json, StringComparison.Ordinal);
        Assert.Contains("\"benchmark\":3", json, StringComparison.Ordinal);
    }

    [Fact]
    public void FilteredOut_IncludesXUnitFixtureTestMethods()
    {
        // XUnitFixture has [Fact]-annotated methods. None should appear in items;
        // they should be counted under filteredOut.testMethod or testContainer.
        var (items, counts) = FindUnusedSymbolsLogic.Execute(_loaded, _resolver, "XUnitFixture", false);

        var fixtureItems = items.Where(i => i.Project == "XUnitFixture").ToList();
        Assert.True(
            fixtureItems.All(i => !i.SymbolName.Contains("Test", StringComparison.Ordinal)),
            $"XUnitFixture test methods leaked into unused list: {string.Join(",", fixtureItems.Select(i => i.SymbolName))}");

        var totalFiltered = counts["testMethod"] + counts["testContainer"];
        Assert.True(totalFiltered > 0,
            $"Expected test-related filtering, got counts={string.Join(",", counts.Select(kv => $"{kv.Key}={kv.Value}"))}");
    }

    [Fact]
    public void FilteredOut_FixtureProject_HasGeneratedCount()
    {
        var (_, counts) = FindUnusedSymbolsLogic.Execute(_loaded, _resolver, "TestLib", false);
        Assert.True(counts["generated"] >= 1, "Expected GeneratedClass / GeneratedMember to be filtered");
    }

    [Fact]
    public void FilteredOut_FixtureProject_HasCompositionCount()
    {
        var (_, counts) = FindUnusedSymbolsLogic.Execute(_loaded, _resolver, "TestLib", false);
        Assert.True(counts["composition"] >= 1, "Expected ExportedService / ImportHost to be filtered");
    }

    [Fact]
    public void FilteredOut_FixtureProject_HasInteropCount()
    {
        var (_, counts) = FindUnusedSymbolsLogic.Execute(_loaded, _resolver, "TestLib", false);
        Assert.True(counts["interop"] >= 1, "Expected InteropStruct fields to be filtered");
    }

    [Fact]
    public void GeneratedClass_DoesNotAppearAsUnused()
    {
        var (items, _) = FindUnusedSymbolsLogic.Execute(_loaded, _resolver, "TestLib", false);
        Assert.DoesNotContain(items,
            i => i.SymbolName.Contains("GeneratedClass", StringComparison.Ordinal));
    }

    [Fact]
    public void McpToolExecuteMethods_NeverFlaggedUnused()
    {
        var (items, counts) = FindUnusedSymbolsLogic.Execute(_loaded, _resolver, "TestLib", false);

        Assert.DoesNotContain(items,
            i => i.SymbolName.Contains("SyntheticMcpTool", StringComparison.Ordinal));
        Assert.DoesNotContain(items,
            i => i.SymbolName.EndsWith(".Execute", StringComparison.Ordinal)
              && i.SymbolName.Contains("Synthetic", StringComparison.Ordinal));

        Assert.True(counts["mcpTool"] >= 1, "Expected SyntheticMcpTool to be filtered");
    }

    [Theory]
    [InlineData("SyntheticBenchmarks.Size")]
    [InlineData("SyntheticBenchmarks.Flag")]
    [InlineData("SyntheticBenchmarks.FromNameofParams")]
    [InlineData("SyntheticBenchmarks.FromStringParams")]
    [InlineData("SyntheticBenchmarks.Setup")]
    [InlineData("SyntheticBenchmarks.Cleanup")]
    [InlineData("SyntheticBenchmarks.IterSetup")]
    [InlineData("SyntheticBenchmarks.IterCleanup")]
    [InlineData("SyntheticBenchmarks.Run")]
    [InlineData("SyntheticBenchmarks.WithArguments")]
    [InlineData("SyntheticBenchmarks.FromNameofArgs")]
    [InlineData("SyntheticBenchmarks.FromStringArgs")]
    [InlineData("SyntheticBenchmarks.FromOtherType")]
    [InlineData("DiscoveredBenchmarks.Discovered")]
    public void BenchmarkEntryPoints_NeverFlaggedUnused(string member)
    {
        var (items, _) = FindUnusedSymbolsLogic.Execute(_loaded, _resolver, "TestLib", false);
        Assert.DoesNotContain(items, i => string.Equals(i.SymbolName, "TestLib.FilterFixtures." + member, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("SyntheticBenchmarks.NameofParamValues")]
    [InlineData("SyntheticBenchmarks.StringParamValues")]
    [InlineData("SyntheticBenchmarks.NameofArgs")]
    [InlineData("SyntheticBenchmarks.StringArgs")]
    [InlineData("ExternalBenchmarkArgs.Values")]
    [InlineData("ExternalBenchmarkArgs.ReorderedValues")]
    [InlineData("SourceFormBenchmarks.AliasParamValues")]
    [InlineData("SourceFormBenchmarks.PriorityParamValues")]
    [InlineData("SourceFormBenchmarks.AliasArgs")]
    [InlineData("SourceFormBenchmarks.PriorityArgs")]
    [InlineData("InheritedSourceBenchmarks.InheritedParamValues")]
    [InlineData("InheritedSourceBenchmarks.InheritedArgs")]
    [InlineData("SubclassSourceBenchmarks.SubclassParamValues")]
    [InlineData("SubclassSourceBenchmarks.SubclassArgs")]
    [InlineData("SubclassSourceBenchmarks.DeeperArgs")]
    [InlineData("ShadowedSourceBenchmarksBase.ShadowedArgs")]
    public void BenchmarkSourceMembers_NeverFlaggedUnused(string member)
    {
        var (items, _) = FindUnusedSymbolsLogic.Execute(_loaded, _resolver, "TestLib", false);
        Assert.DoesNotContain(items, i => string.Equals(i.SymbolName, "TestLib.FilterFixtures." + member, StringComparison.Ordinal));
    }

    [Fact]
    public void BenchmarkClassNothingReferences_IsNotReportedButItsHelpersAre()
    {
        var (items, _) = FindUnusedSymbolsLogic.Execute(_loaded, _resolver, "TestLib", false);

        Assert.DoesNotContain(items, i => string.Equals(i.SymbolName, "TestLib.FilterFixtures.DiscoveredBenchmarks", StringComparison.Ordinal));
        Assert.Contains(items, i => string.Equals(i.SymbolName, "TestLib.FilterFixtures.DiscoveredBenchmarks.UnusedBenchmarkHelper", StringComparison.Ordinal));
    }

    [Fact]
    public void BenchmarkClassNothingReferences_SkipsItsInterfaceImplementations()
    {
        var (items, _) = FindUnusedSymbolsLogic.Execute(_loaded, _resolver, "TestLib", false);

        Assert.DoesNotContain(items, i => string.Equals(i.SymbolName, "TestLib.FilterFixtures.WorkloadBenchmarks", StringComparison.Ordinal));
        Assert.DoesNotContain(items, i => string.Equals(i.SymbolName, "TestLib.FilterFixtures.WorkloadBenchmarks.Execute", StringComparison.Ordinal));
        Assert.Contains(items, i => string.Equals(i.SymbolName, "TestLib.FilterFixtures.WorkloadBenchmarks.UnusedWorkloadHelper", StringComparison.Ordinal));
    }

    [Fact]
    public void FilteredOut_FixtureProject_CountsBenchmarkMembers()
    {
        var (_, counts) = FindUnusedSymbolsLogic.Execute(_loaded, _resolver, "TestLib", false);

        // SyntheticBenchmarks: 4 params members, 4 setup/cleanup methods, 5 benchmark methods.
        // DiscoveredBenchmarks: the unreferenced class and its benchmark method.
        // SourceFormBenchmarks: the unreferenced class, 2 params members, 3 benchmark methods.
        // InheritedSourceBenchmarksBase: 1 params member, 1 benchmark method.
        // InheritedSourceBenchmarks: the unreferenced class.
        // SubclassSourceBenchmarks: the unreferenced class, 1 params member, 2 benchmark methods.
        // ShadowedSourceBenchmarks: 1 benchmark method. Reading its own field references the class.
        // WorkloadBenchmarks: the unreferenced class and its benchmark method.
        // OuterBenchmarks: the unreferenced class and its benchmark method.
        // OuterBenchmarks.InnerBenchmarks: the unreferenced class and its benchmark method.
        // ReferencedBenchmarkHost.HostedBenchmarks: the unreferenced class and its benchmark method.
        // BenchmarkGroup: the unreferenced group, GroupedBenchmarks and its method,
        // Deeper, and DeepBenchmarks and its method.
        Assert.Equal(43, counts["benchmark"]);
    }

    [Theory]
    [InlineData("LookalikeRunner")]
    [InlineData("LookalikeSettings.UnusedLevel")]
    [InlineData("LookalikeSettings.UnusedPrepare")]
    public void SameNamedAttributesOutsideBenchmarkDotNet_DontHideUnusedSymbols(string symbol)
    {
        // The exact benchmark count above also shows none of them is counted as a benchmark.
        var (items, _) = FindUnusedSymbolsLogic.Execute(_loaded, _resolver, "TestLib", false);
        Assert.Contains(items, i => string.Equals(i.SymbolName, "TestLib.LookalikeFixtures." + symbol, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("OuterBenchmarks")]
    [InlineData("OuterBenchmarks.InnerBenchmarks")]
    [InlineData("ReferencedBenchmarkHost.HostedBenchmarks")]
    [InlineData("BenchmarkGroup")]
    [InlineData("BenchmarkGroup.GroupedBenchmarks")]
    [InlineData("BenchmarkGroup.Deeper")]
    [InlineData("BenchmarkGroup.Deeper.DeepBenchmarks")]
    public void NestedBenchmarkClasses_AndTheClassesGroupingThem_NeverFlaggedUnused(string type)
    {
        var (items, _) = FindUnusedSymbolsLogic.Execute(_loaded, _resolver, "TestLib", false);
        Assert.DoesNotContain(items, i => string.Equals(i.SymbolName, "TestLib.FilterFixtures." + type, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("OuterBenchmarks.UnusedOuterHelper")]
    [InlineData("OuterBenchmarks.InnerBenchmarks.UnusedInnerHelper")]
    [InlineData("BenchmarkGroup.UnusedGroupHelper")]
    public void NestedBenchmarkClasses_TheirMembersAreStillWalked(string member)
    {
        // Each helper is reached only by walking the members of a class above, so this shows the walk happened.
        var (items, _) = FindUnusedSymbolsLogic.Execute(_loaded, _resolver, "TestLib", false);
        Assert.Contains(items, i => string.Equals(i.SymbolName, "TestLib.FilterFixtures." + member, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("OuterBenchmarks.UnusedNestedType")]
    [InlineData("PlainGroup")]
    [InlineData("PlainGroup.PlainNested")]
    [InlineData("PrivateBenchmarkHost")]
    [InlineData("PrivateBenchmarkHost.HiddenGroup.ExposedBenchmarks")]
    public void NestedBenchmarkClasses_OrdinaryTypesBesideThemAreStillReported(string type)
    {
        // Controls: the type check still reports an ordinary nested class, a class grouping only
        // ordinary classes, a class whose only nested benchmarks are not visible, and a public
        // benchmark class inside a private one. BenchmarkDotNet runs neither of the last two.
        var (items, _) = FindUnusedSymbolsLogic.Execute(_loaded, _resolver, "TestLib", false);
        Assert.Contains(items, i => string.Equals(i.SymbolName, "TestLib.FilterFixtures." + type, StringComparison.Ordinal));
    }

    [Fact]
    public void UnusedNestedTypeOfAReferencedType_IsReportedOnceAsAType()
    {
        // The type loop reports the nested class. Walking the referenced host's members must not
        // report it again with kind NamedType.
        var (items, _) = FindUnusedSymbolsLogic.Execute(_loaded, _resolver, "TestLib", false);

        var nested = Assert.Single(items, i => string.Equals(
            i.SymbolName, "TestLib.FilterFixtures.ReferencedNestedHost.UnusedNested", StringComparison.Ordinal));
        Assert.Equal("Class", nested.SymbolKind);
        Assert.DoesNotContain(items, i => string.Equals(i.SymbolKind, "NamedType", StringComparison.Ordinal));
    }

    private static IReadOnlyDictionary<string, int> EmptyCounts()
        => new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["testMethod"] = 0, ["testContainer"] = 0, ["mcpTool"] = 0,
            ["generated"] = 0, ["composition"] = 0, ["interop"] = 0, ["benchmark"] = 0,
        };
}
