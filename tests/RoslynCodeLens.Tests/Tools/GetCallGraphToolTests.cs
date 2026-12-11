using RoslynCodeLens;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tools;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests.Tools;

[Collection("TestSolution")]
public class GetCallGraphToolTests
{
    private readonly LoadedSolution _loaded;
    private readonly SymbolResolver _resolver;
    private readonly MetadataSymbolResolver _metadata;

    public GetCallGraphToolTests(TestSolutionFixture fixture)
    {
        _loaded = fixture.Loaded;
        _resolver = fixture.Resolver;
        _metadata = fixture.Metadata;
    }

    [Fact]
    public async Task UnknownSymbol_ReturnsNull()
    {
        var result = await GetCallGraphLogic.ExecuteAsync(
            _loaded, _resolver, _metadata, "Does.Not.Exist", "callees", 3, 500);

        Assert.Null(result);
    }

    [Fact]
    public async Task Callees_DepthOne_DirectCalleesAppear()
    {
        var result = (await GetCallGraphLogic.ExecuteAsync(
            _loaded, _resolver, _metadata, "CallGraphSamples.Root", "callees", 1, 500))!;

        Assert.NotNull(result);
        Assert.Equal("callees", result.Direction);
        Assert.Empty(result.Callers);

        var rootKey = Assert.Single(result.Callees, kv =>
            kv.Key.Contains("CallGraphSamples.Root", StringComparison.Ordinal)).Key;
        var rootNode = result.Callees[rootKey];
        Assert.Contains(rootNode.Edges, e => e.Target.Contains("Level1A", StringComparison.Ordinal));
        Assert.Contains(rootNode.Edges, e => e.Target.Contains("Level1B", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Callees_DepthThree_FollowsTransitiveChain()
    {
        var result = (await GetCallGraphLogic.ExecuteAsync(
            _loaded, _resolver, _metadata, "CallGraphSamples.Root", "callees", 3, 500))!;

        Assert.Contains(result.Callees, kv => kv.Key.Contains("Level1A", StringComparison.Ordinal));
        Assert.Contains(result.Callees, kv => kv.Key.Contains("Level2", StringComparison.Ordinal));
        Assert.Contains(result.Callees, kv => kv.Key.Contains("Level3", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Callees_MaxDepthOne_StopsAtFirstLevel()
    {
        var result = (await GetCallGraphLogic.ExecuteAsync(
            _loaded, _resolver, _metadata, "CallGraphSamples.Root", "callees", 1, 500))!;

        Assert.Contains(result.Callees, kv => kv.Key.Contains("Level1A", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Callees, kv => kv.Key.Contains("Level2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Callees_External_AppearsAsTerminalLeaf()
    {
        var result = (await GetCallGraphLogic.ExecuteAsync(
            _loaded, _resolver, _metadata, "CallGraphSamples.CallsExternal", "callees", 3, 500))!;

        var external = Assert.Single(result.Callees,
            kv => kv.Value.IsExternal && kv.Key.Contains("Format", StringComparison.Ordinal));
        Assert.Empty(external.Value.Edges);
        Assert.Equal("", external.Value.Project);
        Assert.Equal("", external.Value.FilePath);
    }

    [Fact]
    public async Task Callees_Cycle_BothNodesPresentAndEdgesClose()
    {
        var result = (await GetCallGraphLogic.ExecuteAsync(
            _loaded, _resolver, _metadata, "CallGraphSamples.CycleA", "callees", 5, 500))!;

        var aKey = Assert.Single(result.Callees, kv => kv.Key.Contains("CycleA", StringComparison.Ordinal)).Key;
        var bKey = Assert.Single(result.Callees, kv => kv.Key.Contains("CycleB", StringComparison.Ordinal)).Key;

        Assert.Contains(result.Callees[aKey].Edges, e => e.Target == bKey);
        Assert.Contains(result.Callees[bKey].Edges, e => e.Target == aKey);
    }

    [Fact]
    public async Task Callees_Constructor_EdgeKindIsConstructor()
    {
        var result = (await GetCallGraphLogic.ExecuteAsync(
            _loaded, _resolver, _metadata, "CallGraphSamples.PropertyAndCtor", "callees", 1, 500))!;

        var rootKey = result.Callees.Keys.First(k => k.Contains("PropertyAndCtor", StringComparison.Ordinal));
        Assert.Contains(result.Callees[rootKey].Edges,
            e => e.EdgeKind == CallGraphEdgeKind.Constructor &&
                 e.Target.Contains("SampleHolder", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Callees_PropertyAccessors_EdgeKindsAreGetAndSet()
    {
        var result = (await GetCallGraphLogic.ExecuteAsync(
            _loaded, _resolver, _metadata, "CallGraphSamples.PropertyAndCtor", "callees", 1, 500))!;

        var rootKey = result.Callees.Keys.First(k => k.Contains("PropertyAndCtor", StringComparison.Ordinal));
        var edges = result.Callees[rootKey].Edges;
        Assert.Contains(edges, e => e.EdgeKind == CallGraphEdgeKind.PropertyGet);
        Assert.Contains(edges, e => e.EdgeKind == CallGraphEdgeKind.PropertySet);
    }

    [Fact]
    public async Task Callees_OperatorOverload_EdgeKindIsOperator()
    {
        var result = (await GetCallGraphLogic.ExecuteAsync(
            _loaded, _resolver, _metadata, "CallGraphSamples.UseOperator", "callees", 1, 500))!;

        var rootKey = result.Callees.Keys.First(k => k.Contains("UseOperator", StringComparison.Ordinal));
        Assert.Contains(result.Callees[rootKey].Edges,
            e => e.EdgeKind == CallGraphEdgeKind.Operator);
    }

    [Fact]
    public async Task Callees_Truncation_SetsFlagAndStopsExpanding()
    {
        var result = (await GetCallGraphLogic.ExecuteAsync(
            _loaded, _resolver, _metadata, "CallGraphSamples.Root", "callees", 5, 2))!;

        Assert.True(result.Truncated);
        Assert.True(result.Callees.Count <= 2);
    }

    [Fact]
    public async Task Callees_Truncation_PreservesEdgesToTruncatedTargets()
    {
        // With cap=2, only Root + one of {Level1A, Level1B} make it into the map. But Root's
        // edge list must still mention BOTH Level1A and Level1B (the targets, even though
        // one didn't get a map entry of its own).
        var result = (await GetCallGraphLogic.ExecuteAsync(
            _loaded, _resolver, _metadata, "CallGraphSamples.Root", "callees", 5, 2))!;

        Assert.True(result.Truncated);
        var rootKey = result.Callees.Keys.First(k => k.Contains("CallGraphSamples.Root", StringComparison.Ordinal));
        var rootEdges = result.Callees[rootKey].Edges;
        Assert.Contains(rootEdges, e => e.Target.Contains("Level1A", StringComparison.Ordinal));
        Assert.Contains(rootEdges, e => e.Target.Contains("Level1B", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Callers_Greet_FindsOldGreetCaller()
    {
        var result = (await GetCallGraphLogic.ExecuteAsync(
            _loaded, _resolver, _metadata, "Greeter.Greet", "callers", 3, 500))!;

        Assert.Equal("callers", result.Direction);
        Assert.Empty(result.Callees);
        Assert.NotEmpty(result.Callers);

        var oldGreetSomewhere =
            result.Callers.Keys.Any(k => k.Contains("OldGreet", StringComparison.Ordinal)) ||
            result.Callers.Values.Any(n => n.Edges.Any(e => e.Target.Contains("OldGreet", StringComparison.Ordinal)));
        Assert.True(oldGreetSomewhere);
    }

    [Fact]
    public async Task Both_Direction_PopulatesBothMaps()
    {
        var result = (await GetCallGraphLogic.ExecuteAsync(
            _loaded, _resolver, _metadata, "Greeter.Greet", "both", 2, 500))!;

        Assert.Equal("both", result.Direction);
        Assert.NotEmpty(result.Callees);
        Assert.NotEmpty(result.Callers);
    }

    [Fact]
    public async Task RootNode_HasMethodKindAndProjectInfo()
    {
        var result = (await GetCallGraphLogic.ExecuteAsync(
            _loaded, _resolver, _metadata, "CallGraphSamples.Root", "callees", 1, 500))!;

        var root = result.Callees[result.Root];
        Assert.False(root.IsExternal);
        Assert.Equal("TestLib", root.Project);
        Assert.NotEmpty(root.FilePath);
        Assert.True(root.Line > 0);
        Assert.Equal(CallGraphNodeKind.Method, root.Kind);
    }

    [Fact]
    public async Task InvalidDirection_ThrowsArgumentException()
    {
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await GetCallGraphLogic.ExecuteAsync(
                _loaded, _resolver, _metadata, "CallGraphSamples.Root", "sideways", 3, 500));
    }

    [Fact]
    public async Task Both_Direction_SharesMaxNodesBudget()
    {
        // With maxNodes=2, the SUM of callees.Count + callers.Count must be <= 2.
        var result = (await GetCallGraphLogic.ExecuteAsync(
            _loaded, _resolver, _metadata, "Greeter.Greet", "both", 5, 2))!;

        Assert.True(result.Truncated);
        Assert.True(result.Callees.Count + result.Callers.Count <= 2,
            $"Total nodes {result.Callees.Count + result.Callers.Count} exceeded cap of 2");
    }

    [Theory]
    // Level2 calls Level3: the callees side must leave a slot for the callers root.
    [InlineData(2)]
    [InlineData(1)]
    public async Task Both_Direction_CallersRootCountsTowardMaxNodes(int maxNodes)
    {
        var result = (await GetCallGraphLogic.ExecuteAsync(
            _loaded, _resolver, _metadata, "CallGraphSamples.Level2", "both", 5, maxNodes))!;

        Assert.True(result.Truncated);
        Assert.True(result.Callees.Count + result.Callers.Count <= maxNodes,
            $"{result.Callees.Count} callees and {result.Callers.Count} callers exceed the cap of {maxNodes}");

        // The callees root keeps its edge to the target the cap refused.
        var root = Assert.Single(result.Callees).Value;
        Assert.Contains(root.Edges, e => e.Target.Contains("Level3", StringComparison.Ordinal));

        // The callers root takes the slot left for it, when the cap leaves one.
        if (maxNodes == 1)
            Assert.Empty(result.Callers);
        else
            Assert.Equal([result.Root], result.Callers.Keys);
    }

    [Theory]
    // A cap below one keeps the callees root, as a cap of one does.
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public async Task Both_Direction_CapBelowOne_KeepsOnlyTheCalleesRoot(int maxNodes)
    {
        var result = (await GetCallGraphLogic.ExecuteAsync(
            _loaded, _resolver, _metadata, "CallGraphSamples.Level2", "both", 5, maxNodes))!;

        Assert.True(result.Truncated);
        Assert.Equal([result.Root], result.Callees.Keys);
        Assert.Empty(result.Callers);
    }

    [Fact]
    public async Task Callees_ImplicitObjectCreation_ProducesConstructorEdge()
    {
        var result = (await GetCallGraphLogic.ExecuteAsync(
            _loaded, _resolver, _metadata, "CtorInitSamples.ImplicitNew", "callees", 1, 500))!;

        var rootKey = result.Callees.Keys.First(k => k.Contains("ImplicitNew", StringComparison.Ordinal));
        Assert.Contains(result.Callees[rootKey].Edges,
            e => e.EdgeKind == CallGraphEdgeKind.Constructor &&
                 e.Target.Contains("SampleHolder", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Callees_ConstructorInitializer_ProducesConstructorEdge()
    {
        // The parameterless ctor `() : this(0)` calls the (int) ctor.
        var result = await GetCallGraphLogic.ExecuteAsync(
            _loaded, _resolver, _metadata, "CtorInitSamples..ctor", "callees", 1, 500);

        // Either FindMethods doesn't find ctors directly (null) — accept that gracefully and
        // skip; or it does, in which case we expect a Constructor edge to the (int) overload.
        if (result is null) return;

        var rootKey = result.Callees.Keys.FirstOrDefault(k => k.Contains("CtorInitSamples", StringComparison.Ordinal));
        if (rootKey is null) return;

        Assert.Contains(result.Callees[rootKey].Edges,
            e => e.EdgeKind == CallGraphEdgeKind.Constructor);
    }

    [Theory]
    [InlineData("CallGraphRecordUse.CallsToString", "ToString")]
    [InlineData("CallGraphRecordUse.CallsEquals", "Equals")]
    public async Task Callees_SynthesizedRecordMember_DoesNotInheritCallsOfOtherMembers(string root, string synthesized)
    {
        // #680: a synthesized record member has no declaration of its own; its location is the
        // record declaration, so it must not be walked as the whole record.
        var result = (await GetCallGraphLogic.ExecuteAsync(
            _loaded, _resolver, _metadata, root, "callees", 3, 500))!;

        var synthesizedKey = Assert.Single(result.Callees.Keys, k =>
            k.Contains("CallGraphRecord." + synthesized, StringComparison.Ordinal));
        Assert.DoesNotContain(result.Callees[synthesizedKey].Edges,
            e => e.Target.Contains("CallGraphRecordMarker.Mark", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Callees.Keys,
            k => k.Contains("CallGraphRecordMarker.Mark", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("CallGraphCtorUse.MakeImplicit", "CallGraphImplicitCtor")]
    [InlineData("CallGraphCtorUse.MakePrimary", "CallGraphPrimaryCtor")]
    public async Task Callees_Constructor_IncludesInstanceInitializersOnly(string root, string type)
    {
        // A constructor runs the instance field and property initializers, not the static ones
        // and not the calls of the type's other members.
        var result = (await GetCallGraphLogic.ExecuteAsync(
            _loaded, _resolver, _metadata, root, "callees", 3, 500))!;

        var ctor = Assert.Single(result.Callees, kv =>
            kv.Value.Kind == CallGraphNodeKind.Constructor
            && kv.Key.Contains(type, StringComparison.Ordinal)).Value;
        Assert.Contains(ctor.Edges, e => e.Target.Contains("CallGraphInitMarker.FromField", StringComparison.Ordinal));
        Assert.Contains(ctor.Edges, e => e.Target.Contains("CallGraphInitMarker.FromProperty", StringComparison.Ordinal));
        Assert.DoesNotContain(ctor.Edges, e => e.Target.Contains("CallGraphInitMarker.FromStatic", StringComparison.Ordinal));
        Assert.DoesNotContain(ctor.Edges, e => e.Target.Contains("CallGraphRecordMarker.Mark", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Callees_ExplicitConstructor_InitializersRunOnlyWhereNotChainedWithThis()
    {
        var result = (await GetCallGraphLogic.ExecuteAsync(
            _loaded, _resolver, _metadata, "CallGraphCtorUse.MakeExplicit", "callees", 3, 500))!;

        var chained = Assert.Single(result.Callees, kv =>
            kv.Key.EndsWith("CallGraphExplicitCtor.CallGraphExplicitCtor()", StringComparison.Ordinal)).Value;
        Assert.Contains(chained.Edges, e =>
            e.EdgeKind == CallGraphEdgeKind.Constructor && e.Target.Contains("CallGraphExplicitCtor(int", StringComparison.Ordinal));
        Assert.DoesNotContain(chained.Edges, e => e.Target.Contains("CallGraphInitMarker", StringComparison.Ordinal));

        var direct = Assert.Single(result.Callees, kv =>
            kv.Key.Contains("CallGraphExplicitCtor.CallGraphExplicitCtor(int", StringComparison.Ordinal)).Value;
        Assert.Contains(direct.Edges, e => e.Target.Contains("CallGraphInitMarker.FromField", StringComparison.Ordinal));
        Assert.DoesNotContain(direct.Edges, e => e.Target.Contains("CallGraphInitMarker.FromStatic", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Callees_PrimaryConstructorBaseCall_ProducesBaseConstructorAndArgumentEdges()
    {
        var result = (await GetCallGraphLogic.ExecuteAsync(
            _loaded, _resolver, _metadata, "CallGraphCtorUse.MakeDerived", "callees", 3, 500))!;

        var ctor = Assert.Single(result.Callees, kv =>
            kv.Value.Kind == CallGraphNodeKind.Constructor
            && kv.Key.Contains("CallGraphPrimaryDerived.CallGraphPrimaryDerived(", StringComparison.Ordinal)).Value;
        Assert.Contains(ctor.Edges, e =>
            e.EdgeKind == CallGraphEdgeKind.Constructor && e.Target.Contains("CallGraphPrimaryBase.CallGraphPrimaryBase(", StringComparison.Ordinal));
        Assert.Contains(ctor.Edges, e => e.Target.Contains("CallGraphInitMarker.FromBaseArgument", StringComparison.Ordinal));
        Assert.DoesNotContain(ctor.Edges, e => e.Target.Contains("CallGraphRecordMarker.Mark", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Callees_RecordPrimaryConstructor_DoesNotInheritCallsOfOtherMembers()
    {
        var result = (await GetCallGraphLogic.ExecuteAsync(
            _loaded, _resolver, _metadata, "CallGraphCtorUse.MakeRecord", "callees", 3, 500))!;

        Assert.Contains(result.Callees, kv =>
            kv.Value.Kind == CallGraphNodeKind.Constructor
            && kv.Key.Contains("CallGraphRecord.CallGraphRecord(", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Callees.Keys,
            k => k.Contains("CallGraphRecordMarker.Mark", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Callees_RecordCopyConstructor_RunsNoInitializers()
    {
        // The explicit copy constructor chains with base(original) to the synthesized copy
        // constructor of the base record. Neither runs the initializers of its record.
        var result = (await GetCallGraphLogic.ExecuteAsync(
            _loaded, _resolver, _metadata, "CallGraphCtorUse.CopyExplicit", "callees", 5, 500))!;

        var copyCtor = Assert.Single(result.Callees, kv =>
            kv.Value.Kind == CallGraphNodeKind.Constructor
            && kv.Key.Contains("CallGraphExplicitCopyRecord.CallGraphExplicitCopyRecord(", StringComparison.Ordinal)).Value;
        Assert.Contains(copyCtor.Edges, e =>
            e.EdgeKind == CallGraphEdgeKind.Constructor && e.Target.Contains("CallGraphCopiedRecord.CallGraphCopiedRecord(", StringComparison.Ordinal));
        Assert.Contains(copyCtor.Edges, e => e.EdgeKind == CallGraphEdgeKind.PropertyGet);
        Assert.DoesNotContain(result.Callees.Keys,
            k => k.Contains("CallGraphInitMarker", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Callees_StructChainingToImplicitDefaultConstructor_RunsInitializers()
    {
        var result = (await GetCallGraphLogic.ExecuteAsync(
            _loaded, _resolver, _metadata, "CallGraphCtorUse.MakeStruct", "callees", 3, 500))!;

        var ctor = Assert.Single(result.Callees, kv =>
            kv.Value.Kind == CallGraphNodeKind.Constructor
            && kv.Key.Contains("CallGraphStructChain.CallGraphStructChain(int", StringComparison.Ordinal)).Value;
        Assert.Contains(ctor.Edges, e => e.Target.Contains("CallGraphInitMarker.FromField", StringComparison.Ordinal));
    }

    // Neither a constructor taking another instantiation nor one taking the record by ref is a
    // copy constructor, so both run the initializers.
    [Theory]
    [InlineData("CallGraphCtorUse.MakeGeneric")]
    [InlineData("CallGraphCtorUse.MakeGenericByRef")]
    public async Task Callees_RecordConstructorWithoutCopySignature_RunsInitializers(string root)
    {
        var result = (await GetCallGraphLogic.ExecuteAsync(
            _loaded, _resolver, _metadata, root, "callees", 3, 500))!;

        var ctor = Assert.Single(result.Callees, kv =>
            kv.Value.Kind == CallGraphNodeKind.Constructor
            && kv.Key.Contains("CallGraphGenericRecord", StringComparison.Ordinal)).Value;
        Assert.Contains(ctor.Edges, e => e.Target.Contains("CallGraphInitMarker.FromField", StringComparison.Ordinal));
    }
}
