using System;
using System.Collections.Generic;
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

    private static void Replace(ref Task<int> t) => t = Other();

    private static TaskAwaiter<int> AwaiterOf(Task<int> t) => t.GetAwaiter();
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
}

public static class RedirectingAwaits
{
    public static TaskAwaiter<int> GetAwaiter(this Task<int> task, Task<int> other) => other.GetAwaiter();

    public static ConfiguredTaskAwaitable<int> ConfigureAwait(this Task<int> task, Task<int> other) =>
        other.ConfigureAwait(false);
}
