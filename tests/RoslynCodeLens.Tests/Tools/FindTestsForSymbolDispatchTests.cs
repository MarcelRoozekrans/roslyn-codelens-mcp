using RoslynCodeLens;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tests.Fixtures;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests.Tools;

// find_tests_for_symbol through interface and virtual dispatch. The fixture code is in
// TestSolution/TestLib/DispatchSamples.cs and TestSolution/XUnitFixture/ViaDispatchTests.cs.
[Collection("TestSolution")]
public class FindTestsForSymbolDispatchTests
{
    private readonly LoadedSolution _loaded;
    private readonly SymbolResolver _resolver;

    public FindTestsForSymbolDispatchTests(TestSolutionFixture fixture)
    {
        _loaded = fixture.Loaded;
        _resolver = fixture.Resolver;
    }

    private FindTestsForSymbolResult Find(string symbol, bool transitive = false) =>
        FindTestsForSymbolLogic.Execute(_loaded, _resolver, symbol, transitive, maxDepth: 3);

    // FullyQualifiedName holds the method name alone today; the suffix check also accepts a qualified name.
    private static bool IsNamed(TestReference test, string name) =>
        string.Equals(test.FullyQualifiedName, name, StringComparison.Ordinal)
        || test.FullyQualifiedName.EndsWith("." + name, StringComparison.Ordinal);

    private static TestReference Test(IEnumerable<TestReference> tests, string name) =>
        Assert.Single(tests, t => IsNamed(t, name));

    private static void AssertNotFound(IEnumerable<TestReference> tests, string name) =>
        Assert.DoesNotContain(tests, t => IsNamed(t, name));

    [Fact]
    public void CallThroughImplementedInterface_IsFoundViaDispatch()
    {
        var result = Find("DispatchStore.Put");

        Assert.True(Test(result.DirectTests, "PutThroughInterface").ViaDispatch);
    }

    [Fact]
    public void DirectCall_IsNotViaDispatch()
    {
        var result = Find("DispatchStore.Put");

        Assert.False(Test(result.DirectTests, "PutDirectly").ViaDispatch);
    }

    [Fact]
    public void TestCallingThroughInterfaceAndDirectly_IsNotViaDispatch()
    {
        var result = Find("DispatchStore.Put");

        Assert.False(Test(result.DirectTests, "PutThroughInterfaceAndDirectly").ViaDispatch);
    }

    [Fact]
    public void DirectCallToAnotherImplementation_IsNotFound()
    {
        var result = Find("DispatchStore.Put");

        AssertNotFound(result.DirectTests, "PutOnOtherStoreDirectly");
    }

    [Fact]
    public void AnotherImplementation_GetsItsDirectCallsAndTheInterfaceCalls()
    {
        var result = Find("OtherDispatchStore.Put");

        Assert.False(Test(result.DirectTests, "PutOnOtherStoreDirectly").ViaDispatch);
        Assert.True(Test(result.DirectTests, "PutThroughInterface").ViaDispatch);
        AssertNotFound(result.DirectTests, "PutDirectly");
    }

    [Fact]
    public void QueryOnInterfaceMember_FindsCallsBoundToIt_ButNotCallsToImplementations()
    {
        var result = Find("IDispatchStore.Put");

        Assert.False(Test(result.DirectTests, "PutThroughInterface").ViaDispatch);
        AssertNotFound(result.DirectTests, "PutDirectly");
    }

    [Fact]
    public void CallInLocalFunction_IsAttributedToTheTestMethod()
    {
        var result = Find("DispatchStore.Put");

        Assert.False(Test(result.DirectTests, "PutInLocalFunction").ViaDispatch);
    }

    [Fact]
    public void MethodHidingTheImplementation_IsNotReachedThroughTheInterface()
    {
        var result = Find("HidingDispatchStore.Put");

        Assert.Empty(result.DirectTests);
    }

    [Fact]
    public void ExplicitImplementation_IsFoundThroughItsInterface()
    {
        Assert.True(Test(Find("ExplicitDispatchStore.Put").DirectTests, "PutThroughInterface").ViaDispatch);
        Assert.True(Test(Find("ExplicitDispatchStore.Flush").DirectTests, "FlushThroughInterface").ViaDispatch);
    }

    [Fact]
    public void ImplementationDeclaredOnBaseType_ForInterfaceOfDerivedType_IsFoundViaDispatch()
    {
        var result = Find("DispatchBufferBase.Flush");

        Assert.True(Test(result.DirectTests, "FlushThroughInterface").ViaDispatch);
    }

    [Fact]
    public void Override_IsFoundThroughBaseMember()
    {
        var result = Find("DispatchSquare.Area");

        Assert.True(Test(result.DirectTests, "AreaThroughBase").ViaDispatch);
    }

    [Fact]
    public void Override_IsFoundThroughTheTopOfItsOverrideChain()
    {
        var result = Find("DispatchUnitSquare.Describe");

        Assert.True(Test(result.DirectTests, "DescribeThroughTopBase").ViaDispatch);
    }

    [Fact]
    public void BaseCall_DoesNotDispatchToOverrides()
    {
        AssertNotFound(Find("DispatchUnitSquare.Describe").DirectTests, "DescribeThroughBaseCall");
        Assert.False(Test(Find("DispatchSquare.Describe").DirectTests, "DescribeThroughBaseCall").ViaDispatch);
    }

    [Fact]
    public void ImplementationOfGenericInterface_IsFoundThroughTheConstructedInterface()
    {
        var result = Find("DispatchOrderRepository.Save");

        Assert.True(Test(result.DirectTests, "SaveThroughGenericInterface").ViaDispatch);
    }

    [Fact]
    public void ImplementationOfFrameworkInterface_IsFoundThroughIt()
    {
        var result = Find("DispatchScore.CompareTo");

        Assert.True(Test(result.DirectTests, "CompareThroughFrameworkInterface").ViaDispatch);
    }

    [Fact]
    public void Transitive_HelperCallingThroughInterface_MarksTheTestViaDispatch()
    {
        var result = Find("DispatchStore.Put", transitive: true);

        var test = Test(result.TransitiveTests, "PutThroughHelper");
        Assert.True(test.ViaDispatch);
        Assert.Equal(["PutThroughContract", "Put"], test.CallChain!);
    }

    [Fact]
    public void Transitive_TestReachingTheTargetThroughADispatchedAndADirectHelper_IsNotViaDispatch()
    {
        var result = Find("DispatchStore.Put", transitive: true);

        var test = Test(result.TransitiveTests, "PutThroughHelperAndDirectHelper");
        Assert.False(test.ViaDispatch);
        Assert.Equal(["PutOnStore", "Put"], test.CallChain!);
    }

    [Fact]
    public void Transitive_HelperReachedThroughADispatchedAndADirectRoute_IsNotViaDispatch()
    {
        var result = Find("DispatchStore.Put", transitive: true);

        var test = Test(result.TransitiveTests, "PutThroughSharedHelper");
        Assert.False(test.ViaDispatch);
        Assert.Equal(["PutTwice", "PutOnStore", "Put"], test.CallChain!);
    }

    [Fact]
    public void Transitive_TestCallingThroughInterfaceWithADirectHelper_IsNotViaDispatch()
    {
        Assert.True(Test(Find("DispatchStore.Put").DirectTests, "PutThroughInterfaceAndDirectHelper").ViaDispatch);

        var result = Find("DispatchStore.Put", transitive: true);

        Assert.False(Test(result.DirectTests, "PutThroughInterfaceAndDirectHelper").ViaDispatch);
        AssertNotFound(result.TransitiveTests, "PutThroughInterfaceAndDirectHelper");
    }

    [Fact]
    public void Transitive_DirectChain_IsNotViaDispatch()
    {
        var result = Find("Greeter.Greet", transitive: true);

        Assert.False(Test(result.TransitiveTests, "TransitiveGreetTest").ViaDispatch);
    }

    [Fact]
    public void SymbolWithoutTypeName_ReturnsEmpty()
    {
        var result = Find("Put");

        Assert.Empty(result.DirectTests);
        Assert.Empty(result.TransitiveTests);
    }
}
