using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace AsyncFixture;

// Blocking reads of a ContinueWith continuation's antecedent, which has completed before the
// continuation runs. Methods named Antecedent* hold only such reads and must report nothing.
// Methods named Blocking* hold exactly one read find_async_violations must still report.
public class ContinuationAntecedents
{
    private readonly Task _other = Task.Delay(10);

    // ============ ANTECEDENT READS (must NOT be flagged) ============

    // The minimal code from the report: a private helper fed only by a continuation, and the
    // same read inline in the continuation.
    public Task AntecedentTrack(Task run) =>
        run.ContinueWith(t => AntecedentComplete(t), CancellationToken.None,
                         TaskContinuationOptions.None, TaskScheduler.Default);

    private static void AntecedentComplete(Task t)
    {
        try { t.GetAwaiter().GetResult(); }
        catch (Exception e) { Console.WriteLine(e.Message); }
    }

    public Task AntecedentInlineGetResult(Task run) =>
        run.ContinueWith(t => t.GetAwaiter().GetResult());

    public Task<int> AntecedentInlineResult(Task<int> run) =>
        run.ContinueWith(t => t.Result + 1);

    public Task AntecedentInlineWait(Task run) =>
        run.ContinueWith(t => t.Wait());

    public Task<int> AntecedentConfigureAwait(Task<int> run) =>
        run.ContinueWith(t => t.ConfigureAwait(false).GetAwaiter().GetResult());

    public Task AntecedentParenthesizedCast(Task<int> run) =>
        run.ContinueWith(t => ((Task)t!).Wait());

    public Task AntecedentAnonymousMethod(Task run) =>
        run.ContinueWith(delegate (Task t) { t.Wait(); });

    public Task<int> AntecedentNestedLambda(Task<int> run) =>
        run.ContinueWith(t =>
        {
            Func<int> read = () => t.Result;
            return read();
        });

    public Task AntecedentStateOverload(Task run) =>
        run.ContinueWith((t, state) => t.Wait(), null);

    public Task AntecedentNamedArgument(Task run) =>
        run.ContinueWith(scheduler: TaskScheduler.Default, continuationAction: t => t.Wait());

    // The method-group form: ContinueWith passes the antecedent as the helper's first parameter.
    public Task AntecedentMethodGroup(Task run) =>
        run.ContinueWith(AntecedentFromGroup);

    private static void AntecedentFromGroup(Task t) => t.GetAwaiter().GetResult();

    // A helper referenced both ways, the method group qualified with this.
    public Task AntecedentBothForms(Task run) =>
        run.ContinueWith(this.AntecedentBoth).ContinueWith(t => AntecedentBoth(t));

    private void AntecedentBoth(Task t) => t.Wait();

    // A helper on the Task<TResult> overload.
    public Task<int> AntecedentGenericHelper(Task<int> run) =>
        run.ContinueWith(t => AntecedentRead(t));

    private static int AntecedentRead(Task<int> t) => t.Result;

    // A local function fed only by ContinueWith.
    public Task AntecedentLocalFunction(Task run)
    {
        return run.ContinueWith(Done);

        static void Done(Task t) => t.GetAwaiter().GetResult();
    }

    // ConfigureAwait on a Task, whose awaitable is the non-generic ConfiguredTaskAwaitable.
    public Task AntecedentConfigureAwaitTask(Task run) =>
        run.ContinueWith(t => t.ConfigureAwait(false).GetAwaiter().GetResult());

    // A block-bodied local function fed only by ContinueWith.
    public Task AntecedentBlockLocalFunction(Task run)
    {
        return run.ContinueWith(Done);

        static void Done(Task t)
        {
            t.Wait();
        }
    }

    // An overload of the helper with other callers is a different method.
    public Task AntecedentOverloadedTrack(Task run) =>
        run.ContinueWith(t => AntecedentOverloaded(t));

    public int AntecedentOverloadedOther() => AntecedentOverloaded(1);

    private static void AntecedentOverloaded(Task t) => t.Wait();

    private static int AntecedentOverloaded(int value) => value;

    // A name that matches the helper but binds to something else is not a reference to it.
    public Task AntecedentSameNameTrack(Task run) =>
        run.ContinueWith(t => AntecedentSameName(t));

    public int AntecedentSameNameOther(SameName other) => other.AntecedentSameName;

    private static void AntecedentSameName(Task t) => t.Wait();

    public sealed class SameName
    {
        public int AntecedentSameName { get; } = 1;
    }

    // The antecedent handed to a helper after a captured value, as its second parameter.
    public Task AntecedentSecondParameterTrack(long id, Task run) =>
        run.ContinueWith(t => AntecedentSecondParameter(id, t), CancellationToken.None,
                         TaskContinuationOptions.None, TaskScheduler.Default);

    private static void AntecedentSecondParameter(long id, Task run)
    {
        try { run.GetAwaiter().GetResult(); }
        catch (Exception e) { Console.WriteLine($"{id}: {e.Message}"); }
    }

    // Named arguments in another order: the antecedent is matched by parameter, not by position.
    public Task AntecedentNamedSecondParameterTrack(long id, Task run) =>
        run.ContinueWith(t => AntecedentNamedSecondParameter(run: t, id: id));

    private static void AntecedentNamedSecondParameter(long id, Task run) => run.Wait();

    // A local function on the Task<TResult> overload, fed the antecedent as its second parameter.
    public Task<int> AntecedentLocalSecondParameter(Task<int> run)
    {
        return run.ContinueWith(t => Done(1, t));

        static int Done(int add, Task<int> t) => t.Result + add;
    }

    // A Wait or Result on a parameter that is not a task is not sync-over-async at all.
    public static void NotATaskWait(ManualResetEventSlim gate) => gate.Wait();

    public static int NotATaskResult(Holder holder) => holder.Result;

    public sealed class Holder
    {
        public int Result { get; } = 1;
    }

    // ============ STILL REPORTED (exactly one each) ============

    // A different task, captured from outside the continuation.
    public Task BlockingOtherTask(Task run) =>
        run.ContinueWith(_ => _other.GetAwaiter().GetResult());

    // The continuation's second parameter is its state, not the antecedent.
    public Task BlockingStateParameter(Task run, Task other) =>
        run.ContinueWith((_, state) => ((Task)state!).Wait(), other);

    // The antecedent parameter is replaced before the read.
    public Task BlockingReassignedParameter(Task run) =>
        run.ContinueWith(t =>
        {
            t = _other;
            t.Wait();
        });

    // The antecedent parameter is replaced by a nested lambda before the read.
    public Task BlockingReassignedInNestedLambda(Task run) =>
        run.ContinueWith(t =>
        {
            Action swap = () => t = _other;
            swap();
            t.Wait();
        });

    // A lambda passed to something other than ContinueWith.
    public Task BlockingTaskRun(Task t) =>
        Task.Run(() => t.GetAwaiter().GetResult());

    // A method named ContinueWith that is not the framework's.
    public void BlockingLookalikeContinueWith(Lookalike lookalike) =>
        lookalike.ContinueWith(t => t.Wait());

    // A private helper with one other caller, which passes a task that may be running.
    public Task BlockingMixedCallersTrack(Task run) =>
        run.ContinueWith(t => BlockingMixedCallers(t));

    public void BlockingMixedCallersDirect(Task running) => BlockingMixedCallers(running);

    private static void BlockingMixedCallers(Task t) => t.Wait();

    // A private helper also turned into a delegate that can be called with any task.
    public Task BlockingStoredHelperTrack(Task run)
    {
        Action<Task> stored = BlockingStoredHelper;
        return run.ContinueWith(t => BlockingStoredHelper(t));
    }

    private static void BlockingStoredHelper(Task t) => t.Wait();

    // A private helper fed something other than the antecedent from inside a continuation.
    public Task BlockingHelperFedOtherTrack(Task run) =>
        run.ContinueWith(_ => BlockingHelperFedOther(_other));

    private static void BlockingHelperFedOther(Task t) => t.Wait();

    // A private helper that replaces its parameter before the read.
    public Task BlockingHelperReassignsTrack(Task run) =>
        run.ContinueWith(t => BlockingHelperReassigns(t, _other));

    private static void BlockingHelperReassigns(Task t, Task other)
    {
        t = other;
        t.Wait();
    }

    // A helper that is not private: its callers can be anywhere.
    public Task BlockingInternalHelperTrack(Task run) =>
        run.ContinueWith(t => BlockingInternalHelper(t));

    internal static void BlockingInternalHelper(Task t) => t.GetAwaiter().GetResult();

    // A private helper that is never referenced.
    private static void BlockingUnreferencedHelper(Task t) => t.Wait();

    // An extension GetAwaiter may return any task's awaiter.
    public Task BlockingExtensionGetAwaiter(Task run) =>
        run.ContinueWith(t => ((IAsyncResult)t).GetAwaiter().GetResult());

    // An awaiter held in a local is not traced back to its task.
    public Task BlockingAwaiterLocal(Task run) =>
        run.ContinueWith(t =>
        {
            var awaiter = t.GetAwaiter();
            awaiter.GetResult();
        });

    // A task returned by a call, unqualified or qualified, may be another task.
    public Task BlockingUnqualifiedCall(Task run) =>
        run.ContinueWith(t => Next(t).GetAwaiter().GetResult());

    public Task BlockingQualifiedCall(Task run) =>
        run.ContinueWith(t => this.Next(t).GetAwaiter().GetResult());

    private Task Next(Task t) => _other;

    // A lambda passed as another argument than a ContinueWith continuation.
    public void BlockingLambdaSecondArgument(Task run) => Apply(run, t => t.Wait());

    private static void Apply(Task task, Action<Task> action) => action(task);

    // A helper whose first argument is left to its default value.
    public Task BlockingOptionalHelperTrack(Task run) =>
        run.ContinueWith(_ => BlockingOptionalHelper());

    private static void BlockingOptionalHelper(Task? t = null) => t!.Wait();

    // The antecedent goes to another parameter than the one read.
    public Task BlockingAntecedentToOtherTrack(Task run) =>
        run.ContinueWith(t => BlockingAntecedentToOther(t, _other));

    private static void BlockingAntecedentToOther(Task antecedent, Task other) => other.Wait();

    // Named arguments put the antecedent second in the call, but it binds to the first parameter.
    public Task BlockingNamedSwapTrack(Task run) =>
        run.ContinueWith(t => BlockingNamedSwap(other: _other, antecedent: t));

    private static void BlockingNamedSwap(Task antecedent, Task other) => other.Wait();

    // A second parameter left to its default value.
    public Task BlockingOptionalSecondTrack(Task run) =>
        run.ContinueWith(t => BlockingOptionalSecond(1));

    private static void BlockingOptionalSecond(long id, Task? run = null) => run!.Wait();

    // A helper fed the antecedent in one call and another task in another.
    public Task BlockingMixedSecondTrack(Task run) =>
        run.ContinueWith(t => BlockingMixedSecond(1, t)).ContinueWith(_ => BlockingMixedSecond(2, _other));

    private static void BlockingMixedSecond(long id, Task run) => run.Wait();

    // A helper fed the continuation's state, its second parameter, not the antecedent.
    public Task BlockingHelperFedStateTrack(Task run, Task other) =>
        run.ContinueWith((_, state) => BlockingHelperFedState(1, (Task)state!), other);

    private static void BlockingHelperFedState(long id, Task run) => run.Wait();

    // A helper that replaces its second parameter before the read.
    public Task BlockingHelperReassignsSecondTrack(Task run) =>
        run.ContinueWith(t => BlockingHelperReassignsSecond(1, t));

    private void BlockingHelperReassignsSecond(long id, Task run)
    {
        run = _other;
        run.Wait();
    }

    // An element of a params array is not a parameter, even when it is the antecedent.
    public Task BlockingParamsHelperTrack(Task run) =>
        run.ContinueWith(t => BlockingParamsHelper(1, t));

    private static void BlockingParamsHelper(long id, params Task[] runs) => runs[0].Wait();

    // The antecedent passed first, and the parameter read left to its default value.
    public Task BlockingOptionalAfterAntecedentTrack(Task run) =>
        run.ContinueWith(t => BlockingOptionalAfterAntecedent(t));

    private static void BlockingOptionalAfterAntecedent(Task antecedent, Task? other = null) => other!.Wait();

    // A helper that replaces its second parameter through a ref local before the read.
    public Task BlockingHelperWritesThroughRefLocalTrack(Task run) =>
        run.ContinueWith(t => BlockingHelperWritesThroughRefLocal(1, t));

    private void BlockingHelperWritesThroughRefLocal(long id, Task run)
    {
        ref Task alias = ref run;
        alias = _other;
        run.Wait();
    }

    // A user-defined conversion can return another task, so a cast through one is not the
    // antecedent: as a helper's argument, second or first, and as the receiver of the read.
    public Task BlockingConvertedSecondArgumentTrack(Task run) =>
        run.ContinueWith(t => BlockingConvertedSecondArgument(0, (Redirect)t));

    private static void BlockingConvertedSecondArgument(long id, Task run) => run.Wait();

    public Task BlockingConvertedFirstArgumentTrack(Task run) =>
        run.ContinueWith(t => BlockingConvertedFirstArgument((Redirect)t));

    private static void BlockingConvertedFirstArgument(Task run) => run.Wait();

    public Task BlockingConvertedReceiver(Task run) =>
        run.ContinueWith(t => ((Task)(Redirect)t).Wait());

    public Task BlockingConvertedAwaiter(Task run) =>
        run.ContinueWith(t => ((Task)(Redirect)t).GetAwaiter().GetResult());

    // The operator is declared on a base of the cast's type, so a downcast follows it, as a
    // helper's argument and as the receiver of the read.
    public Task BlockingConvertedThroughBaseTrack(Task run) =>
        run.ContinueWith(t => BlockingConvertedThroughBase(0, (DerivedRedirect)t));

    private static void BlockingConvertedThroughBase(long id, Task run) => run.Wait();

    public Task BlockingConvertedThroughBaseReceiver(Task run) =>
        run.ContinueWith(t => ((Task)(DerivedRedirect)t).Wait());

    // A reference conversion keeps the antecedent, also as a helper's second argument.
    public Task AntecedentCastSecondArgumentTrack(Task<int> run) =>
        run.ContinueWith(t => AntecedentCastSecondArgument(0, (Task)t));

    private static void AntecedentCastSecondArgument(long id, Task run) => run.Wait();

    // An explicit interface implementation can be called through the interface from anywhere.
    public sealed class BlockingExplicitImplementation : IProgress<Task>
    {
        public Task Track(Task run) => run.ContinueWith(t => ((IProgress<Task>)this).Report(t));

        void IProgress<Task>.Report(Task t) => t.Wait();
    }
}

// Converts from a task and back to another one.
public sealed class Redirect
{
    public static explicit operator Redirect(Task task) => new();

    public static implicit operator Task(Redirect redirect) => Task.Delay(10);
}

// Converts from a task to a base type, which a cast to the derived type then downcasts.
public class BaseRedirect
{
    public static explicit operator BaseRedirect(Task task) => new DerivedRedirect();
}

public sealed class DerivedRedirect : BaseRedirect
{
    public static implicit operator Task(DerivedRedirect redirect) => Task.Delay(10);
}

// Its continuation takes a Task first, like the framework's, but it is not Task.ContinueWith.
public class Lookalike
{
    public void ContinueWith(Action<Task> continuation) => continuation(Task.Delay(10));
}

public static class ContinuationAntecedentExtensions
{
    // The method group binds other to the first parameter, so it is not the antecedent.
    public static Task BlockingExtensionGroupTrack(Task run, Task other) =>
        run.ContinueWith(other.BlockingExtensionGroup);

    private static void BlockingExtensionGroup(this Task t, Task antecedent) => t.Wait();

    // Stands in for GetAwaiter on a task cast to IAsyncResult, with another task's awaiter.
    public static TaskAwaiter GetAwaiter(this IAsyncResult result) => Task.Delay(10).GetAwaiter();
}

// A private member of a C# 14 extension block, called from the block's continuation and from
// outside the block with a task that may still be running.
public static class ContinuationPrivateExtensionMember
{
    extension(Task)
    {
        public static Task TrackPrivateMember(Task run) =>
            run.ContinueWith(t => Task.BlockingPrivateExtensionMember(1, t));

        private static void BlockingPrivateExtensionMember(long id, Task run) => run.Wait();
    }

    public static void CallsPrivateMemberDirectly(Task running) => Task.BlockingPrivateExtensionMember(2, running);
}

// A parameter of a C# 14 extension block belongs to the block, not to a method.
public static class ContinuationExtensionBlock
{
    extension(Task t)
    {
        public void BlockingExtensionBlock() => t.Wait();
    }
}

// A private helper whose callers are in the other part, ContinuationAntecedentsPartial.cs.
public partial class PartialAntecedents
{
    private static void AntecedentPartialHelper(Task t) => t.Wait();

    private static void BlockingPartialHelper(Task t) => t.Wait();

    // A partial method is not recognised: the read is in its implementation part, in the other file.
    private partial void BlockingPartialMethod(Task t);
}
