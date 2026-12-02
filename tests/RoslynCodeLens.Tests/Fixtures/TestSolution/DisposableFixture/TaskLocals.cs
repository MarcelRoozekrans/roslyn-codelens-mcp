using System;
using System.IO;
using System.Threading.Tasks;

namespace DisposableFixture;

// Task implements IDisposable, but a task does not need disposing, and CA2000 does not report
// tasks either. Neither a Task local nor a discarded Task is a disposal problem.
public sealed class CustomTask : Task
{
    public CustomTask() : base(() => { }) { }
}

public class TaskLocals
{
    // ============ TASKS: not reported ============

    public async Task TaskLocal()
    {
        Task delay = Task.Delay(10);
        await delay;
    }

    public async Task GenericTaskLocal()
    {
        Task<int> work = Compute();
        await work;
    }

    public async Task TaskLocalsAwaitedTogether()
    {
        Task delay = Task.Delay(10);
        Task<int> work = Compute();
        await Task.WhenAll(delay, work);
    }

    public void DiscardedContinuation(Task t)
    {
        t.ContinueWith(_ => { });
    }

    public void DerivedTaskLocal()
    {
        var custom = new CustomTask();
        custom.Start();
    }

    public void DiscardedDerivedTask()
    {
        new CustomTask();
    }

    public async Task ValueTaskLocal()
    {
        ValueTask<int> pending = ComputeValue();
        await pending;
    }

    // A type parameter constrained to Task is a task too, directly or through another type
    // parameter, even when another of its constraints is IDisposable. The locals are created
    // by a call, so a rule that skips copies of a parameter cannot hide them.
    public void ConstrainedTaskLocal<T>(Func<T> start) where T : Task
    {
        var pending = start();
        pending.Wait();
    }

    public void DiscardedConstrainedTask<T>(Func<T> start) where T : Task
    {
        start();
    }

    public void IndirectlyConstrainedTaskLocal<T, U>(Func<U> start) where T : Task where U : T
    {
        var pending = start();
        pending.Wait();
    }

    public void DiscardedIndirectlyConstrainedTask<T, U>(Func<U> start) where T : Task where U : T
    {
        start();
    }

    public void TaskAndDisposableConstrainedLocal<T>(Func<T> start) where T : Task, IDisposable
    {
        var pending = start();
        pending.Wait();
    }

    public void IndirectlyTaskAndAsyncDisposableConstrainedLocal<T, U>(Func<U> start)
        where T : Task
        where U : T, IAsyncDisposable
    {
        var pending = start();
        pending.Wait();
    }

    public void DiscardedTaskAndDisposableConstrained<T>(Func<T> start) where T : Task, IDisposable
    {
        start();
    }

    // ============ NOT A TASK: still reported ============

    public async Task StreamLocalBesideTask()
    {
        Task delay = Task.Delay(10);
        var stream = new MemoryStream();
        await delay;
        stream.WriteByte(1);
    }

    public void DiscardedStreamBesideTask(Task t)
    {
        t.ContinueWith(_ => { });
        new MemoryStream();
    }

    private static async Task<int> Compute()
    {
        await Task.Yield();
        return 1;
    }

    private static ValueTask<int> ComputeValue() => new(1);
}
