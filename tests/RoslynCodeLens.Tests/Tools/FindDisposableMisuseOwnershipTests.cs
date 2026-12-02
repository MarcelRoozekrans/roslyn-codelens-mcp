using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tools;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests.Tools;

/// <summary>
/// Issue 614: a local is only reported when the method created the value it holds, a value handed
/// to a wrapper that is returned, stored or disposed is reported as OwnershipTransferred at Info,
/// and locals are matched by symbol rather than by name. Cases live in
/// <c>Fixtures/TestSolution/DisposableFixture/Ownership.cs</c>.
/// </summary>
[Collection("TestSolution")]
public class FindDisposableMisuseOwnershipTests
{
    private readonly LoadedSolution _loaded;
    private readonly SymbolResolver _resolver;

    public FindDisposableMisuseOwnershipTests(TestSolutionFixture fixture)
    {
        _loaded = fixture.Loaded;
        _resolver = fixture.Resolver;
    }

    [Theory]
    [InlineData("Registry.Remove")]
    [InlineData("Registry.Peek")]
    [InlineData("Registry.Swap")]
    [InlineData("Ownership.ReadsArrayElement")]
    [InlineData("Ownership.ReadsIndexer")]
    [InlineData("Ownership.ReadsProperty")]
    [InlineData("Ownership.ReadsField")]
    [InlineData("Ownership.CastsExisting")]
    [InlineData("Ownership.AsExisting")]
    [InlineData("Ownership.CoalescesWithExisting")]
    [InlineData("Ownership.CoalescesCreationWithExisting")]
    [InlineData("Ownership.ConditionalExistingFirst")]
    [InlineData("Ownership.ConditionalExistingSecond")]
    [InlineData("Ownership.AliasesParameter")]
    [InlineData("Ownership.AwaitsExistingTask")]
    public void ValueTheMethodDidNotCreate_IsNotReported(string method)
    {
        Assert.Empty(HitsIn(method));
    }

    [Theory]
    [InlineData("Ownership.TargetTypedNew", "s = new()")]
    [InlineData("Ownership.FactoryCall", "s = File.OpenRead(path)")]
    [InlineData("Ownership.ParenthesizedCreation", "s = (new MemoryStream())")]
    [InlineData("Ownership.ConvertedCreation", "d = new MemoryStream()")]
    [InlineData("Ownership.AwaitedFactory", "s = await MakeAsync()")]
    [InlineData("Ownership.CoalescesTwoCreations", "s = Make() ?? new MemoryStream()")]
    [InlineData("Ownership.ConditionalTwoCreations", "s = flag ? new MemoryStream() : Make()!")]
    [InlineData("Ownership.PassedToMethod", "s = new MemoryStream()")]
    [InlineData("Ownership.PositionAssigned", "s = new MemoryStream()")]
    [InlineData("Ownership.PassedToCreationPassedToMethod", "s = new MemoryStream()")]
    [InlineData("Ownership.PassedToCreationReceivingOtherCall", "s = new MemoryStream()")]
    [InlineData("Ownership.PassedToCreationPassedToDisposeNamedMethod", "s = new MemoryStream()")]
    public void CreatedAndKept_IsStillReportedAsNotDisposed(string method, string snippet)
    {
        var hit = Assert.Single(HitsIn(method));

        Assert.Equal(DisposableMisusePattern.DisposableNotDisposed, hit.Pattern);
        Assert.Equal(DisposableMisuseSeverity.Warning, hit.Severity);
        Assert.Equal(snippet, hit.Snippet);
    }

    [Fact]
    public void PassedToCreationWhoseResultIsDropped_ReportsBothLocals()
    {
        var hits = HitsIn("Ownership.PassedToDroppedCreation");

        Assert.Equal(2, hits.Count);
        Assert.All(hits, h =>
        {
            Assert.Equal(DisposableMisusePattern.DisposableNotDisposed, h.Pattern);
            Assert.Equal(DisposableMisuseSeverity.Warning, h.Severity);
        });
        Assert.Equal(
            ["h = new Holder(s)", "s = new MemoryStream()"],
            hits.Select(h => h.Snippet).Order(StringComparer.Ordinal),
            StringComparer.Ordinal);
    }

    [Theory]
    [InlineData("Registry.Open", "s = File.OpenRead(path)")]
    [InlineData("Ownership.HandedToReturnedCreation", "s = new MemoryStream()")]
    [InlineData("Ownership.HandedToStoredCreation", "s = new MemoryStream()")]
    [InlineData("Ownership.HandedToUsingDeclaration", "s = new MemoryStream()")]
    [InlineData("Ownership.HandedToUsingStatement", "s = new MemoryStream()")]
    [InlineData("Ownership.HandedToUsingResource", "s = new MemoryStream()")]
    [InlineData("Ownership.HandedToWrapperUsedAsResource", "s = new MemoryStream()")]
    [InlineData("Ownership.HandedToExplicitlyDisposedWrapper", "s = new MemoryStream()")]
    [InlineData("Ownership.HandedToAsyncDisposedWrapper", "s = new MemoryStream()")]
    [InlineData("Ownership.HandedToInlineDisposedCreation", "s = new MemoryStream()")]
    [InlineData("Ownership.HandedToInlineAsyncDisposedCreation", "s = new MemoryStream()")]
    [InlineData("Ownership.HandedToReturnedLocal", "s = new MemoryStream()")]
    [InlineData("Ownership.HandedToStoredLocal", "s = new MemoryStream()")]
    [InlineData("Ownership.HandedThroughNestedCreation", "s = new MemoryStream()")]
    [InlineData("ExchangeCache.HandedToCreationStoredByExchange", "s = new MemoryStream()")]
    public void HandedToAnOwningCreation_IsReportedAsTransferredAtInfo(string method, string snippet)
    {
        var hit = Assert.Single(HitsIn(method));

        Assert.Equal(DisposableMisusePattern.OwnershipTransferred, hit.Pattern);
        Assert.Equal(DisposableMisuseSeverity.Info, hit.Severity);
        Assert.Equal(snippet, hit.Snippet);
    }

    [Fact]
    public void HandedThroughAChainOfLocals_TransfersEveryLinkButTheLast()
    {
        var hits = HitsIn("Ownership.HandedThroughLocalChain");

        Assert.Equal(2, hits.Count);
        Assert.All(hits, h =>
        {
            Assert.Equal(DisposableMisusePattern.OwnershipTransferred, h.Pattern);
            Assert.Equal(DisposableMisuseSeverity.Info, h.Severity);
        });
        Assert.Equal(
            ["buffered = new BufferedStream(s)", "s = new MemoryStream()"],
            hits.Select(h => h.Snippet).Order(StringComparer.Ordinal),
            StringComparer.Ordinal);
    }

    [Theory]
    [InlineData("OuterLeaksInnerReturned")]
    [InlineData("InnerLeaksOuterReturned")]
    public void SameNamedLocalInALambda_IsMatchedBySymbol(string method)
    {
        // Both methods declare `stream` twice, once in a lambda. One of the two is returned and the
        // other leaks. Matching by name let the returned one acknowledge both.
        var hit = Assert.Single(HitsIn($"Ownership.{method}"));

        Assert.Equal(DisposableMisusePattern.DisposableNotDisposed, hit.Pattern);
        Assert.Equal(FirstStreamDeclarationLine(hit.FilePath, method), hit.Line);
    }

    [Theory]
    [InlineData("ExchangeCache.ClaimAndReturn")]
    [InlineData("ExchangeCache.ClaimWithCompareExchange")]
    [InlineData("ExchangeCache.ClaimAsInterface")]
    [InlineData("ExchangeCache.ClaimFromObjectOverload")]
    [InlineData("ExchangeCache.ClaimAwaited")]
    public void InterlockedExchangeOfALocation_IsARead_NotACreation(string method)
    {
        Assert.Empty(HitsIn(method));
    }

    [Theory]
    [InlineData("ExchangeCache.StoresInField")]
    [InlineData("ExchangeCache.StoresInStaticField")]
    [InlineData("ExchangeCache.StoresInArrayElement")]
    [InlineData("ExchangeCache.StoresInRefParameter")]
    [InlineData("ExchangeCache.StoresInOutParameter")]
    [InlineData("ExchangeCache.StoresAsBaseType")]
    [InlineData("ExchangeCache.StoresInObjectOverload")]
    [InlineData("ExchangeCache.StoresByNamedArguments")]
    public void LocalStoredByInterlockedExchange_LeavesTheMethod(string method)
    {
        // The local is released into the location, and the discarded result is the location's old
        // value, which the method did not create.
        Assert.Empty(HitsIn(method));
    }

    [Theory]
    [InlineData("ExchangeCache.PassedAsComparand", "s = new MemoryStream()")]
    // CompareExchange stores the value only when the comparison succeeds, and nothing disposes it when it fails.
    [InlineData("ExchangeCache.StoresWithCompareExchange", "s = new MemoryStream()")]
    [InlineData("ExchangeCache.StoresInLocal", "s = new MemoryStream()")]
    [InlineData("ExchangeCache.PassedSecondToCreation", "s = new MemoryStream()")]
    [InlineData("ExchangeCache.LookAlikeExchange", "s = Swapper.Exchange(ref _cached, null)")]
    public void NotStoredByInterlocked_IsStillReportedAsNotDisposed(string method, string snippet)
    {
        var hit = Assert.Single(HitsIn(method));

        Assert.Equal(DisposableMisusePattern.DisposableNotDisposed, hit.Pattern);
        Assert.Equal(DisposableMisuseSeverity.Warning, hit.Severity);
        Assert.Equal(snippet, hit.Snippet);
    }

    [Theory]
    [InlineData("ExchangeCache.LookAlikeExchangeDiscarded", "Swapper.Exchange(ref _cached, null)")]
    [InlineData("ExchangeCache.DiscardsCreationBesideExchange", "new MemoryStream()")]
    public void DiscardedCreationBesideInterlocked_IsStillReportedAsDiscarded(string method, string snippet)
    {
        var hit = Assert.Single(HitsIn(method));

        Assert.Equal(DisposableMisusePattern.DisposableDiscarded, hit.Pattern);
        Assert.Equal(DisposableMisuseSeverity.Error, hit.Severity);
        Assert.Equal(snippet, hit.Snippet);
    }

    [Fact]
    public void InfoFindingsSortAfterWarnings()
    {
        var result = FindDisposableMisuseLogic.Execute(_loaded, _resolver);

        var lastWarning = result.Violations.ToList()
            .FindLastIndex(v => v.Severity == DisposableMisuseSeverity.Warning);
        var firstInfo = result.Violations.ToList()
            .FindIndex(v => v.Severity == DisposableMisuseSeverity.Info);

        Assert.True(firstInfo > lastWarning, $"Info at {firstInfo} sorts before a warning at {lastWarning}");
        Assert.Equal(
            result.Violations.Count(v => v.Pattern == DisposableMisusePattern.OwnershipTransferred),
            result.Summary.ByPattern[nameof(DisposableMisusePattern.OwnershipTransferred)]);
    }

    [Fact]
    public void SelfReferencingInitializer_DoesNotRecurseForever()
    {
        // Does not compile (CS0165), but the server reads code that is mid-edit. The initializer
        // hands `b` to a creation whose result is `b` itself.
        var (loaded, resolver) = RenameTestWorkspace.Create(("SelfRef.cs", """
            using System;

            namespace SelfRef;

            public sealed class Box : IDisposable
            {
                public Box(Box? inner) { }
                public void Dispose() { }
            }

            public class Consumer
            {
                public void Loop() { Box b = new Box(b); }
            }
            """));

        var result = FindDisposableMisuseLogic.Execute(loaded, resolver);

        var violation = Assert.Single(result.Violations);
        Assert.Equal(DisposableMisusePattern.DisposableNotDisposed, violation.Pattern);
    }

    private List<DisposableMisuseViolation> HitsIn(string containingMethod)
        => FindDisposableMisuseLogic.Execute(_loaded, _resolver).Violations
            .Where(v => string.Equals(v.ContainingMethod, containingMethod, StringComparison.Ordinal))
            .ToList();

    private static int FirstStreamDeclarationLine(string filePath, string method)
    {
        var lines = File.ReadAllLines(filePath);
        var signature = Array.FindIndex(lines, l => l.Contains($" {method}()", StringComparison.Ordinal));
        Assert.True(signature >= 0, $"{method} not found in {filePath}");
        var declaration = Array.FindIndex(lines, signature,
            l => l.Contains("var stream = new MemoryStream();", StringComparison.Ordinal));
        return declaration + 1;
    }
}
