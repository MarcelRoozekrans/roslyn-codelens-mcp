using RoslynCodeLens;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tools;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests.Tools;

/// <summary>
/// A ContinueWith continuation runs after its antecedent has completed, so a blocking read of the
/// antecedent there never blocks. The cases are in AsyncFixture/ContinuationAntecedents.cs.
/// </summary>
[Collection("TestSolution")]
public class FindAsyncViolationsContinuationTests
{
    private readonly LoadedSolution _loaded;
    private readonly SymbolResolver _resolver;

    public FindAsyncViolationsContinuationTests(TestSolutionFixture fixture)
    {
        _loaded = fixture.Loaded;
        _resolver = fixture.Resolver;
    }

    [Theory]
    // The minimal code from the report.
    [InlineData("ContinuationAntecedents.AntecedentComplete")]
    [InlineData("ContinuationAntecedents.AntecedentInlineGetResult")]
    [InlineData("ContinuationAntecedents.AntecedentInlineResult")]
    [InlineData("ContinuationAntecedents.AntecedentInlineWait")]
    [InlineData("ContinuationAntecedents.AntecedentConfigureAwait")]
    [InlineData("ContinuationAntecedents.AntecedentParenthesizedCast")]
    [InlineData("ContinuationAntecedents.AntecedentAnonymousMethod")]
    [InlineData("ContinuationAntecedents.AntecedentNestedLambda")]
    [InlineData("ContinuationAntecedents.AntecedentStateOverload")]
    [InlineData("ContinuationAntecedents.AntecedentNamedArgument")]
    [InlineData("ContinuationAntecedents.AntecedentFromGroup")]
    [InlineData("ContinuationAntecedents.AntecedentBoth")]
    [InlineData("ContinuationAntecedents.AntecedentRead")]
    [InlineData("ContinuationAntecedents.AntecedentLocalFunction")]
    [InlineData("ContinuationAntecedents.AntecedentConfigureAwaitTask")]
    [InlineData("ContinuationAntecedents.AntecedentBlockLocalFunction")]
    [InlineData("ContinuationAntecedents.AntecedentOverloaded")]
    [InlineData("ContinuationAntecedents.AntecedentSameName")]
    [InlineData("ContinuationAntecedents.AntecedentSecondParameter")]
    [InlineData("ContinuationAntecedents.AntecedentNamedSecondParameter")]
    [InlineData("ContinuationAntecedents.AntecedentLocalSecondParameter")]
    [InlineData("ContinuationAntecedents.AntecedentCastSecondArgument")]
    [InlineData("PartialAntecedents.AntecedentPartialHelper")]
    public void SkipsBlockingReadOfAntecedent(string containingMethod)
    {
        var result = FindAsyncViolationsLogic.Execute(_loaded, _resolver);

        Assert.Empty(ViolationsIn(result, containingMethod));
    }

    [Theory]
    [InlineData("ContinuationAntecedents.BlockingOtherTask", AsyncViolationPattern.SyncOverAsyncGetAwaiterGetResult)]
    [InlineData("ContinuationAntecedents.BlockingStateParameter", AsyncViolationPattern.SyncOverAsyncWait)]
    [InlineData("ContinuationAntecedents.BlockingReassignedParameter", AsyncViolationPattern.SyncOverAsyncWait)]
    [InlineData("ContinuationAntecedents.BlockingReassignedInNestedLambda", AsyncViolationPattern.SyncOverAsyncWait)]
    [InlineData("ContinuationAntecedents.BlockingTaskRun", AsyncViolationPattern.SyncOverAsyncGetAwaiterGetResult)]
    [InlineData("ContinuationAntecedents.BlockingLookalikeContinueWith", AsyncViolationPattern.SyncOverAsyncWait)]
    [InlineData("ContinuationAntecedents.BlockingMixedCallers", AsyncViolationPattern.SyncOverAsyncWait)]
    [InlineData("ContinuationAntecedents.BlockingStoredHelper", AsyncViolationPattern.SyncOverAsyncWait)]
    [InlineData("ContinuationAntecedents.BlockingHelperFedOther", AsyncViolationPattern.SyncOverAsyncWait)]
    [InlineData("ContinuationAntecedents.BlockingHelperReassigns", AsyncViolationPattern.SyncOverAsyncWait)]
    [InlineData("ContinuationAntecedents.BlockingInternalHelper", AsyncViolationPattern.SyncOverAsyncGetAwaiterGetResult)]
    [InlineData("ContinuationAntecedents.BlockingUnreferencedHelper", AsyncViolationPattern.SyncOverAsyncWait)]
    [InlineData("ContinuationAntecedentExtensions.BlockingExtensionGroup", AsyncViolationPattern.SyncOverAsyncWait)]
    [InlineData("ContinuationAntecedents.BlockingExtensionGetAwaiter", AsyncViolationPattern.SyncOverAsyncGetAwaiterGetResult)]
    [InlineData("ContinuationAntecedents.BlockingAwaiterLocal", AsyncViolationPattern.SyncOverAsyncGetAwaiterGetResult)]
    [InlineData("ContinuationAntecedents.BlockingUnqualifiedCall", AsyncViolationPattern.SyncOverAsyncGetAwaiterGetResult)]
    [InlineData("ContinuationAntecedents.BlockingQualifiedCall", AsyncViolationPattern.SyncOverAsyncGetAwaiterGetResult)]
    [InlineData("ContinuationAntecedents.BlockingLambdaSecondArgument", AsyncViolationPattern.SyncOverAsyncWait)]
    [InlineData("ContinuationAntecedents.BlockingOptionalHelper", AsyncViolationPattern.SyncOverAsyncWait)]
    [InlineData("ContinuationAntecedents.BlockingOptionalAfterAntecedent", AsyncViolationPattern.SyncOverAsyncWait)]
    [InlineData("ContinuationAntecedents.BlockingHelperWritesThroughRefLocal", AsyncViolationPattern.SyncOverAsyncWait)]
    [InlineData("ContinuationAntecedents.BlockingConvertedSecondArgument", AsyncViolationPattern.SyncOverAsyncWait)]
    [InlineData("ContinuationAntecedents.BlockingConvertedFirstArgument", AsyncViolationPattern.SyncOverAsyncWait)]
    [InlineData("ContinuationAntecedents.BlockingConvertedReceiver", AsyncViolationPattern.SyncOverAsyncWait)]
    [InlineData("ContinuationAntecedents.BlockingConvertedAwaiter", AsyncViolationPattern.SyncOverAsyncGetAwaiterGetResult)]
    [InlineData("ContinuationAntecedents.BlockingConvertedThroughBase", AsyncViolationPattern.SyncOverAsyncWait)]
    [InlineData("ContinuationAntecedents.BlockingConvertedThroughBaseReceiver", AsyncViolationPattern.SyncOverAsyncWait)]
    [InlineData("ContinuationAntecedents.BlockingAntecedentToOther", AsyncViolationPattern.SyncOverAsyncWait)]
    [InlineData("ContinuationAntecedents.BlockingNamedSwap", AsyncViolationPattern.SyncOverAsyncWait)]
    [InlineData("ContinuationAntecedents.BlockingOptionalSecond", AsyncViolationPattern.SyncOverAsyncWait)]
    [InlineData("ContinuationAntecedents.BlockingMixedSecond", AsyncViolationPattern.SyncOverAsyncWait)]
    [InlineData("ContinuationAntecedents.BlockingHelperFedState", AsyncViolationPattern.SyncOverAsyncWait)]
    [InlineData("ContinuationAntecedents.BlockingHelperReassignsSecond", AsyncViolationPattern.SyncOverAsyncWait)]
    [InlineData("ContinuationAntecedents.BlockingParamsHelper", AsyncViolationPattern.SyncOverAsyncWait)]
    [InlineData("PartialAntecedents.BlockingPartialHelper", AsyncViolationPattern.SyncOverAsyncWait)]
    [InlineData("PartialAntecedents.BlockingPartialMethod", AsyncViolationPattern.SyncOverAsyncWait)]
    public void StillReportsReadThatIsNotTheAntecedent(string containingMethod, AsyncViolationPattern pattern)
    {
        var result = FindAsyncViolationsLogic.Execute(_loaded, _resolver);

        var hit = Assert.Single(ViolationsIn(result, containingMethod));
        Assert.Equal(pattern, hit.Pattern);
        Assert.Equal(AsyncViolationSeverity.Error, hit.Severity);
    }

    [Fact]
    public void StillReportsReadInExplicitInterfaceImplementation()
    {
        var result = FindAsyncViolationsLogic.Execute(_loaded, _resolver);

        var hit = Assert.Single(result.Violations, v =>
            v.ContainingMethod.StartsWith("BlockingExplicitImplementation.", StringComparison.Ordinal));
        Assert.Equal(AsyncViolationPattern.SyncOverAsyncWait, hit.Pattern);
    }

    [Fact]
    public void StillReportsReadOfExtensionBlockParameter()
    {
        var result = FindAsyncViolationsLogic.Execute(_loaded, _resolver);

        var hit = Assert.Single(result.Violations, v =>
            v.ContainingMethod.EndsWith(".BlockingExtensionBlock", StringComparison.Ordinal));
        Assert.Equal(AsyncViolationPattern.SyncOverAsyncWait, hit.Pattern);
    }

    [Fact]
    public void StillReportsReadInPrivateExtensionBlockMember()
    {
        var result = FindAsyncViolationsLogic.Execute(_loaded, _resolver);

        var hit = Assert.Single(result.Violations, v =>
            v.ContainingMethod.EndsWith(".BlockingPrivateExtensionMember", StringComparison.Ordinal));
        Assert.Equal(AsyncViolationPattern.SyncOverAsyncWait, hit.Pattern);
    }

    [Theory]
    [InlineData("ContinuationAntecedents.NotATaskWait")]
    [InlineData("ContinuationAntecedents.NotATaskResult")]
    public void DoesNotReportWaitOrResultOnOtherTypes(string containingMethod)
    {
        var result = FindAsyncViolationsLogic.Execute(_loaded, _resolver);

        Assert.Empty(ViolationsIn(result, containingMethod));
    }

    private static List<AsyncViolation> ViolationsIn(FindAsyncViolationsResult result, string containingMethod) =>
        result.Violations
            .Where(v => string.Equals(v.ContainingMethod, containingMethod, StringComparison.Ordinal))
            .ToList();
}
