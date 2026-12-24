using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RoslynCodeLens.BackgroundTasks;
using RoslynCodeLens.Models;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests;

/// <summary>
/// Issue 790: a full reload supersedes the whole solution, and an idle server runs no collection that would hand
/// its memory back. The collection pauses the server, so it waits until no call has run for a while.
/// </summary>
public class IdleMemoryReleaseTests(FilterableSolutionFixture fixture) : IClassFixture<FilterableSolutionFixture>
{
    private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(10);
    private static readonly ProjectFilter Unrelated = new([], ["Sample.Unrelated"]);

    private readonly ManualTime _time = new();
    private int _releases;

    private IdleMemoryRelease CreateRelease() => new(() => _releases++, Quiet, _time);

    [Fact]
    public void Request_ReleasesOnceAfterTheQuietPeriod()
    {
        var release = CreateRelease();

        release.Request();
        _time.Advance(Quiet - TimeSpan.FromMilliseconds(1));
        Assert.Equal(0, _releases);

        _time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, _releases);

        _time.Advance(Quiet * 5);
        Assert.Equal(1, _releases);
    }

    [Fact]
    public void Work_HoldsBackTheRelease_UntilTheQuietPeriodAfterItsEnd()
    {
        var release = CreateRelease();
        var first = release.BeginWork();
        var second = release.BeginWork();
        release.Request();
        _time.Advance(Quiet * 3);
        first.Dispose();
        first.Dispose();
        _time.Advance(Quiet * 3);
        Assert.Equal(0, _releases);

        second.Dispose();
        _time.Advance(Quiet / 2);
        Assert.Equal(0, _releases);

        _time.Advance(Quiet / 2);
        Assert.Equal(1, _releases);
    }

    // The timer can fire just as a call starts, and the call can outlast the quiet period.
    [Fact]
    public void WorkRunningWhenTheTimerFires_KeepsTheRequest()
    {
        var release = CreateRelease();
        release.Request();
        _time.Advance(Quiet / 2);
        var work = release.BeginWork();
        _time.Advance(Quiet);
        Assert.Equal(0, _releases);

        work.Dispose();
        _time.Advance(Quiet);
        Assert.Equal(1, _releases);
    }

    // Restarting a timer does not stop a callback that was already on its way.
    [Fact]
    public void LateTimerCallback_WaitsOutTheRestOfTheQuietPeriod()
    {
        var release = CreateRelease();
        release.Request();
        _time.Advance(Quiet / 2);
        release.BeginWork().Dispose();
        _time.Advance(Quiet / 4);

        _time.RunTimersEarly();
        Assert.Equal(0, _releases);
        _time.Advance(Quiet / 2);
        Assert.Equal(0, _releases);

        _time.Advance(Quiet / 4);
        Assert.Equal(1, _releases);
    }

    [Fact]
    public void Work_WithoutARequest_ReleasesNothing()
    {
        var release = CreateRelease();
        release.BeginWork().Dispose();
        _time.Advance(Quiet * 2);
        Assert.Equal(0, _releases);

        release.Request();
        _time.Advance(Quiet);
        release.BeginWork().Dispose();
        _time.Advance(Quiet * 2);
        Assert.Equal(1, _releases);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ToolCall_HoldsBackTheRelease(bool fails)
    {
        var release = CreateRelease();
        release.Request();
        var tool = McpServerTool.Create(
            () =>
            {
                _time.Advance(Quiet * 2);
                Assert.Equal(0, _releases);
                return fails ? throw new InvalidOperationException("failed") : "done";
            },
            new McpServerToolCreateOptions { Name = "slow" });
        await using var services = new ServiceCollection().BuildServiceProvider();
        await using var server = McpServer.Create(
            new StreamServerTransport(Stream.Null, Stream.Null), new McpServerOptions(), serviceProvider: services);
        var request = new RequestContext<CallToolRequestParams>(server, new JsonRpcRequest { Method = "tools/call" })
        {
            Params = new CallToolRequestParams { Name = "slow" }
        };

        var result = await new StructuredErrorToolWrapper(tool) { IdleRelease = release }
            .InvokeAsync(request, CancellationToken.None);

        Assert.Equal(fails, result.IsError ?? false);
        Assert.Equal(0, _releases);
        _time.Advance(Quiet);
        Assert.Equal(1, _releases);
    }

    [Fact]
    public async Task BackgroundTask_HoldsBackTheRelease()
    {
        var release = CreateRelease();
        using var store = new BackgroundTaskStore { IdleRelease = release };
        release.Request();
        var finish = new TaskCompletionSource<object?>();
        var started = new TaskCompletionSource();

        store.Start("slow", _ =>
        {
            started.SetResult();
            return finish.Task;
        });
        await started.Task;
        _time.Advance(Quiet * 2);
        Assert.Equal(0, _releases);

        finish.SetResult(null);
        // The scope ends just after the task reports completion, on another thread.
        Assert.True(SpinWait.SpinUntil(() =>
        {
            _time.Advance(Quiet);
            return _releases == 1;
        }, TimeSpan.FromSeconds(30)));
    }

    // A queued task already refers to the solution it was started for.
    [Fact]
    public void QueuedBackgroundTask_HoldsBackTheRelease()
    {
        var release = CreateRelease();
        using var store = new BackgroundTaskStore { IdleRelease = release };
        using var start = new ManualResetEventSlim();
        // The handler runs on the worker thread when it takes over this context, so the task cannot start before Set.
        var holdWorker = new AsyncLocal<bool>(change =>
        {
            if (change is { ThreadContextChanged: true, CurrentValue: true })
                start.Wait(TimeSpan.FromSeconds(30));
        }) { Value = true };
        release.Request();

        var task = store.Start("queued", _ => Task.FromResult<object?>(null));
        _time.Advance(Quiet * 2);
        var releasesWhileQueued = _releases;
        var statusWhileQueued = store.Get(task.TaskId)!.Status;
        holdWorker.Value = false;
        start.Set();

        Assert.Equal(0, releasesWhileQueued);
        Assert.Equal(BackgroundTaskStatus.Running, statusWhileQueued);
        Assert.True(SpinWait.SpinUntil(() =>
        {
            _time.Advance(Quiet);
            return _releases == 1;
        }, TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void SeveralRequests_ReleaseOnce_AndALaterRequestReleasesAgain()
    {
        var release = CreateRelease();
        release.Request();
        release.Request();
        _time.Advance(Quiet);
        Assert.Equal(1, _releases);

        release.Request();
        _time.Advance(Quiet);
        Assert.Equal(2, _releases);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FullReload_ReleasesTheSupersededSolution(bool explicitReload)
    {
        using var manager = await LoadAsync();
        var superseded = LoadedState(manager);

        if (explicitReload)
        {
            await manager.ForceReloadAsync();
        }
        else
        {
            manager.SimulateFileChangeForTest(ProjectFile);
            _ = manager.GetLoadedSolution();
        }
        Assert.Equal(0, _releases);
        _time.Advance(Quiet);

        Assert.Equal(1, _releases);
        // The release frees nothing when something in the server still reaches the old state.
        MemoryRelease.CollectAndDecommit();
        Assert.False(superseded.IsAlive);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedFullReload_ReleasesWhatItOpened(bool explicitReload)
    {
        using var manager = await LoadAsync();
        manager.WorkspaceReopenedForTest = _ => throw new InvalidOperationException("compilation failed");

        if (explicitReload)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ForceReloadAsync());
        }
        else
        {
            manager.SimulateFileChangeForTest(ProjectFile);
            _ = manager.GetLoadedSolution();
        }
        _time.Advance(Quiet);

        Assert.Equal(1, _releases);
    }

    [Fact]
    public async Task Query_WithoutAReload_ReleasesNothing()
    {
        using var manager = await LoadAsync();

        _ = manager.GetLoadedSolution();
        _time.Advance(Quiet * 2);

        Assert.Equal(0, _releases);
    }

    [Fact]
    public async Task LoadSolution_ReplacingALoadedSolution_ReleasesTheOldOne()
    {
        using var solutions = MultiSolutionManager.CreateEmpty();
        solutions.IdleRelease = CreateRelease();
        await solutions.LoadSolutionAsync(fixture.SolutionPath);
        _time.Advance(Quiet);
        Assert.Equal(0, _releases);
        var replaced = await ActiveStateAsync(solutions);

        await solutions.LoadSolutionAsync(fixture.SolutionPath, Unrelated);
        _time.Advance(Quiet);

        Assert.Equal(1, _releases);
        MemoryRelease.CollectAndDecommit();
        Assert.False(replaced.IsAlive);
    }

    [Fact]
    public async Task Warmup_HoldsBackTheRelease()
    {
        using var manager = await LoadAsync();
        var finish = new TaskCompletionSource();
        var warmup = WarmUpAgainAsync(manager, finish.Task);

        manager.IdleRelease.Request();
        _time.Advance(Quiet * 2);
        Assert.Equal(0, _releases);

        finish.SetResult();
        await warmup;
        _time.Advance(Quiet);
        Assert.Equal(1, _releases);
    }

    // A solution unloaded or replaced while it still compiles stays in memory until the compilation ends.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WarmupOfADisposedManager_ReleasesWhatItCompiled(bool fails)
    {
        var manager = await LoadAsync();
        var finish = new TaskCompletionSource();
        var warmup = WarmUpAgainAsync(manager, finish.Task);
        manager.Dispose();

        if (fails)
            finish.SetException(new InvalidOperationException("compilation failed"));
        else
            finish.SetResult();
        await warmup;
        _time.Advance(Quiet);

        Assert.Equal(1, _releases);
    }

    private static Task WarmUpAgainAsync(SolutionManager manager, Task compileEnds) =>
        manager.WarmupAsync(async _ =>
        {
            await compileEnds;
            return [];
        }, manager.GetLoadedSolution().Solution, [], []);

    [Fact]
    public async Task LoadSolution_TwiceAtOnce_ReleasesTheOneThatIsDropped()
    {
        using var solutions = MultiSolutionManager.CreateEmpty();
        solutions.IdleRelease = CreateRelease();

        // Opening a solution takes far longer than reaching it, so the second call starts before the first is done.
        await Task.WhenAll(
            solutions.LoadSolutionAsync(fixture.SolutionPath, Unrelated),
            solutions.LoadSolutionAsync(fixture.SolutionPath, Unrelated));
        _time.Advance(Quiet);

        Assert.Single(solutions.ListSolutions());
        Assert.Equal(1, _releases);
    }

    private string ProjectFile => Path.Combine(
        Path.GetDirectoryName(fixture.SolutionPath)!, "Sample.Unrelated", "Sample.Unrelated.csproj");

    private async Task<SolutionManager> LoadAsync()
    {
        var manager = await SolutionManager.CreateAsync(fixture.SolutionPath, Unrelated);
        manager.IdleRelease = CreateRelease();
        await manager.WaitForWarmupAsync();
        return manager;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> ActiveStateAsync(MultiSolutionManager solutions)
    {
        await solutions.Resolve(null).WaitForWarmupAsync();
        return LoadedState(solutions.Resolve(null));
    }

    // Read by reflection in a method of its own, so neither the test nor a query keeps the state reachable.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference LoadedState(SolutionManager manager) =>
        new(typeof(SolutionManager).GetField("_loaded", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(manager));

    /// <summary>A clock that stands still until the test advances it, and then runs the timers that are due.</summary>
    private sealed class ManualTime : TimeProvider
    {
        private readonly List<ManualTimer> _timers = [];
        private TimeSpan _now;

        public void Advance(TimeSpan by)
        {
            _now += by;
            foreach (var timer in _timers.ToList())
                timer.RunIfDue();
        }

        public void RunTimersEarly()
        {
            foreach (var timer in _timers.ToList())
                timer.Run();
        }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _now.Ticks;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            timer.Change(dueTime, period);
            _timers.Add(timer);
            return timer;
        }

        private sealed class ManualTimer(ManualTime time, TimerCallback callback, object? state) : ITimer
        {
            private TimeSpan? _due;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Assert.Equal(Timeout.InfiniteTimeSpan, period);
                _due = dueTime == Timeout.InfiniteTimeSpan ? null : time._now + dueTime;
                return true;
            }

            public void Run()
            {
                _due = null;
                callback(state);
            }

            public void RunIfDue()
            {
                if (_due is { } due && due <= time._now)
                    Run();
            }

            public void Dispose() => _due = null;

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
