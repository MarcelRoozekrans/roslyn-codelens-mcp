using System.Runtime.CompilerServices;
using RoslynCodeLens;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tools;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests.Tools;

[Collection("TestSolution")]
public class FindAsyncViolationsToolTests
{
    private readonly LoadedSolution _loaded;
    private readonly SymbolResolver _resolver;

    public FindAsyncViolationsToolTests(TestSolutionFixture fixture)
    {
        _loaded = fixture.Loaded;
        _resolver = fixture.Resolver;
    }

    [Theory]
    [InlineData(AsyncViolationPattern.SyncOverAsyncResult, "GetResultViolation")]
    [InlineData(AsyncViolationPattern.SyncOverAsyncWait, "WaitViolation")]
    [InlineData(AsyncViolationPattern.SyncOverAsyncGetAwaiterGetResult, ".GetAwaiterGetResultViolation")]
    [InlineData(AsyncViolationPattern.AsyncVoid, "AsyncVoidViolation")]
    [InlineData(AsyncViolationPattern.MissingAwait, "MissingAwaitViolation")]
    [InlineData(AsyncViolationPattern.FireAndForget, "FireAndForgetViolation")]
    public void DetectsExactlyOneViolationPerPattern(AsyncViolationPattern pattern, string methodName)
    {
        var result = FindAsyncViolationsLogic.Execute(_loaded, _resolver);

        var hits = result.Violations.Where(v =>
            v.Pattern == pattern &&
            v.ContainingMethod.EndsWith(methodName, StringComparison.Ordinal)).ToList();

        Assert.Single(hits);
    }

    [Fact]
    public void DetectsConfiguredAwaiter_GetResult()
    {
        var result = FindAsyncViolationsLogic.Execute(_loaded, _resolver);

        Assert.Contains(result.Violations, v =>
            v.Pattern == AsyncViolationPattern.SyncOverAsyncGetAwaiterGetResult &&
            v.ContainingMethod.EndsWith("ConfiguredGetAwaiterGetResultViolation", StringComparison.Ordinal));
    }

    [Fact]
    public void DetectsResult_OnValueTask()
    {
        var result = FindAsyncViolationsLogic.Execute(_loaded, _resolver);

        Assert.Contains(result.Violations, v =>
            v.Pattern == AsyncViolationPattern.SyncOverAsyncResult &&
            v.ContainingMethod.EndsWith("GetResultOnValueTaskViolation", StringComparison.Ordinal));
    }

    [Fact]
    public void DoesNotFlag_ProperlyAwaited()
    {
        var result = FindAsyncViolationsLogic.Execute(_loaded, _resolver);

        Assert.DoesNotContain(result.Violations, v =>
            v.ContainingMethod.EndsWith("ProperAwait", StringComparison.Ordinal));
    }

    [Fact]
    public void DoesNotFlag_EventHandlerAsyncVoid()
    {
        var result = FindAsyncViolationsLogic.Execute(_loaded, _resolver);

        Assert.DoesNotContain(result.Violations, v =>
            v.ContainingMethod.EndsWith("EventHandler", StringComparison.Ordinal));
    }

    [Fact]
    public void DoesNotFlag_DiscardOrAssignedTask()
    {
        var result = FindAsyncViolationsLogic.Execute(_loaded, _resolver);

        Assert.DoesNotContain(result.Violations, v =>
            v.ContainingMethod.EndsWith("DiscardFireAndForget", StringComparison.Ordinal) ||
            v.ContainingMethod.EndsWith("AssignedFireAndForget", StringComparison.Ordinal));
    }

    [Fact]
    public void DoesNotFlag_ForwardingReturn()
    {
        var result = FindAsyncViolationsLogic.Execute(_loaded, _resolver);

        Assert.DoesNotContain(result.Violations, v =>
            v.ContainingMethod.EndsWith("ForwardingMethod", StringComparison.Ordinal));
    }

    [Fact]
    public void DoesNotFlag_TestProjectMembers()
    {
        // Test fixtures may contain async patterns; they must be skipped.
        // Use TestProjectDetector to determine which projects are test projects (matches production semantics).
        var result = FindAsyncViolationsLogic.Execute(_loaded, _resolver);
        var testProjectNames = RoslynCodeLens.TestDiscovery.TestProjectDetector
            .GetTestProjectIds(_loaded.Solution)
            .Select(id => _loaded.Solution.GetProject(id)!.Name)
            .ToHashSet(StringComparer.Ordinal);

        Assert.DoesNotContain(result.Violations, v => testProjectNames.Contains(v.Project));
    }

    [Fact]
    public void Summary_TotalMatchesListLength()
    {
        var result = FindAsyncViolationsLogic.Execute(_loaded, _resolver);

        Assert.Equal(result.Violations.Count, result.Summary.TotalViolations);
    }

    [Fact]
    public void Summary_ByPatternCountsAreCorrect()
    {
        var result = FindAsyncViolationsLogic.Execute(_loaded, _resolver);

        foreach (var kvp in result.Summary.ByPattern)
        {
            var actual = result.Violations.Count(v => v.Pattern.ToString() == kvp.Key);
            Assert.Equal(actual, kvp.Value);
        }
    }

    [Fact]
    public void Summary_BySeverityCountsAreCorrect()
    {
        var result = FindAsyncViolationsLogic.Execute(_loaded, _resolver);

        foreach (var kvp in result.Summary.BySeverity)
        {
            var actual = result.Violations.Count(v => v.Severity.ToString() == kvp.Key);
            Assert.Equal(actual, kvp.Value);
        }
    }

    [Fact]
    public void Violations_SortedBySeverityThenLocation()
    {
        var result = FindAsyncViolationsLogic.Execute(_loaded, _resolver);

        for (int i = 1; i < result.Violations.Count; i++)
        {
            var prev = result.Violations[i - 1];
            var curr = result.Violations[i];

            Assert.True((int)prev.Severity <= (int)curr.Severity,
                $"Severity sort violation at {i}");

            if (prev.Severity == curr.Severity)
            {
                var pathCmp = string.CompareOrdinal(prev.FilePath, curr.FilePath);
                Assert.True(pathCmp <= 0, $"FilePath sort violation at {i}");
                if (pathCmp == 0)
                    Assert.True(prev.Line <= curr.Line, $"Line sort violation at {i}");
            }
        }
    }

    [Fact]
    public void Violations_HaveLocationAndSnippet()
    {
        var result = FindAsyncViolationsLogic.Execute(_loaded, _resolver);

        foreach (var v in result.Violations)
        {
            Assert.NotEmpty(v.FilePath);
            Assert.True(v.Line > 0);
            Assert.NotEmpty(v.Project);
            Assert.NotEmpty(v.Snippet);
            Assert.NotEmpty(v.ContainingMethod);
        }
    }

    [Fact]
    public void CompletionGuard_ValueTaskFastPath_ReportsOnlyTheSlowPath()
    {
        // The repro from issue #613: the GetResult behind IsCompletedSuccessfully does not block.
        var result = CompletionGuardScan();

        var hit = Assert.Single(ViolationsIn(result, "ValueTaskFastPath"));
        Assert.Equal(AsyncViolationPattern.SyncOverAsyncGetAwaiterGetResult, hit.Pattern);
        Assert.StartsWith("Slow(vt)", hit.Snippet, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("GuardedIfIsCompleted")]
    [InlineData("GuardedAndChain")]
    [InlineData("GuardedStatusRanToCompletion")]
    [InlineData("GuardedStatusReversed")]
    [InlineData("GuardedConditionalTrueArm")]
    [InlineData("GuardedConditionalFalseArm")]
    [InlineData("GuardedEarlyReturn")]
    [InlineData("GuardedEarlyThrowBlock")]
    [InlineData("GuardedEarlyExitOrChain")]
    [InlineData("GuardedEarlyExitOuterBlock")]
    [InlineData("GuardedContinue")]
    [InlineData("GuardedElseBranch")]
    [InlineData("GuardedConfigureAwait")]
    [InlineData("GuardedAwaiterLocal")]
    [InlineData("GuardedField")]
    [InlineData("GuardedLogicalAnd")]
    [InlineData("GuardedLogicalOr")]
    [InlineData("GuardedParenthesizedAwaiter")]
    [InlineData("GuardedParenthesizedConfigureAwait")]
    [InlineData("GuardedParenthesizedStatus")]
    [InlineData("GuardedSwitchSectionEarlyExit")]
    [InlineData("GuardedWritesToOtherTargets")]
    [InlineData("GuardedReassignedBeforeCheckInCondition")]
    [InlineData("GuardedFieldOwnMembers")]
    [InlineData("GuardedFieldInertCode")]
    [InlineData("GuardedFieldAwaitItself")]
    [InlineData("GuardedFieldCallBeforeCheck")]
    [InlineData("GuardedFieldCallBeforeEarlyExit")]
    [InlineData("GuardedAwaiterField")]
    [InlineData("GuardedParameterCodeBetween")]
    [InlineData("GuardedLocalCodeBetween")]
    [InlineData("GuardedParameterYieldReturn")]
    [InlineData("PrimaryGuards.GuardedNoCall")]
    [InlineData("GuardedLambdaLocalCodeBetween")]
    [InlineData("GuardedFieldOwnAndMetadataStaticFields")]
    [InlineData("GuardedFieldCodeAfterRead")]
    [InlineData("GuardedFieldReadAsArgument")]
    [InlineData("GuardedFieldReadInConstructorArgument")]
    [InlineData("GuardedFieldCheckInsideLoop")]
    [InlineData("GuardedFieldReadIntoOutParameter")]
    [InlineData("GuardedFieldReadIntoSpanElement")]
    [InlineData("GuardedFieldIntRefLocalWriteBeforeRead")]
    [InlineData("GuardedFieldNameOfInRegion")]
    [InlineData("GuardedCapturedParameterNeverReassigned")]
    [InlineData("GuardedFieldTupleBuiltInConversion")]
    [InlineData("TaskBox.GuardedStructWriteAfterRead")]
    [InlineData("TaskBox.GuardedStructIntElementWrite")]
    [InlineData("Gen.GuardedOwnInstantiationStaticField")]
    [InlineData("GuardedFieldAfterHatIndexOnString")]
    [InlineData("GuardedFieldAwaitOptionsWithoutForceYielding")]
    [InlineData("GuardedLocalByValueExtensionProperty")]
    [InlineData("GuardedLocalReadInFinallyOuterFilterReadsOnly")]
    [InlineData("GuardedReadonlyClassValueTaskFieldCompletionCheck")]
    [InlineData("GuardedStaticReadonlyValueTaskField")]
    [InlineData("GuardedReadonlyClassFieldReadInFinallyAfterThrow")]
    [InlineData("GuardedLocalDynamicCallBetween")]
    [InlineData("GuardedLocalNullForgivingBetween")]
    [InlineData("GuardedFieldNestedTupleBoxedElement")]
    [InlineData("GuardedLocalFromScopedOut")]
    [InlineData("GuardedLocalFromScopedOutOfRefReturningCall")]
    [InlineData("GuardedLocalFromUnscopedOutReturningBool")]
    [InlineData("GuardedFieldIntRefConditionalWrite")]
    [InlineData("GuardedLocalRefConditionalOtherLocals")]
    [InlineData("GuardedFieldStringConcatenationAssignment")]
    [InlineData("GuardedFieldConcatenationFormatsAfterRead")]
    [InlineData("GuardedFieldCoalesceTupleBuiltInConversion")]
    [InlineData("GuardedLocalDeclaredByOutVarInLambda")]
    [InlineData("GuardedLocalDeclaredByTupleDeconstructionInLambda")]
    [InlineData("GuardedFieldUserPlusCompoundAssignmentOfRead")]
    [InlineData("GuardedFieldObjectConcatenationTargetHoldsRead")]
    [InlineData("GuardedFieldIntSubtractAssignment")]
    [InlineData("EarlyBox.GuardedStaticFieldOfStructWithStaticCtorInStaticMethod")]
    public void CompletionGuard_SkipsReadOfCompletedReceiver(string methodName)
    {
        var result = CompletionGuardScan();

        Assert.Empty(ViolationsIn(result, methodName));
    }

    [Theory]
    [InlineData("UnguardedWrongReceiver", AsyncViolationPattern.SyncOverAsyncGetAwaiterGetResult)]
    [InlineData("UnguardedOrChain", AsyncViolationPattern.SyncOverAsyncGetAwaiterGetResult)]
    [InlineData("UnguardedNegatedOnTrueBranch", AsyncViolationPattern.SyncOverAsyncGetAwaiterGetResult)]
    [InlineData("UnguardedConditionalFalseArm", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedElseOfPositiveGuard", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedStatusOtherValue", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedIfWithoutExit", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedEarlyExitWithElse", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedEmptyExitBlock", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedReadBeforeExit", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedReassignedInBranch", AsyncViolationPattern.SyncOverAsyncGetAwaiterGetResult)]
    [InlineData("UnguardedReassignedAfterExit", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedInsideLambda", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedAwaiterFromCall", AsyncViolationPattern.SyncOverAsyncGetAwaiterGetResult)]
    [InlineData("UnguardedProperty", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedOtherFlags", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedAwaiterFromQualifiedCall", AsyncViolationPattern.SyncOverAsyncGetAwaiterGetResult)]
    [InlineData("UnguardedCustomGetAwaiter", AsyncViolationPattern.SyncOverAsyncGetAwaiterGetResult)]
    [InlineData("UnguardedCustomConfigureAwait", AsyncViolationPattern.SyncOverAsyncGetAwaiterGetResult)]
    [InlineData("UnguardedUserDefinedAnd", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedUserDefinedAndRightOperand", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedSwitchGuardInOtherSection", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedGotoPastEarlyExit", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedGotoBetweenExitAndRead", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedReassignedInCondition", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedReassignedInEarlyExitCondition", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedHiddenIsCompleted", AsyncViolationPattern.SyncOverAsyncGetAwaiterGetResult)]
    [InlineData("UnguardedHiddenIsCompletedSuccessfully", AsyncViolationPattern.SyncOverAsyncGetAwaiterGetResult)]
    [InlineData("UnguardedHiddenStatus", AsyncViolationPattern.SyncOverAsyncGetAwaiterGetResult)]
    [InlineData("UnguardedWrittenByLocalFunction", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedWrittenByLambda", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedDeconstructionWrite", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedStaticFieldWrittenQualified", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldWrittenThroughOtherInstance", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedWrittenThroughRefLocal", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedWrittenThroughRefField", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldMethodCall", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedStaticFieldMethodCall", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldLocalFunctionCall", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldDelegateInvocation", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldObjectCreation", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldPropertyGetter", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldPropertySetter", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldIndexerGetter", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldIndexerSetter", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldEventAdd", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldEventRemove", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldUserBinaryOperator", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldUserUnaryOperator", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldUserIncrement", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldUserCompoundAssignment", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldUserConversion", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldUserDeconstruct", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldPositionalPattern", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldStaticFrameworkProperty", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldStringConcatenation", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldInterpolationHole", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedStaticFieldInterpolatedStringHandler", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldAwaitOther", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldYieldReturn", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldForeach", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldUsing", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldCallInCondition", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldCallInEarlyExitCondition", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldCallAfterEarlyExit", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldCallInLogicalAnd", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldCallInConditionalArm", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldCallInElseBranch", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedAwaiterFieldMethodCall", AsyncViolationPattern.SyncOverAsyncGetAwaiterGetResult)]
    [InlineData("UnguardedRefParameterAlias", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedInParameterAlias", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedRefLocalAlias", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("PrimaryGuards.UnguardedMethodCall", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("TaskSlot.UnguardedRefFieldAlias", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldUserConversionInCondition", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldUserConversionInEarlyExitCondition", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldTupleUserConversion", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldDynamicOperator", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldDynamicConversion", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldDynamicConcatenation", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedStaticFieldTypeInitializer", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldAwaitHiddenGetAwaiter", AsyncViolationPattern.SyncOverAsyncGetAwaiterGetResult)]
    [InlineData("UnguardedAwaiterFieldAwaitExtension", AsyncViolationPattern.SyncOverAsyncGetAwaiterGetResult)]
    [InlineData("UnguardedFieldWrittenThroughRefParameter", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldWrittenThroughOutParameter", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldWrittenThroughRefLocal", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("TaskBox.UnguardedStructThisAssignment", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedCapturedLocalWrittenByResumedMethod", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldCallBeforeReadInSameStatement", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldCallAfterReadInLoop", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldCallAfterReadWithBackwardGoto", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldReadInObjectInitializer", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedStaticFieldReadInInterpolatedStringHandler", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldCallAfterReadInLoopAfterEarlyExit", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldCallAfterReadInLoopAsIfBody", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldCallAfterReadInDoLoopAsIfBody", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldReadInForConditionCallInBody", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldReadInForIncrementorCallInBody", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldCallInForIncrementorReadInBody", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedLocalWrittenThroughRefLocal", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedLocalWrittenThroughScopedRefLocal", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedLocalWrittenThroughReturnedRef", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldUserConditionalAndBeforeRead", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldUserConditionalOrBeforeRead", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldCompoundInConversionBeforeRead", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedParameterReadInDeferredQuery", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("TaskBox.UnguardedStructArrayElementWrite", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("TaskBox.UnguardedStructHolderFieldWrite", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("Inner.UnguardedOuterTypeStaticField", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("Inner.UnguardedOuterTypeStaticEvent", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("Gen.UnguardedOtherInstantiationStaticField", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldNullableTupleUserConversion", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldNestedTupleUserConversion", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldWrittenThroughGenericRefParameter", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedCapturedLocalRefWriteOfSameType", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("PrimaryBox.UnguardedArrayElementWrite", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldWrittenThroughConstructedGenericRef", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("GenTaskHolder.UnguardedGenericFieldWrittenThroughClosedRef", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldWrittenThroughRefWithOtherTupleNames", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldWrittenThroughRefDynamicTypeArgument", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("GenBox.UnguardedRefParameterOfOtherConstruction", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("GenBox.UnguardedArrayElementOfOtherConstruction", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedCapturedLocalRedeclaredByBackwardGoto", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedLocalReplacedByRefExtension", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedLocalReplacedByRefExtensionBlock", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedCapturedValueTaskReplacedByRefExtension", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldDynamicTupleElementConversion", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldNullableSourceTupleUserConversion", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldNestedNullableSourceTupleUserConversion", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("LazyInit.UnguardedOwnBeforeFieldInitStaticField", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedValueTaskFieldCompletionCheck", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedValueTaskFieldEarlyExit", AsyncViolationPattern.SyncOverAsyncGetAwaiterGetResult)]
    [InlineData("UnguardedValueTaskAwaiterField", AsyncViolationPattern.SyncOverAsyncGetAwaiterGetResult)]
    [InlineData("UnguardedFieldAwaitForceYielding", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldAwaitOptionsNotConstant", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldStaticFieldOfReferencedAssembly", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedLocalReplacedByRefExtensionPropertySetter", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedLocalReplacedByRefExtensionPropertyGetter", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedLocalReplacedByExtensionIncrement", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedLocalReplacedByRefExtensionDecrement", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedLocalAliasedThroughRefExtensionProperty", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedLocalReadInFinallyAfterOuterFilterWrite", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedLocalReadInFinallyAfterEarlyExitOuterFilterWrite", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldReadInFinallyAfterThrow", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedVolatileField", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("ReadonlyBox.UnguardedReadonlyStructValueTaskField", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldReadInCatchAfterThrow", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldReadAfterCaughtThrow", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedLocalReplacedByRefExtensionPropertyPattern", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedLocalReplacedByRefExtensionPropertyInSwitchExpression", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedLocalReplacedByRefExtensionPropertyInSwitchStatement", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedLocalReplacedByRefExtensionPostfixDecrement", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldNestedTupleToUserType", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedLocalAliasedThroughUnscopedOutReturn", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedLocalAliasedThroughUnscopedOutExistingLocal", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedLocalAliasedThroughUnscopedOutSpan", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldAliasedThroughUnscopedOutReturn", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldNestedTupleToNullableTupleUserConversion", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldWrittenThroughRefConditional", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldWrittenThroughRefConditionalCoalesce", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldObjectConcatenationAssignment", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldObjectConcatenationAssignmentOfRead", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldConcatenationFormatsLeftBeforeRead", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldCoalesceTupleUserConversion", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedLocalWrittenThroughTypedReference", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedLocalWrittenThroughSuppressedRef", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("LateBox.UnguardedOwnStaticFieldOfStructBeforeTypeInit", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedFieldCoalesceUserConversion", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedLocalOutToDynamicCall", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedLocalAliasedThroughRefStructConstructorOut", AsyncViolationPattern.SyncOverAsyncResult)]
    [InlineData("UnguardedLocalOutToGenericRefStructReturn", AsyncViolationPattern.SyncOverAsyncResult)]
    public void CompletionGuard_StillReportsReadTheGuardDoesNotCover(string methodName, AsyncViolationPattern pattern)
    {
        var result = CompletionGuardScan();

        var hit = Assert.Single(ViolationsIn(result, methodName));
        Assert.Equal(pattern, hit.Pattern);
        Assert.Equal(AsyncViolationSeverity.Error, hit.Severity);
    }

    // The completion-guard tests only read the result, so one scan of the shared solution serves
    // them all, and a new fixture row adds an assertion, not a scan.
    private static readonly ConditionalWeakTable<LoadedSolution, FindAsyncViolationsResult> CompletionGuardScans = new();

    private FindAsyncViolationsResult CompletionGuardScan() =>
        CompletionGuardScans.GetValue(_loaded, loaded => FindAsyncViolationsLogic.Execute(loaded, _resolver));

    // A name without a type is a method of CompletionGuards.
    private static List<AsyncViolation> ViolationsIn(FindAsyncViolationsResult result, string methodName)
    {
        var qualified = methodName.Contains('.', StringComparison.Ordinal) ? methodName : "CompletionGuards." + methodName;
        return result.Violations
            .Where(v => string.Equals(v.ContainingMethod, qualified, StringComparison.Ordinal))
            .ToList();
    }

    [Fact]
    public void LinkedFile_InTwoCompilations_ReportsOneViolation()
    {
        // One physical file, two compilations — a linked file, or equivalently one project
        // multi-targeted across two frameworks. The scan must report what is written once, not once
        // per compilation the file happens to be compiled into.
        var (loaded, resolver) = RenameTestWorkspace.Create(
            ("ProjA", [("Shared.cs", LinkedViolation)]),
            ("ProjB", [("Shared.cs", LinkedViolation)]));

        var result = FindAsyncViolationsLogic.Execute(loaded, resolver);

        Assert.Single(result.Violations);
        Assert.Equal(AsyncViolationPattern.SyncOverAsyncResult, result.Violations[0].Pattern);
    }

    private const string LinkedViolation = """
        using System.Threading.Tasks;

        namespace Linked;

        public class Blocking
        {
            public int Block(Task<int> work) => work.Result;
        }
        """;
}
