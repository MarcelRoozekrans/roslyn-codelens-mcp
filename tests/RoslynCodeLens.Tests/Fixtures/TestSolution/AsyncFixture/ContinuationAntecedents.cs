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

    // An explicit interface implementation can be called through the interface from anywhere.
    public sealed class BlockingExplicitImplementation : IProgress<Task>
    {
        public Task Track(Task run) => run.ContinueWith(t => ((IProgress<Task>)this).Report(t));

        void IProgress<Task>.Report(Task t) => t.Wait();
    }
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
