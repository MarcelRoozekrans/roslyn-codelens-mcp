using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace AsyncFixture;

// Blocking reads behind a completion check, issue #613. Methods named Guarded* hold only reads
// that run once the receiver is complete and must report nothing. Methods named Unguarded* hold
// exactly one read find_async_violations must still report.
public class CompletionGuards
{
    private Task<int> _task = Task.FromResult(1);

    private static Task<int> s_task = Task.FromResult(1);

    // Not beforefieldinit: the static initializers have run before any instance or static member
    // is used, so reading the type's own static fields runs nothing.
    static CompletionGuards()
    {
    }

    private bool _ready = true;

    private static bool Ready => true;

    private Task<int> TaskProperty => _task;

    private static async Task<int> Slow(ValueTask<int> vt) => await vt;

    private static Task<int> Other() => Task.FromResult(2);

    // ============ GUARDED (must NOT be flagged) ============

    // The repro from the issue: the fast path is skipped, the slow path is reported.
    public static int ValueTaskFastPath(ValueTask<int> vt)
    {
        if (vt.IsCompletedSuccessfully)
            return vt.GetAwaiter().GetResult();
        return Slow(vt).GetAwaiter().GetResult();
    }

    public static int GuardedIfIsCompleted(Task<int> t)
    {
        if (t.IsCompleted)
        {
            return t.GetAwaiter().GetResult();
        }
        return 0;
    }

    public static int GuardedAndChain(Task<int> t, bool flag)
    {
        if (flag && (t.IsCompleted && t.Id > 0))
            return t.GetAwaiter().GetResult();
        return 0;
    }

    public static int GuardedStatusRanToCompletion(Task<int> t)
    {
        if (t.Status == TaskStatus.RanToCompletion)
            return t.GetAwaiter().GetResult();
        return 0;
    }

    public static int GuardedStatusReversed(Task<int> t)
    {
        if (TaskStatus.RanToCompletion == t.Status)
            return t.Result;
        return 0;
    }

    public static int GuardedConditionalTrueArm(ValueTask<int> vt) =>
        vt.IsCompletedSuccessfully ? vt.GetAwaiter().GetResult() : 0;

    public static int GuardedConditionalFalseArm(ValueTask<int> vt) =>
        !vt.IsCompleted ? 0 : vt.Result;

    public static int GuardedEarlyReturn(Task<int> t)
    {
        if (!t.IsCompleted) return -1;
        Console.WriteLine();
        return t.GetAwaiter().GetResult();
    }

    public static int GuardedEarlyThrowBlock(Task<int> t)
    {
        if (t.Status != TaskStatus.RanToCompletion)
        {
            Console.WriteLine();
            throw new InvalidOperationException();
        }
        return t.Result;
    }

    public static int GuardedEarlyExitOrChain(Task<int> t, bool flag)
    {
        if (flag || !t.IsCompletedSuccessfully)
            return 0;
        return t.Result;
    }

    public static int GuardedEarlyExitOuterBlock(Task<int> t, bool flag)
    {
        if (!t.IsCompleted) return 0;
        if (flag)
        {
            return (t).Result;
        }
        return 1;
    }

    public static int GuardedContinue(List<Task<int>> tasks)
    {
        var sum = 0;
        foreach (var t in tasks)
        {
            if (!t.IsCompleted) continue;
            sum += t.Result;
        }
        return sum;
    }

    public static int GuardedElseBranch(Task<int> t)
    {
        int value;
        if (!t.IsCompleted)
        {
            value = 0;
        }
        else
        {
            value = t.Result;
        }
        return value;
    }

    public static int GuardedConfigureAwait(Task<int> t)
    {
        if (t.IsCompleted)
            return t.ConfigureAwait(false).GetAwaiter().GetResult();
        return 0;
    }

    public static int GuardedAwaiterLocal(Task<int> t)
    {
        var awaiter = t.GetAwaiter();
        if (awaiter.IsCompleted)
            return awaiter.GetResult();
        return 0;
    }

    public int GuardedField()
    {
        if (this._task.IsCompleted)
            return _task.Result;
        return 0;
    }

    public static bool GuardedLogicalAnd(Task<bool> t) => t.IsCompleted && t.Result;

    public static bool GuardedLogicalOr(Task<bool> t) => !t.IsCompleted || t.GetAwaiter().GetResult();

    public static int GuardedParenthesizedAwaiter(Task<int> t)
    {
        if (t.IsCompleted)
            return (t.GetAwaiter()).GetResult();
        return 0;
    }

    public static int GuardedParenthesizedConfigureAwait(Task<int> t)
    {
        if (t.IsCompleted)
            return (t.ConfigureAwait(false)).GetAwaiter().GetResult();
        return 0;
    }

    public static int GuardedParenthesizedStatus(Task<int> t)
    {
        if ((t.Status) == (TaskStatus.RanToCompletion))
            return t.Result;
        return 0;
    }

    public static int GuardedSwitchSectionEarlyExit(Task<int> t, int kind)
    {
        switch (kind)
        {
            case 0:
                if (!t.IsCompleted) break;
                return t.Result;
            default:
                return 1;
        }
        return 2;
    }

    public static int GuardedWritesToOtherTargets(Task<int> t)
    {
        int first;
        var slots = new int[1];
        if (t.IsCompleted)
        {
            (first, var second) = (1, 2);
            slots[0] = first;
            return t.Result + slots[0] + second;
        }
        return 0;
    }

    // The write runs before the check that proves the new task complete.
    public static int GuardedReassignedBeforeCheckInCondition(Task<int> t, Task<int> pending)
    {
        if ((t = pending) != null && t.IsCompleted)
            return t.Result;
        return 0;
    }

    // ============ UNGUARDED (each must be flagged exactly once) ============

    public static int UnguardedWrongReceiver(Task<int> a, Task<int> b)
    {
        if (a.IsCompleted)
            return b.GetAwaiter().GetResult();
        return 0;
    }

    public static int UnguardedOrChain(Task<int> t, bool flag)
    {
        if (flag || t.IsCompleted)
            return t.GetAwaiter().GetResult();
        return 0;
    }

    public static int UnguardedNegatedOnTrueBranch(Task<int> t)
    {
        if (!t.IsCompleted)
            return t.GetAwaiter().GetResult();
        return 0;
    }

    public static int UnguardedConditionalFalseArm(Task<int> t) =>
        t.IsCompleted ? 0 : t.Result;

    public static int UnguardedElseOfPositiveGuard(Task<int> t)
    {
        if (t.IsCompleted)
            return 0;
        else
            return t.Result;
    }

    public static int UnguardedStatusOtherValue(Task<int> t)
    {
        if (t.Status == TaskStatus.Faulted)
            return 0;
        return t.Result;
    }

    public static int UnguardedIfWithoutExit(Task<int> t)
    {
        if (!t.IsCompleted)
            Console.WriteLine();
        return t.Result;
    }

    // Conservative: an if with an else is not treated as an early exit.
    public static int UnguardedEarlyExitWithElse(Task<int> t)
    {
        if (!t.IsCompleted)
            return 0;
        else
            Console.WriteLine();
        return t.Result;
    }

    public static int UnguardedEmptyExitBlock(Task<int> t)
    {
        if (!t.IsCompleted)
        {
        }
        return t.Result;
    }

    public static int UnguardedReadBeforeExit(Task<int> t)
    {
        var value = t.Result;
        if (!t.IsCompleted) return 0;
        return value;
    }

    public static int UnguardedReassignedInBranch(Task<int> t)
    {
        if (t.IsCompleted)
        {
            t = Other();
            return t.GetAwaiter().GetResult();
        }
        return 0;
    }

    public static int UnguardedReassignedAfterExit(Task<int> t)
    {
        if (!t.IsCompleted) return 0;
        Replace(ref t);
        return t.Result;
    }

    // Conservative: a lambda may run after the captured receiver has been reassigned.
    public static int UnguardedInsideLambda(Task<int> t)
    {
        if (t.IsCompleted)
        {
            Func<int> read = () => t.Result;
            return read();
        }
        return 0;
    }

    public static int UnguardedAwaiterFromCall(Task<int> t)
    {
        if (t.IsCompleted)
            return AwaiterOf(t).GetResult();
        return 0;
    }

    public int UnguardedProperty()
    {
        if (TaskProperty.IsCompleted)
            return TaskProperty.Result;
        return 0;
    }

    public int UnguardedOtherFlags(Task<int> t)
    {
        if (this._ready && CompletionGuards.Ready)
            return t.Result;
        return 0;
    }

    public static int UnguardedAwaiterFromQualifiedCall(Task<int> t)
    {
        if (t.IsCompleted)
            return CompletionGuards.AwaiterOf(t).GetResult();
        return 0;
    }

    // An extension GetAwaiter or ConfigureAwait can hand back another task's awaiter.
    public static int UnguardedCustomGetAwaiter(Task<int> t, Task<int> pending)
    {
        if (t.IsCompleted)
            return t.GetAwaiter(pending).GetResult();
        return 0;
    }

    public static int UnguardedCustomConfigureAwait(Task<int> t, Task<int> pending)
    {
        if (t.IsCompleted)
            return t.ConfigureAwait(pending).GetAwaiter().GetResult();
        return 0;
    }

    // A user-defined && runs its right operand, and its branch, whatever the left operand says.
    public static int UnguardedUserDefinedAnd(Task<int> t)
    {
        if (t.IsCompleted && new Flag(false))
            return t.Result;
        return 0;
    }

    public static Flag UnguardedUserDefinedAndRightOperand(Task<int> t) =>
        t.IsCompleted && new Flag(t.Result > 0);

    public static int UnguardedSwitchGuardInOtherSection(Task<int> t, int kind)
    {
        switch (kind)
        {
            case 0:
                if (!t.IsCompleted) return 0;
                goto case 1;
            case 1:
                return t.Result;
            default:
                return 2;
        }
    }

    public static int UnguardedGotoPastEarlyExit(Task<int> t, bool skip)
    {
        if (skip) goto Read;
        if (!t.IsCompleted) return 0;
        Read:
        return t.Result;
    }

    public static int UnguardedGotoBetweenExitAndRead(Task<int> t, bool skip)
    {
        if (skip) goto Log;
        if (!t.IsCompleted) return 0;
        Log:
        Console.WriteLine();
        return t.Result;
    }

    public static int UnguardedReassignedInCondition(Task<int> t, Task<int> pending)
    {
        if (t.IsCompleted && (t = pending) != null)
            return t.Result;
        return 0;
    }

    public static int UnguardedReassignedInEarlyExitCondition(Task<int> t, Task<int> pending)
    {
        if (!t.IsCompleted || (t = pending) == null)
            return 0;
        return t.Result;
    }

    // A subclass can hide the completion members with its own.
    public static int UnguardedHiddenIsCompleted(EagerTask t)
    {
        if (t.IsCompleted)
            return t.GetAwaiter().GetResult();
        return 0;
    }

    public static int UnguardedHiddenIsCompletedSuccessfully(EagerTask t)
    {
        if (t.IsCompletedSuccessfully)
            return t.GetAwaiter().GetResult();
        return 0;
    }

    public static int UnguardedHiddenStatus(EagerTask t)
    {
        if (t.Status == TaskStatus.RanToCompletion)
            return t.GetAwaiter().GetResult();
        return 0;
    }

    public static int UnguardedWrittenByLocalFunction(Task<int> t, Task<int> pending)
    {
        void Swap() => t = pending;
        if (t.IsCompleted)
        {
            Swap();
            return t.Result;
        }
        return 0;
    }

    public static int UnguardedWrittenByLambda(Task<int> t, Task<int> pending)
    {
        Action swap = () => t = pending;
        if (t.IsCompleted)
        {
            swap();
            return t.Result;
        }
        return 0;
    }

    public static int UnguardedDeconstructionWrite(Task<int> t, Task<int> pending)
    {
        if (t.IsCompleted)
        {
            (t, _) = (pending, 0);
            return t.Result;
        }
        return 0;
    }

    public static int UnguardedStaticFieldWrittenQualified(Task<int> pending)
    {
        if (s_task.IsCompleted)
        {
            CompletionGuards.s_task = pending;
            return s_task.Result;
        }
        return 0;
    }

    // Conservative: another reference may be this one.
    public int UnguardedFieldWrittenThroughOtherInstance(CompletionGuards other, Task<int> pending)
    {
        if (_task.IsCompleted)
        {
            other._task = pending;
            return _task.Result;
        }
        return 0;
    }

    public static int UnguardedWrittenThroughRefLocal(Task<int> t, Task<int> pending)
    {
        ref Task<int> slot = ref t;
        if (t.IsCompleted)
        {
            slot = pending;
            return t.Result;
        }
        return 0;
    }

    public static int UnguardedWrittenThroughRefField(Task<int> t, Task<int> pending)
    {
        var slot = new TaskSlot(ref t);
        if (t.IsCompleted)
        {
            slot.Set(pending);
            return t.Result;
        }
        return 0;
    }

    // ============ CODE BETWEEN THE CHECK AND THE READ ============

    // Another member can reassign a field, so for a field receiver any code that may run between
    // the check and the read declines the guard. Each Unguarded* method below runs one such piece.

    private TaskAwaiter<int> _awaiter = Task.FromResult(1).GetAwaiter();

    private static Task<int> Pending() => new TaskCompletionSource<int>().Task;

    private void Reset()
    {
        _task = Pending();
        _awaiter = _task.GetAwaiter();
    }

    internal static void ResetShared() => s_task = Pending();

    private bool Check()
    {
        Reset();
        return true;
    }

    private int Peek()
    {
        Reset();
        return 0;
    }

    private int Mode
    {
        get { Reset(); return 0; }
        set => Reset();
    }

    private int this[int index]
    {
        get { Reset(); return index; }
        set => Reset();
    }

    private event EventHandler? Changed
    {
        add => Reset();
        remove => Reset();
    }

    // The maintainer's repro on the PR.
    public int UnguardedFieldMethodCall()
    {
        if (_task.IsCompleted)
        {
            Reset();
            return _task.Result;
        }
        return 0;
    }

    public static int UnguardedStaticFieldMethodCall()
    {
        if (s_task.IsCompleted)
        {
            ResetShared();
            return s_task.Result;
        }
        return 0;
    }

    public int UnguardedFieldLocalFunctionCall()
    {
        void Refresh() => Reset();
        if (_task.IsCompleted)
        {
            Refresh();
            return _task.Result;
        }
        return 0;
    }

    public int UnguardedFieldDelegateInvocation(Action reset)
    {
        if (_task.IsCompleted)
        {
            reset();
            return _task.Result;
        }
        return 0;
    }

    public int UnguardedFieldObjectCreation()
    {
        if (_task.IsCompleted)
        {
            _ = new Hook(Reset);
            return _task.Result;
        }
        return 0;
    }

    public int UnguardedFieldPropertyGetter()
    {
        if (_task.IsCompleted)
        {
            var mode = Mode;
            return _task.Result + mode;
        }
        return 0;
    }

    public int UnguardedFieldPropertySetter()
    {
        if (_task.IsCompleted)
        {
            Mode = 1;
            return _task.Result;
        }
        return 0;
    }

    public int UnguardedFieldIndexerGetter()
    {
        if (_task.IsCompleted)
        {
            var slot = this[0];
            return _task.Result + slot;
        }
        return 0;
    }

    public int UnguardedFieldIndexerSetter()
    {
        if (_task.IsCompleted)
        {
            this[0] = 1;
            return _task.Result;
        }
        return 0;
    }

    public int UnguardedFieldEventAdd(EventHandler handler)
    {
        if (_task.IsCompleted)
        {
            Changed += handler;
            return _task.Result;
        }
        return 0;
    }

    public int UnguardedFieldEventRemove(EventHandler handler)
    {
        if (_task.IsCompleted)
        {
            Changed -= handler;
            return _task.Result;
        }
        return 0;
    }

    public int UnguardedFieldUserBinaryOperator(Hook hook)
    {
        if (_task.IsCompleted)
        {
            var sum = hook + hook;
            return _task.Result;
        }
        return 0;
    }

    public int UnguardedFieldUserUnaryOperator(Hook hook)
    {
        if (_task.IsCompleted)
        {
            var negated = -hook;
            return _task.Result;
        }
        return 0;
    }

    public int UnguardedFieldUserIncrement(Hook hook)
    {
        if (_task.IsCompleted)
        {
            hook++;
            return _task.Result;
        }
        return 0;
    }

    public int UnguardedFieldUserCompoundAssignment(Hook hook)
    {
        if (_task.IsCompleted)
        {
            hook += hook;
            return _task.Result;
        }
        return 0;
    }

    public int UnguardedFieldUserConversion(Action reset)
    {
        if (_task.IsCompleted)
        {
            Hook converted = reset;
            return _task.Result;
        }
        return 0;
    }

    public int UnguardedFieldUserDeconstruct(Hook hook)
    {
        if (_task.IsCompleted)
        {
            var (first, second) = hook;
            return _task.Result + first + second;
        }
        return 0;
    }

    public int UnguardedFieldPositionalPattern(Hook hook)
    {
        if (_task.IsCompleted)
        {
            if (hook is (0, 0)) return -1;
            return _task.Result;
        }
        return 0;
    }

    // Conservative: only the receiver's own framework properties are trusted, not static ones.
    public int UnguardedFieldStaticFrameworkProperty()
    {
        if (_task.IsCompleted)
        {
            var current = Task.CurrentId;
            return _task.Result;
        }
        return 0;
    }

    // String concatenation and interpolation call the value's ToString.
    public int UnguardedFieldStringConcatenation(Hook hook)
    {
        if (_task.IsCompleted)
        {
            var text = "value " + hook;
            return _task.Result;
        }
        return 0;
    }

    public int UnguardedFieldInterpolationHole(Hook hook)
    {
        if (_task.IsCompleted)
        {
            var text = $"value {hook}";
            return _task.Result;
        }
        return 0;
    }

    public static int UnguardedStaticFieldInterpolatedStringHandler()
    {
        if (s_task.IsCompleted)
        {
            ResettingHandler message = $"value {1}";
            return s_task.Result;
        }
        return 0;
    }

    // Other code runs while the method is suspended.
    public async Task<int> UnguardedFieldAwaitOther(Task other)
    {
        if (_task.IsCompleted)
        {
            await other;
            return _task.Result;
        }
        return 0;
    }

    // The caller runs between the two yields.
    public IEnumerable<int> UnguardedFieldYieldReturn()
    {
        if (_task.IsCompleted)
        {
            yield return 0;
            yield return _task.Result;
        }
    }

    public int UnguardedFieldForeach(IEnumerable<int> values)
    {
        if (_task.IsCompleted)
        {
            var sum = 0;
            foreach (var value in values)
                sum += value;
            return _task.Result + sum;
        }
        return 0;
    }

    public int UnguardedFieldUsing(IDisposable resource)
    {
        if (_task.IsCompleted)
        {
            using (resource)
            {
            }
            return _task.Result;
        }
        return 0;
    }

    public int UnguardedFieldCallInCondition()
    {
        if (_task.IsCompleted && Check())
            return _task.Result;
        return 0;
    }

    public int UnguardedFieldCallInEarlyExitCondition()
    {
        if (!_task.IsCompleted || !Check())
            return 0;
        return _task.Result;
    }

    public int UnguardedFieldCallAfterEarlyExit()
    {
        if (!_task.IsCompleted) return 0;
        Reset();
        return _task.Result;
    }

    public bool UnguardedFieldCallInLogicalAnd() => _task.IsCompleted && Check() && _task.Result > 0;

    public int UnguardedFieldCallInConditionalArm() => _task.IsCompleted ? Peek() + _task.Result : 0;

    public int UnguardedFieldCallInElseBranch()
    {
        if (!_task.IsCompleted)
            return 0;
        else
            return Peek() + _task.Result;
    }

    public int UnguardedAwaiterFieldMethodCall()
    {
        if (_awaiter.IsCompleted)
        {
            Reset();
            return _awaiter.GetResult();
        }
        return 0;
    }

    // A ref receiver aliases storage the guard cannot follow: here t may be ref _task.
    public int UnguardedRefParameterAlias(ref Task<int> t, Task<int> pending)
    {
        if (t.IsCompleted)
        {
            _task = pending;
            return t.Result;
        }
        return 0;
    }

    public int UnguardedInParameterAlias(in Task<int> t, Task<int> pending)
    {
        if (t.IsCompleted)
        {
            _task = pending;
            return t.Result;
        }
        return 0;
    }

    public int UnguardedRefLocalAlias(Task<int> pending)
    {
        ref var t = ref _task;
        if (t.IsCompleted)
        {
            _task = pending;
            return t.Result;
        }
        return 0;
    }

    // ============ REVIEW ROUND: MORE WAYS OTHER CODE RUNS ============

    private RedirectingTask _redirecting = new(() => 1);

    private static bool Validate(int value) => value > 0;

    private static int Combine(int first, int second) => first + second;

    private static ref Task<int> SlotOf(CompletionGuards guards) => ref guards._task;

    // An implicit conversion to bool runs user code inside the condition.
    public int UnguardedFieldUserConversionInCondition(Gate gate)
    {
        if (_task.IsCompleted && gate)
            return _task.Result;
        return 0;
    }

    public int UnguardedFieldUserConversionInEarlyExitCondition(Gate gate)
    {
        if (!_task.IsCompleted || gate)
            return 0;
        return _task.Result;
    }

    // The tuple conversion converts its first element with a user-defined operator.
    public int UnguardedFieldTupleUserConversion((Action, int) pair)
    {
        if (_task.IsCompleted)
        {
            (Hook, int) converted = pair;
            return _task.Result;
        }
        return 0;
    }

    public int UnguardedFieldDynamicOperator(dynamic hook)
    {
        if (_task.IsCompleted)
        {
            var sum = hook + hook;
            return _task.Result;
        }
        return 0;
    }

    public int UnguardedFieldDynamicConversion(dynamic hook)
    {
        if (_task.IsCompleted)
        {
            int converted = hook;
            return _task.Result;
        }
        return 0;
    }

    public int UnguardedFieldDynamicConcatenation(dynamic hook)
    {
        if (_task.IsCompleted)
        {
            var text = "value " + hook;
            return _task.Result;
        }
        return 0;
    }

    // The first read of Registry runs its static constructor.
    public static int UnguardedStaticFieldTypeInitializer()
    {
        if (s_task.IsCompleted)
        {
            var count = Registry.Count;
            return s_task.Result + count;
        }
        return 0;
    }

    // The awaits bind a GetAwaiter that is not the framework's.
    public async Task<int> UnguardedFieldAwaitHiddenGetAwaiter()
    {
        if (_redirecting.IsCompleted)
        {
            var first = await _redirecting;
            return first + _redirecting.ConfigureAwait(false).GetAwaiter().GetResult();
        }
        return 0;
    }

    public async Task<int> UnguardedAwaiterFieldAwaitExtension()
    {
        if (_awaiter.IsCompleted)
        {
            var first = await _awaiter;
            return first + _awaiter.GetResult();
        }
        return 0;
    }

    // Each target may be another name for _task, or for this whole instance.
    public int UnguardedFieldWrittenThroughRefParameter(ref Task<int> slot, Task<int> pending)
    {
        if (_task.IsCompleted)
        {
            slot = pending;
            return _task.Result;
        }
        return 0;
    }

    public int UnguardedFieldWrittenThroughOutParameter(out Task<int> slot, Task<int> pending)
    {
        if (_task.IsCompleted)
        {
            slot = pending;
            return _task.Result;
        }
        slot = pending;
        return 0;
    }

    public int UnguardedFieldWrittenThroughRefLocal(Task<int> pending)
    {
        ref var slot = ref SlotOf(this);
        if (_task.IsCompleted)
        {
            slot = pending;
            return _task.Result;
        }
        return 0;
    }

    // The method assigns t after capturing it, so other code can replace t, and the lambda calls
    // gate.SetResult between its check and its read. A continuation that SetResult resumed inline
    // could assign t there. Here read() runs before the method awaits, so nothing does, but the
    // guard cannot tell, and reports the read.
    public async Task<int> UnguardedCapturedLocalWrittenByResumedMethod(
        Task<int> t, Task<int> pending, TaskCompletionSource<bool> gate)
    {
        Func<int> read = () =>
        {
            if (t.IsCompleted)
            {
                gate.SetResult(true);
                return t.Result;
            }
            return 0;
        };
        var first = read();
        await gate.Task;
        t = pending;
        return first;
    }

    public int GuardedLambdaLocalCodeBetween()
    {
        Func<int> read = () =>
        {
            var local = Other();
            if (local.IsCompleted)
            {
                Reset();
                return local.Result;
            }
            return 0;
        };
        return read();
    }

    public int GuardedFieldOwnAndMetadataStaticFields()
    {
        if (_task.IsCompleted)
        {
            var empty = string.Empty;
            var shared = s_task;
            return shared == null || empty is null ? 0 : _task.Result;
        }
        return 0;
    }

    // Code that runs only after the read cannot change what the read returns.
    public int GuardedFieldCodeAfterRead()
    {
        if (_task.IsCompleted)
        {
            var result = _task.Result;
            Console.WriteLine(result);
            return result;
        }
        return 0;
    }

    public bool GuardedFieldReadAsArgument() => _task.IsCompleted && Validate(_task.Result);

    public ValueTask<int> GuardedFieldReadInConstructorArgument()
    {
        if (_task.IsCompleted)
            return new ValueTask<int>(_task.Result);
        return new ValueTask<int>(_task);
    }

    public int UnguardedFieldCallBeforeReadInSameStatement()
    {
        if (_task.IsCompleted)
            return Combine(Peek(), _task.Result);
        return 0;
    }

    public int UnguardedFieldCallAfterReadInLoop()
    {
        if (_task.IsCompleted)
        {
            var sum = 0;
            while (sum < 10)
            {
                sum += _task.Result;
                Reset();
            }
            return sum;
        }
        return 0;
    }

    public int UnguardedFieldCallAfterReadWithBackwardGoto()
    {
        if (_task.IsCompleted)
        {
            var count = 0;
            Again:
            count += _task.Result;
            Reset();
            if (count < 10) goto Again;
            return count;
        }
        return 0;
    }

    // The constructor runs before the initializer that holds the read.
    public int UnguardedFieldReadInObjectInitializer()
    {
        if (_task.IsCompleted)
        {
            var box = new Hook(Reset) { Value = _task.Result };
            return box.Value;
        }
        return 0;
    }

    // The handler's constructor runs before its holes.
    public static int UnguardedStaticFieldReadInInterpolatedStringHandler()
    {
        if (s_task.IsCompleted)
        {
            ResettingHandler message = $"{s_task.Result} is the value";
        }
        return 0;
    }

    // ============ REVIEW ROUND 3: A LOOP THAT IS THE REGION, AND REFS TO A LOCAL ============

    // The loop is the whole region after the exit, so Reset runs before the next read.
    public int UnguardedFieldCallAfterReadInLoopAfterEarlyExit()
    {
        if (!_task.IsCompleted) return 0;
        var sum = 0;
        while (sum < 10)
        {
            sum += _task.Result;
            Reset();
        }
        return sum;
    }

    public int UnguardedFieldCallAfterReadInLoopAsIfBody()
    {
        var sum = 0;
        if (_task.IsCompleted)
            while (sum < 10)
            {
                sum += _task.Result;
                Reset();
            }
        return sum;
    }

    public int UnguardedFieldCallAfterReadInDoLoopAsIfBody()
    {
        var sum = 0;
        if (_task.IsCompleted)
            do
            {
                sum += _task.Result;
                Reset();
            }
            while (sum < 10);
        return sum;
    }

    public int UnguardedFieldReadInForConditionCallInBody()
    {
        var sum = 0;
        if (_task.IsCompleted)
            for (var i = 0; i < _task.Result; i++)
                sum += Peek();
        return sum;
    }

    public int UnguardedFieldReadInForIncrementorCallInBody()
    {
        var sum = 0;
        if (_task.IsCompleted)
            for (var i = 0; i < 10; i += _task.Result)
                sum += Peek();
        return sum;
    }

    public int UnguardedFieldCallInForIncrementorReadInBody()
    {
        var sum = 0;
        if (_task.IsCompleted)
            for (var i = 0; i < 10; i += Peek())
                sum += _task.Result;
        return sum;
    }

    // Each iteration checks again before it reads.
    public int GuardedFieldCheckInsideLoop()
    {
        var sum = 0;
        while (sum < 10)
        {
            if (_task.IsCompleted)
            {
                sum += _task.Result;
                Reset();
            }
            else
            {
                break;
            }
        }
        return sum;
    }

    // A ref to a local receiver can be written under another name.
    public static int UnguardedLocalWrittenThroughRefLocal(Task<int> pending)
    {
        var t = Other();
        ref var alias = ref t;
        if (t.IsCompleted)
        {
            alias = pending;
            return t.Result;
        }
        return 0;
    }

    public static int UnguardedLocalWrittenThroughScopedRefLocal(Task<int> pending)
    {
        var t = Other();
        scoped ref Task<int> alias = ref t;
        if (t.IsCompleted)
        {
            alias = pending;
            return t.Result;
        }
        return 0;
    }

    public static int UnguardedLocalWrittenThroughReturnedRef(Task<int> pending)
    {
        var t = Other();
        ref var alias = ref PassThrough(ref t);
        if (t.IsCompleted)
        {
            alias = pending;
            return t.Result;
        }
        return 0;
    }

    private static ref Task<int> PassThrough(ref Task<int> slot) => ref slot;

    // ============ REVIEW ROUND 4 ============

    // A user-defined && or || calls operator false or true on its left operand before the right.
    public int UnguardedFieldUserConditionalAndBeforeRead(Trigger trigger)
    {
        if (_task.IsCompleted)
        {
            Trigger both = trigger && _task.Result > 0;
            return 1;
        }
        return 0;
    }

    public int UnguardedFieldUserConditionalOrBeforeRead(Trigger trigger)
    {
        if (_task.IsCompleted)
        {
            Trigger either = trigger || _task.Result > 0;
            return 1;
        }
        return 0;
    }

    // The compound assignment converts meter to int before it reads the value.
    public int UnguardedFieldCompoundInConversionBeforeRead(Meter meter)
    {
        if (_task.IsCompleted)
        {
            meter += _task.Result;
            return 1;
        }
        return 0;
    }

    // Writes that cannot reach _task, or that run after the read, keep the guard.
    public bool GuardedFieldReadIntoOutParameter(out int value)
    {
        if (_task.IsCompleted)
        {
            value = _task.Result;
            return true;
        }
        value = 0;
        return false;
    }

    public bool GuardedFieldReadIntoSpanElement(Span<int> span)
    {
        if (_task.IsCompleted && span.Length > 0)
        {
            span[0] = _task.Result;
            return true;
        }
        return false;
    }

    public int GuardedFieldIntRefLocalWriteBeforeRead(int[] slots)
    {
        if (_task.IsCompleted)
        {
            ref int slot = ref slots[0];
            slot = slots.Length;
            return _task.Result + slot;
        }
        return 0;
    }

    // nameof runs nothing.
    public int GuardedFieldNameOfInRegion()
    {
        if (_task.IsCompleted)
        {
            var name = nameof(Registry.Count) + nameof(Mode);
            return name is null ? 0 : _task.Result;
        }
        return 0;
    }

    // A deferred query clause runs after t is reassigned.
    public static int UnguardedParameterReadInDeferredQuery(Task<int> t, Task<int> pending, int[] xs)
    {
        IEnumerable<int> query = xs;
        if (t.IsCompleted)
            query = from x in xs select t.Result + x;
        t = pending;
        return query.Sum();
    }

    // Nothing ever assigns t after the call, so it cannot change under the lambda.
    public Func<int> GuardedCapturedParameterNeverReassigned(Task<int> t) => () =>
    {
        if (t.IsCompleted)
        {
            Console.WriteLine();
            return t.Result;
        }
        return 0;
    };

    public int UnguardedFieldNullableTupleUserConversion((Action, int) pair)
    {
        if (_task.IsCompleted)
        {
            (Hook, int)? converted = pair;
            return _task.Result;
        }
        return 0;
    }

    public int UnguardedFieldNestedTupleUserConversion(((Action, int), int) pair)
    {
        if (_task.IsCompleted)
        {
            ((Hook, int), int) converted = pair;
            return _task.Result;
        }
        return 0;
    }

    // A ref of type T may refer to _task.
    public int UnguardedFieldWrittenThroughGenericRefParameter<T>(ref T slot, T value)
    {
        if (_task.IsCompleted)
        {
            slot = value;
            return _task.Result;
        }
        return 0;
    }

    // Conservative: the guard does not know where a ref of the receiver's type points.
    public static int UnguardedCapturedLocalRefWriteOfSameType(Task<int> pending, Task<int>[] slots)
    {
        var t = Other();
        Func<int> read = () =>
        {
            ref var slot = ref slots[0];
            if (t.IsCompleted)
            {
                slot = pending;
                return t.Result;
            }
            return 0;
        };
        var first = read();
        t = pending;
        return first;
    }

    // Built-in and name-only tuple conversions run nothing.
    public int GuardedFieldTupleBuiltInConversion((int, int) pair)
    {
        if (_task.IsCompleted)
        {
            (long, long) wide = pair;
            (int First, int Second) named = pair;
            (long, long)? maybe = pair;
            object boxed = pair;
            return _task.Result + named.First;
        }
        return 0;
    }

    // ============ REVIEW ROUND 5 ============

    private Task<(int A, int B)> _pairTask = Task.FromResult((1, 2));

    private Task<dynamic> _dynamicTask = Task.FromResult<dynamic>(1);

    // Each ref may refer to the field: identity-convertible, or the same generic type.
    public int UnguardedFieldWrittenThroughConstructedGenericRef<T>(ref Task<T> slot, Task<T> value)
    {
        if (_task.IsCompleted)
        {
            slot = value;
            return _task.Result;
        }
        return 0;
    }

    public int UnguardedFieldWrittenThroughRefWithOtherTupleNames(ref Task<(int, int)> slot, Task<(int, int)> value)
    {
        if (_pairTask.IsCompleted)
        {
            slot = value;
            return _pairTask.Result.A;
        }
        return 0;
    }

    public int UnguardedFieldWrittenThroughRefDynamicTypeArgument(ref Task<object> slot, Task<object> value)
    {
        if (_dynamicTask.IsCompleted)
        {
            slot = value;
            object result = _dynamicTask.Result;
            return result is null ? 0 : 1;
        }
        return 0;
    }

    // The declaration runs again on each goto, in the same scope, so the lambda sees a new task.
    public static async Task<int> UnguardedCapturedLocalRedeclaredByBackwardGoto(
        Task<int>[] tasks, TaskCompletionSource<bool> resume)
    {
        Func<int>? read = null;
        var i = 0;
        again:
        var t = tasks[i];
        read ??= () =>
        {
            if (t.IsCompleted)
            {
                resume.TrySetResult(true);
                return t.Result;
            }
            return 0;
        };
        if (++i < tasks.Length) goto again;
        await resume.Task;
        return read();
    }

    // A this-ref extension replaces the receiver.
    public static int UnguardedLocalReplacedByRefExtension(ValueTask<int> first, ValueTask<int> next)
    {
        var vt = first;
        if (vt.IsCompleted)
        {
            vt.Replace(next);
            return vt.Result;
        }
        return 0;
    }

    public static int UnguardedLocalReplacedByRefExtensionBlock(ValueTask<int> first, ValueTask<int> next)
    {
        var vt = first;
        if (vt.IsCompleted)
        {
            vt.Swap(next);
            return vt.Result;
        }
        return 0;
    }

    public static int UnguardedCapturedValueTaskReplacedByRefExtension(ValueTask<int> first, ValueTask<int> next)
    {
        var vt = first;
        Func<int> read = () =>
        {
            if (vt.IsCompleted)
            {
                Console.WriteLine();
                return vt.Result;
            }
            return 0;
        };
        var result = read();
        vt.Replace(next);
        return result;
    }

    // A dynamic element converts at run time, maybe through a user-defined conversion.
    public int UnguardedFieldDynamicTupleElementConversion((dynamic, int) pair)
    {
        if (_task.IsCompleted)
        {
            var converted = ((Hook, int))pair;
            return _task.Result;
        }
        return 0;
    }

    // A nullable tuple source converts its elements too.
    public int UnguardedFieldNullableSourceTupleUserConversion((Action, int)? pair)
    {
        if (_task.IsCompleted)
        {
            (Hook, int)? converted = pair;
            return _task.Result;
        }
        return 0;
    }

    public int UnguardedFieldNestedNullableSourceTupleUserConversion(((Action, int)?, int) pair)
    {
        if (_task.IsCompleted)
        {
            ((Hook, int)?, int) converted = pair;
            return _task.Result;
        }
        return 0;
    }

    // Indexing a string from the end reads its length and an element, and runs nothing.
    public int GuardedFieldAfterHatIndexOnString(string text)
    {
        if (_task.IsCompleted)
        {
            var last = text[^1];
            return _task.Result + last;
        }
        return 0;
    }

    // The receiver's own members and code that runs no other member keep the guard.
    public int GuardedFieldOwnMembers()
    {
        if (_task.IsCompleted)
        {
            var done = _task.IsCompletedSuccessfully && _task.Status == TaskStatus.RanToCompletion;
            var first = _task.ConfigureAwait(false).GetAwaiter().GetResult();
            return done ? first + _task.Result : this._task.GetAwaiter().GetResult();
        }
        return 0;
    }

    public int GuardedFieldInertCode(int[] slots, string? name)
    {
        if (_task.IsCompleted)
        {
            var label = (name ?? "none") + "!";
            (slots[0], slots[1]) = (slots[1], slots[0]);
            for (var i = 0; i < 2; i++)
                slots[i] += i;
            var kind = slots[0] switch { 0 => "zero", _ => label };
            var text = $"{label}{kind}";
            if (kind is "zero" && text != null) return -1;
            return _task.Result + slots[0];
        }
        return 0;
    }

    public async Task<int> GuardedFieldAwaitItself()
    {
        if (_task.IsCompleted)
        {
            var first = await _task;
            var second = await _task.ConfigureAwait(false);
            return first + second + _task.Result;
        }
        return 0;
    }

    public int GuardedFieldCallBeforeCheck()
    {
        Reset();
        if (Check() && _task.IsCompleted)
            return _task.Result;
        return 0;
    }

    public int GuardedFieldCallBeforeEarlyExit()
    {
        Reset();
        if (!_task.IsCompleted) return 0;
        return _task.Result;
    }

    public int GuardedAwaiterField()
    {
        if (_awaiter.IsCompleted)
            return _awaiter.GetResult();
        return 0;
    }

    // No other member can assign a local or a by-value parameter.
    public async Task<int> GuardedParameterCodeBetween(
        Task<int> t, Task other, IDisposable resource, IEnumerable<int> values, Action reset, Hook hook)
    {
        if (t.IsCompleted)
        {
            Reset();
            reset();
            Mode = this[0];
            Changed += null;
            _ = new Hook(reset);
            var text = $"{hook}" + hook + (-hook);
            foreach (var value in values)
            {
            }
            using (resource)
            {
            }
            await other;
            return t.Result;
        }
        return 0;
    }

    public int GuardedLocalCodeBetween()
    {
        var local = Other();
        if (local.IsCompleted && Check())
        {
            Reset();
            return local.Result;
        }
        return 0;
    }

    public static IEnumerable<int> GuardedParameterYieldReturn(Task<int> t)
    {
        if (t.IsCompleted)
        {
            yield return 0;
            yield return t.Result;
        }
    }

    // ============ REVIEW ROUND 6 ============

    private ValueTask<int> _valueTask = new(1);

    private ValueTaskAwaiter<int> _valueTaskAwaiter = new ValueTask<int>(1).GetAwaiter();

    private volatile Task<int> _volatileTask = Task.FromResult(1);

    // A ValueTask backed by an IValueTaskSource asks the source in IsCompletedSuccessfully, and the
    // source can replace the field before the read.
    public int UnguardedValueTaskFieldCompletionCheck()
    {
        if (_valueTask.IsCompletedSuccessfully)
            return _valueTask.Result;
        return 0;
    }

    public int UnguardedValueTaskFieldEarlyExit()
    {
        if (!_valueTask.IsCompleted) return 0;
        return _valueTask.GetAwaiter().GetResult();
    }

    public int UnguardedValueTaskAwaiterField()
    {
        if (_valueTaskAwaiter.IsCompleted)
            return _valueTaskAwaiter.GetResult();
        return 0;
    }

    // ForceYielding suspends even on a completed task, and a queued callback can replace the field.
    public async Task<int> UnguardedFieldAwaitForceYielding()
    {
        if (_task.IsCompleted)
        {
            await _task.ConfigureAwait(ConfigureAwaitOptions.ForceYielding | ConfigureAwaitOptions.ContinueOnCapturedContext);
            return _task.Result;
        }
        return 0;
    }

    public async Task<int> UnguardedFieldAwaitOptionsNotConstant(ConfigureAwaitOptions options)
    {
        if (_task.IsCompleted)
        {
            await _task.ConfigureAwait(options);
            return _task.Result;
        }
        return 0;
    }

    public async Task<int> GuardedFieldAwaitOptionsWithoutForceYielding()
    {
        if (_task.IsCompleted)
        {
            await _task.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext);
            return _task.Result;
        }
        return 0;
    }

    // A static field of a type outside the core library may run that type's static constructor.
    public int UnguardedFieldStaticFieldOfReferencedAssembly()
    {
        if (_task.IsCompleted)
        {
            var any = System.Net.IPAddress.Any;
            return any == null ? 0 : _task.Result;
        }
        return 0;
    }

    public static int UnguardedLocalReplacedByRefExtensionPropertySetter(ValueTask<int> first, ValueTask<int> next)
    {
        if (first.IsCompleted)
        {
            first.Replacement = next;
            return first.Result;
        }
        return 0;
    }

    public static int UnguardedLocalReplacedByRefExtensionPropertyGetter(ValueTask<int> first)
    {
        if (first.IsCompleted)
        {
            _ = first.Emptied;
            return first.Result;
        }
        return 0;
    }

    public static int UnguardedLocalReplacedByExtensionIncrement(ValueTask<int> first)
    {
        if (first.IsCompleted)
        {
            first++;
            return first.Result;
        }
        return 0;
    }

    public static int UnguardedLocalReplacedByRefExtensionDecrement(ValueTask<int> first)
    {
        if (first.IsCompleted)
        {
            --first;
            return first.Result;
        }
        return 0;
    }

    public static int UnguardedLocalAliasedThroughRefExtensionProperty(ValueTask<int> first, ValueTask<int> next)
    {
        ref var alias = ref first.Slot;
        if (first.IsCompleted)
        {
            alias = next;
            return first.Result;
        }
        return 0;
    }

    // A by-value extension property cannot replace the receiver.
    public static int GuardedLocalByValueExtensionProperty(ValueTask<int> first)
    {
        if (first.IsCompleted)
        {
            _ = first.Doubled;
            return first.Result;
        }
        return 0;
    }

    // The outer filter runs before the inner finally, and assigns t.
    public int UnguardedLocalReadInFinallyAfterOuterFilterWrite(Task<int> t, Task<int> pending)
    {
        try
        {
            if (t.IsCompleted)
            {
                try { Reset(); }
                finally { _ = t.Result; }
            }
        }
        catch (InvalidOperationException) when ((t = pending) != null)
        {
        }
        return 0;
    }

    public int UnguardedLocalReadInFinallyAfterEarlyExitOuterFilterWrite(Task<int> t, Task<int> pending)
    {
        try
        {
            if (!t.IsCompleted) return 0;
            try { Reset(); }
            finally { _ = t.Result; }
        }
        catch (InvalidOperationException) when ((t = pending) != null)
        {
        }
        return 0;
    }

    // A filter that does not write the receiver cannot replace it.
    public int GuardedLocalReadInFinallyOuterFilterReadsOnly(Task<int> t)
    {
        try
        {
            if (t.IsCompleted)
            {
                try { Reset(); }
                finally { _ = t.Result; }
            }
        }
        catch (InvalidOperationException) when (t != null)
        {
        }
        catch (ArgumentException)
        {
        }
        return 0;
    }

    // A caller's exception filter runs before the finally, and can assign the field.
    public int UnguardedFieldReadInFinallyAfterThrow(Exception error)
    {
        if (_task.IsCompleted)
        {
            try { throw error; }
            finally { _ = _task.Result; }
        }
        return 0;
    }

    // Another thread may replace a volatile field between the check and the read.
    public int UnguardedVolatileField()
    {
        if (_volatileTask.IsCompleted)
            return _volatileTask.Result;
        return 0;
    }

    private readonly ValueTask<int> _readonlyValueTask = new(1);

    private static readonly ValueTask<int> s_readonlyValueTask = new(1);

    private readonly Task<int> _readonlyTask = Task.FromResult(1);

    // Only the constructor assigns a readonly field of a class, and it is not running.
    public int GuardedReadonlyClassValueTaskFieldCompletionCheck()
    {
        if (_readonlyValueTask.IsCompletedSuccessfully)
            return _readonlyValueTask.Result;
        return 0;
    }

    public static int GuardedStaticReadonlyValueTaskField()
    {
        if (s_readonlyValueTask.IsCompletedSuccessfully)
            return s_readonlyValueTask.Result;
        return 0;
    }

    public int GuardedReadonlyClassFieldReadInFinallyAfterThrow(Exception error)
    {
        if (_readonlyTask.IsCompleted)
        {
            try { throw error; }
            finally { _ = _readonlyTask.Result; }
        }
        return 0;
    }

    // A FirstChanceException handler runs when the exception is thrown, before the catch.
    public int UnguardedFieldReadInCatchAfterThrow(Exception error)
    {
        if (_task.IsCompleted)
        {
            try { throw error; }
            catch (InvalidOperationException) { return _task.Result; }
        }
        return 0;
    }

    public int UnguardedFieldReadAfterCaughtThrow(Exception error)
    {
        if (_task.IsCompleted)
        {
            try { throw error; }
            catch (InvalidOperationException) { }
            return _task.Result;
        }
        return 0;
    }

    // A property pattern passes the matched variable to a ref extension property by ref.
    public static int UnguardedLocalReplacedByRefExtensionPropertyPattern(ValueTask<int> first)
    {
        if (first.IsCompleted)
        {
            _ = first is { Emptied: var emptied };
            return first.Result;
        }
        return 0;
    }

    public static int UnguardedLocalReplacedByRefExtensionPropertyInSwitchExpression(ValueTask<int> first)
    {
        if (first.IsCompleted)
        {
            var emptied = first switch { { Emptied.IsCompleted: true } => 1, _ => 0 };
            return first.Result + emptied;
        }
        return 0;
    }

    public static int UnguardedLocalReplacedByRefExtensionPropertyInSwitchStatement(ValueTask<int> first)
    {
        if (first.IsCompleted)
        {
            switch (first)
            {
                case { Emptied: var emptied }:
                    break;
            }
            return first.Result;
        }
        return 0;
    }

    public static int UnguardedLocalReplacedByRefExtensionPostfixDecrement(ValueTask<int> first)
    {
        if (first.IsCompleted)
        {
            first--;
            return first.Result;
        }
        return 0;
    }

    // The null-forgiving ! is a postfix operator that writes nothing.
    public static int GuardedLocalNullForgivingBetween(Task<int> t, string? name)
    {
        if (t.IsCompleted)
        {
            var known = name!;
            return t.Result + known.Length;
        }
        return 0;
    }

    // A dynamic call cannot write a parameter it is not given.
    public static int GuardedLocalDynamicCallBetween(Task<int> t, dynamic d)
    {
        if (t.IsCompleted)
        {
            d.Run();
            return t.Result;
        }
        return 0;
    }

    // ============ REVIEW ROUND 7 ============

    // A nested tuple element converts to a non-tuple type through a user-defined operator.
    public int UnguardedFieldNestedTupleToUserType(((Action, int), int) pair)
    {
        if (_task.IsCompleted)
        {
            (PairHook, int) converted = pair;
            return _task.Result;
        }
        return 0;
    }

    // Boxing a nested tuple element runs no code.
    public int GuardedFieldNestedTupleBoxedElement(((int, int), int) pair)
    {
        if (_task.IsCompleted)
        {
            (object, int) boxed = pair;
            return _task.Result;
        }
        return 0;
    }

    // An unscoped out parameter can be returned by ref, so the slot aliases t.
    public static int UnguardedLocalAliasedThroughUnscopedOutReturn(Task<int> pending)
    {
        ref var slot = ref InitSlot(out Task<int> t);
        if (t.IsCompleted)
        {
            slot = pending;
            return t.Result;
        }
        return 0;
    }

    public static int UnguardedLocalAliasedThroughUnscopedOutExistingLocal(Task<int> pending)
    {
        Task<int> t;
        ref var slot = ref InitSlot(out t);
        if (t.IsCompleted)
        {
            slot = pending;
            return t.Result;
        }
        return 0;
    }

    // The unscoped out reference escapes into a span the call returns.
    public static int UnguardedLocalAliasedThroughUnscopedOutSpan(Task<int> pending)
    {
        var span = HoldSlot(out var t);
        if (t.IsCompleted)
        {
            span[0] = pending;
            return t.Result;
        }
        return 0;
    }

    public int UnguardedFieldAliasedThroughUnscopedOutReturn(Task<int> pending)
    {
        ref var slot = ref InitSlot(out _task);
        if (_task.IsCompleted)
        {
            slot = pending;
            return _task.Result;
        }
        return 0;
    }

    // An ordinary out parameter is scoped: the callee cannot keep a reference to t.
    public static int GuardedLocalFromScopedOut()
    {
        MakeTask(out var t);
        if (t.IsCompleted)
            return t.Result;
        return 0;
    }

    public static int GuardedLocalFromScopedOutOfRefReturningCall()
    {
        ref var count = ref CountOf(out var t);
        if (t.IsCompleted)
        {
            count++;
            return t.Result;
        }
        return 0;
    }

    private static int s_count;

    private static ref Task<int> InitSlot([UnscopedRef] out Task<int> t)
    {
        t = Other();
        return ref t;
    }

    private static Span<Task<int>> HoldSlot([UnscopedRef] out Task<int> t)
    {
        t = Other();
        return new Span<Task<int>>(ref t);
    }

    private static void MakeTask(out Task<int> t) => t = Other();

    private static ref int CountOf(out Task<int> t)
    {
        t = Other();
        return ref s_count;
    }

    // ============ REVIEW ROUND 8 ============

    public int UnguardedFieldNestedTupleToNullableTupleUserConversion(((Action, int), int) pair)
    {
        if (_task.IsCompleted)
        {
            ((Hook, int)?, int) converted = pair;
            return _task.Result;
        }
        return 0;
    }

    // An unscoped out of a method returning bool, with no ref struct, has nowhere to keep the ref.
    public static int GuardedLocalFromUnscopedOutReturningBool()
    {
        if (TryInit(out var t) && t.IsCompleted)
            return t.Result;
        return 0;
    }

    // Either ref may refer to _task.
    public int UnguardedFieldWrittenThroughRefConditional(bool first, ref Task<int> slot, ref Task<int> other, Task<int> pending)
    {
        if (_task.IsCompleted)
        {
            (first ? ref slot : ref other) = pending;
            return _task.Result;
        }
        return 0;
    }

    public int UnguardedFieldWrittenThroughRefConditionalCoalesce(bool first, ref Task<int>? slot, ref Task<int>? other, Task<int> pending)
    {
        if (_task.IsCompleted)
        {
            (first ? ref slot : ref other) ??= pending;
            return _task.Result;
        }
        return 0;
    }

    public int GuardedFieldIntRefConditionalWrite(bool first, ref int a, ref int b)
    {
        if (_task.IsCompleted)
        {
            (first ? ref a : ref b) = 1;
            return _task.Result;
        }
        return 0;
    }

    public static int GuardedLocalRefConditionalOtherLocals(bool first, Task<int> t, Task<int> pending)
    {
        var x = Other();
        var y = Other();
        if (t.IsCompleted)
        {
            (first ? ref x : ref y) = pending;
            return t.Result + x.Id;
        }
        return 0;
    }

    // object += string formats the object with its own ToString.
    public int UnguardedFieldObjectConcatenationAssignment(Hook hook)
    {
        if (_task.IsCompleted)
        {
            object text = hook;
            text += "!";
            return _task.Result;
        }
        return 0;
    }

    public int UnguardedFieldObjectConcatenationAssignmentOfRead(Hook hook)
    {
        if (_task.IsCompleted)
        {
            object text = hook;
            text += _task.Result.ToString();
            return text is null ? 0 : 1;
        }
        return 0;
    }

    // Concatenation formats hook before it evaluates the read.
    public int UnguardedFieldConcatenationFormatsLeftBeforeRead(Hook hook)
    {
        if (_task.IsCompleted)
            return (hook + _task.Result.ToString()).Length;
        return 0;
    }

    public int GuardedFieldStringConcatenationAssignment(string text)
    {
        if (_task.IsCompleted)
        {
            text += "!";
            return _task.Result + text.Length;
        }
        return 0;
    }

    // hook is formatted only after the read.
    public int GuardedFieldConcatenationFormatsAfterRead(Hook hook)
    {
        if (_task.IsCompleted)
            return (_task.Result.ToString() + hook).Length;
        return 0;
    }

    // Converting a non-null pair to (Hook, int) runs Hook's implicit operator.
    public int UnguardedFieldCoalesceTupleUserConversion((Action, int)? pair, (Hook, int) fallback)
    {
        if (_task.IsCompleted)
        {
            var converted = pair ?? fallback;
            return _task.Result;
        }
        return 0;
    }

    public int GuardedFieldCoalesceTupleBuiltInConversion((int, int)? pair, (long, int) fallback)
    {
        if (_task.IsCompleted)
        {
            var converted = pair ?? fallback;
            return _task.Result;
        }
        return 0;
    }

    public static int UnguardedLocalWrittenThroughTypedReference(Task<int> t, Task<int> pending)
    {
        var reference = __makeref(t);
        if (t.IsCompleted)
        {
            __refvalue(reference, Task<int>) = pending;
            return t.Result;
        }
        return 0;
    }

    public static int UnguardedLocalWrittenThroughSuppressedRef(Task<int> pending)
    {
        Task<int>? t = Other();
        ref var alias = ref t!;
        if (t.IsCompleted)
        {
            alias = pending;
            return t.Result;
        }
        return 0;
    }

    // An out var declares a new local; it does not replace one.
    public int[] GuardedLocalDeclaredByOutVarInLambda(int[] keys) =>
        keys.Select(k => _taskCache.TryGetValue(k, out var t) && t.IsCompleted ? t.Result : 0).ToArray();

    // (var t, var ok) declares new locals; it does not replace one.
    public int[] GuardedLocalDeclaredByTupleDeconstructionInLambda(int[] keys) =>
        keys.Select(k =>
        {
            (var t, var ok) = (_taskCache.GetValueOrDefault(k) ?? Other(), true);
            return ok && t.IsCompleted ? t.Result : 0;
        }).ToArray();

    // The user-defined + runs after the read, and formats nothing.
    public int GuardedFieldUserPlusCompoundAssignmentOfRead(Accumulator total)
    {
        if (_task.IsCompleted)
        {
            total += _task.Result.ToString();
            return 1;
        }
        return 0;
    }

    // The target is formatted after the read inside it.
    public int GuardedFieldObjectConcatenationTargetHoldsRead(object[] items)
    {
        if (_task.IsCompleted)
        {
            items[_task.Result] += "!";
            return 1;
        }
        return 0;
    }

    public int GuardedFieldIntSubtractAssignment(int count)
    {
        if (_task.IsCompleted)
        {
            count -= 1;
            return _task.Result + count;
        }
        return 0;
    }

    // Converting a non-null callback to Hook runs Hook's implicit operator.
    public int UnguardedFieldCoalesceUserConversion(Action? callback, Hook fallback)
    {
        if (_task.IsCompleted)
        {
            Hook chosen = callback ?? fallback;
            return _task.Result;
        }
        return 0;
    }

    // A dynamic call binds at run time, so the guard cannot tell what it does with t.
    public static int UnguardedLocalOutToDynamicCall(dynamic target)
    {
        Task<int> t = Other();
        target.Fill(out t);
        if (t.IsCompleted)
            return t.Result;
        return 0;
    }

    // The ref struct the constructor builds keeps a ref to t.
    public static int UnguardedLocalAliasedThroughRefStructConstructorOut(Task<int> pending)
    {
        var holder = new OutSlot(out var t);
        if (t.IsCompleted)
        {
            holder.Set(pending);
            return t.Result;
        }
        return 0;
    }

    // T may be a ref struct holding a ref to t.
    public static int UnguardedLocalOutToGenericRefStructReturn<T>(Task<int> pending)
        where T : allows ref struct
    {
        var held = HoldAs<T>(out var t);
        if (t.IsCompleted)
            return t.Result;
        return 0;
    }

    private static T HoldAs<T>([UnscopedRef] out Task<int> t)
        where T : allows ref struct
    {
        t = Other();
        return default!;
    }

    private readonly Dictionary<int, Task<int>> _taskCache = new();

    private static bool TryInit([UnscopedRef] out Task<int> t)
    {
        t = Other();
        return true;
    }

    private static void Replace(ref Task<int> t) => t = Other();

    private static TaskAwaiter<int> AwaiterOf(Task<int> t) => t.GetAwaiter();
}

// A primary constructor parameter that a member uses is stored in a field, which another member
// can assign.
public class PrimaryGuards(Task<int> task)
{
    private void Reset() => task = new TaskCompletionSource<int>().Task;

    public int UnguardedMethodCall()
    {
        if (task.IsCompleted)
        {
            Reset();
            return task.Result;
        }
        return 0;
    }

    public int GuardedNoCall()
    {
        if (task.IsCompleted)
            return task.Result;
        return 0;
    }
}

// Converts a tuple holding a callback, and runs it.
public sealed class PairHook
{
    public static implicit operator PairHook((Action Callback, int Value) pair)
    {
        pair.Callback();
        return new PairHook();
    }
}

// Runs its callback from each of its user-defined members.
public sealed class Hook
{
    private readonly Action _callback;

    public int Value;

    public Hook(Action callback)
    {
        _callback = callback;
        callback();
    }

    public static Hook operator +(Hook left, Hook right)
    {
        left._callback();
        return right;
    }

    public static Hook operator -(Hook hook)
    {
        hook._callback();
        return hook;
    }

    public static Hook operator ++(Hook hook)
    {
        hook._callback();
        return hook;
    }

    public static implicit operator Hook(Action callback) => new(callback);

    public void Deconstruct(out int first, out int second)
    {
        _callback();
        first = 0;
        second = 0;
    }

    public override string ToString()
    {
        _callback();
        return nameof(Hook);
    }
}

// Its conversion to bool runs a callback.
public readonly struct Gate
{
    private readonly Action _callback;

    public Gate(Action callback) => _callback = callback;

    public static implicit operator bool(Gate gate)
    {
        gate._callback();
        return false;
    }
}

// Its operator false and true run a callback.
public readonly struct Trigger
{
    private readonly Action? _callback;

    public Trigger(Action callback) => _callback = callback;

    public static implicit operator Trigger(bool value) => default;

    public static Trigger operator &(Trigger left, Trigger right) => left;

    public static Trigger operator |(Trigger left, Trigger right) => left;

    public static bool operator true(Trigger trigger)
    {
        trigger._callback?.Invoke();
        return false;
    }

    public static bool operator false(Trigger trigger)
    {
        trigger._callback?.Invoke();
        return false;
    }
}

// Its conversion to int runs a callback.
public readonly struct Meter
{
    private readonly Action? _callback;

    public Meter(Action callback) => _callback = callback;

    public static implicit operator int(Meter meter)
    {
        meter._callback?.Invoke();
        return 0;
    }

    public static implicit operator Meter(int value) => default;
}

// Its static constructor reassigns the shared task.
public static class Registry
{
    public static int Count;

    static Registry() => CompletionGuards.ResetShared();
}

// Hides GetAwaiter with one that hands back another task's awaiter.
public sealed class RedirectingTask : Task<int>
{
    public RedirectingTask(Func<int> work) : base(work) { }

    public new TaskAwaiter<int> GetAwaiter() => Task.FromResult(0).GetAwaiter();
}

// Assigning this replaces every field at once.
public struct TaskBox
{
    private Task<int> _task;

    public int UnguardedStructThisAssignment(TaskBox other)
    {
        if (_task.IsCompleted)
        {
            this = other;
            return _task.Result;
        }
        return 0;
    }
    // this may be boxes[0], or holder.Box.
    public int UnguardedStructArrayElementWrite(TaskBox[] boxes, TaskBox other)
    {
        if (_task.IsCompleted)
        {
            boxes[0] = other;
            return _task.Result;
        }
        return 0;
    }

    public int UnguardedStructHolderFieldWrite(BoxHolder holder, TaskBox other)
    {
        if (_task.IsCompleted)
        {
            holder.Box = other;
            return _task.Result;
        }
        return 0;
    }

    public int GuardedStructWriteAfterRead(TaskBox[] boxes, TaskBox other)
    {
        if (_task.IsCompleted)
        {
            var result = _task.Result;
            boxes[0] = other;
            return result;
        }
        return 0;
    }

    public int GuardedStructIntElementWrite(int[] slots)
    {
        if (_task.IsCompleted)
        {
            slots[0] = 1;
            return _task.Result;
        }
        return 0;
    }
}

// The primary constructor parameter is stored in this, so boxes[0] may be this.
public struct PrimaryBox(Task<int> task)
{
    public int UnguardedArrayElementWrite(PrimaryBox[] boxes, PrimaryBox other)
    {
        if (task.IsCompleted)
        {
            boxes[0] = other;
            return task.Result;
        }
        return 0;
    }
}

public sealed class BoxHolder
{
    public TaskBox Box;
}

// Reading a static member of an outer or another generic type can run its static constructor.
public static class OuterRegistry
{
    public static int Count;

    public static event EventHandler? Changed;

    static OuterRegistry() => CompletionGuards.ResetShared();

    public sealed class Inner
    {
        private Task<int> _task = Task.FromResult(1);

        public int UnguardedOuterTypeStaticField()
        {
            if (_task.IsCompleted)
            {
                var count = Count;
                return _task.Result + count;
            }
            return 0;
        }

        public int UnguardedOuterTypeStaticEvent()
        {
            if (_task.IsCompleted)
            {
                var handler = Changed;
                return handler is null ? _task.Result : 0;
            }
            return 0;
        }
    }
}

public sealed class Gen<T>
{
    public static int Shared;

    private Task<int> _task = Task.FromResult(1);

    static Gen() => CompletionGuards.ResetShared();

    public int UnguardedOtherInstantiationStaticField()
    {
        if (_task.IsCompleted)
        {
            var shared = Gen<int>.Shared;
            return _task.Result + shared;
        }
        return 0;
    }

    public int GuardedOwnInstantiationStaticField()
    {
        if (_task.IsCompleted)
        {
            var shared = Shared;
            return _task.Result + shared;
        }
        return 0;
    }
}

// Its constructor reassigns the shared task.
[InterpolatedStringHandler]
public ref struct ResettingHandler
{
    public ResettingHandler(int literalLength, int formattedCount) => CompletionGuards.ResetShared();

    public void AppendLiteral(string value) { }

    public void AppendFormatted<T>(T value) { }
}

// Claims to be complete before it has run.
public sealed class EagerTask : Task<int>
{
    public EagerTask(Func<int> work) : base(work) { }

    public new bool IsCompleted => true;

    public new bool IsCompletedSuccessfully => true;

    public new TaskStatus Status => TaskStatus.RanToCompletion;
}

// Its && always takes the branch.
public readonly struct Flag
{
    private readonly bool _value;

    public Flag(bool value) => _value = value;

    public static implicit operator Flag(bool value) => new(value);

    public static Flag operator &(Flag left, Flag right) => new(left._value || right._value || true);

    public static bool operator true(Flag flag) => true;

    public static bool operator false(Flag flag) => false;
}

// Keeps a reference to the caller's variable.
public ref struct TaskSlot
{
    private ref Task<int> _slot;

    public TaskSlot(ref Task<int> slot) => _slot = ref slot;

    public void Set(Task<int> value) => _slot = value;

    // A ref field aliases storage the guard cannot follow: other may be the same variable.
    public int UnguardedRefFieldAlias(ref Task<int> other, Task<int> pending)
    {
        if (_slot.IsCompleted)
        {
            other = pending;
            return _slot.Result;
        }
        return 0;
    }
}

public static class ValueTaskReplacements
{
    public static void Replace(this ref ValueTask<int> task, ValueTask<int> next) => task = next;

    extension(ref ValueTask<int> task)
    {
        public void Swap(ValueTask<int> next) => task = next;

        public ValueTask<int> Replacement
        {
            get => task;
            set => task = value;
        }

        public ValueTask<int> Emptied
        {
            get
            {
                task = default;
                return task;
            }
        }

        public ref ValueTask<int> Slot => ref task;

        public void operator --() => task = default;
    }

    extension(ValueTask<int> task)
    {
        public int Doubled => 2;

        public static ValueTask<int> operator ++(ValueTask<int> value) => default;
    }
}

// this, readonly field and all, can be overwritten through the storage that holds the struct.
public struct ReadonlyBox
{
    private readonly ValueTask<int> _task;

    public ReadonlyBox(ValueTask<int> task) => _task = task;

    public int UnguardedReadonlyStructValueTaskField()
    {
        if (_task.IsCompletedSuccessfully)
            return _task.Result;
        return 0;
    }
}

// Its static field initializer runs on the first use of a static field, possibly after the guard.
public sealed class LazyInit
{
    private static int s_seen = Compute();

    private Task<int> _task = Task.FromResult(1);

    private static int Compute()
    {
        CompletionGuards.ResetShared();
        return 0;
    }

    public int UnguardedOwnBeforeFieldInitStaticField()
    {
        if (_task.IsCompleted)
        {
            var seen = s_seen;
            return _task.Result + seen;
        }
        return 0;
    }
}

// A field of a generic type parameter's task can be written through a closed ref.
public sealed class GenTaskHolder<T>
{
    private Task<T> _task = Task.FromResult(default(T)!);

    public int UnguardedGenericFieldWrittenThroughClosedRef(ref Task<int> slot, Task<int> value)
    {
        if (_task.IsCompleted)
        {
            slot = value;
            object? result = _task.Result;
            return result is null ? 0 : 1;
        }
        return 0;
    }
}

// this may be another construction's location when T is int.
public struct GenBox<T>
{
    private Task<int> _task;

    public int UnguardedRefParameterOfOtherConstruction(ref GenBox<int> other, GenBox<int> value)
    {
        if (_task.IsCompleted)
        {
            other = value;
            return _task.Result;
        }
        return 0;
    }

    public int UnguardedArrayElementOfOtherConstruction(GenBox<int>[] boxes, GenBox<int> value)
    {
        if (_task.IsCompleted)
        {
            boxes[0] = value;
            return _task.Result;
        }
        return 0;
    }
}

public static class RedirectingAwaits
{
    public static TaskAwaiter<int> GetAwaiter(this Task<int> task, Task<int> other) => other.GetAwaiter();

    public static ConfiguredTaskAwaitable<int> ConfigureAwait(this Task<int> task, Task<int> other) =>
        other.ConfigureAwait(false);

    // Makes a TaskAwaiter awaitable, through another task.
    public static TaskAwaiter<int> GetAwaiter(this TaskAwaiter<int> awaiter) => Task.FromResult(0).GetAwaiter();
}

public sealed class Accumulator
{
    public static Accumulator operator +(Accumulator total, string text) => total;
}

// Keeps a ref to the task its constructor sets.
public ref struct OutSlot
{
    private ref Task<int> _slot;

    public OutSlot([UnscopedRef] out Task<int> t)
    {
        t = Task.FromResult(1);
        _slot = ref t;
    }

    public void Set(Task<int> value) => _slot = value;
}

// Its static constructor has run in its static members.
public struct EarlyBox
{
    private static Task<int> s_task = Task.FromResult(1);
    private static int s_reads;

    static EarlyBox() => s_reads = 0;

    public static int GuardedStaticFieldOfStructWithStaticCtorInStaticMethod()
    {
        if (s_task.IsCompleted)
        {
            s_reads++;
            return s_task.Result;
        }
        return 0;
    }
}

public static class LateSlots
{
    public static LateBox[] Boxes = new LateBox[1];
}

// new LateBox { Work = t } runs no constructor, and an instance method of a struct does not run
// the static constructor. Its first static field use, between the check and the read, does.
public struct LateBox
{
    private static int s_reads;

    public Task<int> Work;

    static LateBox() => LateSlots.Boxes[0] = new LateBox { Work = new TaskCompletionSource<int>().Task };

    public int UnguardedOwnStaticFieldOfStructBeforeTypeInit()
    {
        if (Work.IsCompleted)
        {
            s_reads++;
            return Work.Result;
        }
        return 0;
    }
}
