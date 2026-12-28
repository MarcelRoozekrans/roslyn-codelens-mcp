using System.Collections.Concurrent;
using RoslynCodeLens;
using RoslynCodeLens.BackgroundTasks;
using RoslynCodeLens.Models;
using RoslynCodeLens.Tests.Fixtures;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests;

public class MultiSolutionManagerFilterTests : IClassFixture<FilterableSolutionFixture>
{
    private const int AllProjects = 6;
    private static readonly ProjectFilter App = new(["App.*"], []);
    private static readonly ProjectFilter Unrelated = new([], ["Sample.Unrelated"]);
    private static readonly ProjectFilter Shared = new([], ["Shared.Common"]);

    private readonly string _slnx;

    public MultiSolutionManagerFilterTests(FilterableSolutionFixture fixture) => _slnx = fixture.SolutionPath;

    [Fact]
    public async Task LoadSolutionAsync_RepeatedCallWithDifferentFilter_ReplacesPreviousLoad()
    {
        using var manager = MultiSolutionManager.CreateEmpty();

        await manager.LoadSolutionAsync(_slnx, App);
        var firstActiveCount = ProjectNames(manager).Length;

        await manager.LoadSolutionAsync(_slnx, Unrelated);

        Assert.Equal(5, firstActiveCount);
        Assert.Equal(["Sample.Unrelated"], ProjectNames(manager));
        Assert.Single(manager.ListSolutions());   // replace, not coexist
    }

    // Issue 796: the loaded solution was dropped before its replacement had loaded.
    [Fact]
    public async Task LoadSolutionAsync_FailedReplacement_KeepsTheLoadedSolution()
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        await manager.LoadSolutionAsync(_slnx, Unrelated);
        var loaded = manager.Resolve(null);

        await Assert.ThrowsAsync<McpToolException>(() =>
            manager.LoadSolutionAsync(_slnx, new ProjectFilter([], ["No.Such.Project"])));

        Assert.Same(loaded, manager.Resolve(null));
        await loaded.ForceReloadAsync();   // throws on a disposed manager
        Assert.Equal(["Sample.Unrelated"], ProjectNames(manager));
    }

    [Fact]
    public async Task LoadSolutionAsync_ReplacementThatDoesNotCompile_KeepsTheLoadedSolution()
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        await manager.LoadSolutionAsync(_slnx, Unrelated);
        var loaded = manager.Resolve(null);
        manager.OpenSolution = async (path, filter) =>
        {
            var opened = await SolutionManager.CreateAsync(path, filter);
            await opened.WaitForWarmupAsync();
            opened.FailWarmupForTest(new InvalidOperationException("compilation failed"));
            return opened;
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.LoadSolutionAsync(_slnx, App));

        Assert.Same(loaded, manager.Resolve(null));
        await loaded.ForceReloadAsync();
    }

    [Fact]
    public async Task LoadSolutionAsync_WhileTheReplacementLoads_TheLoadedSolutionAnswers()
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        await manager.LoadSolutionAsync(_slnx, Unrelated);
        string[]? duringLoad = null;
        manager.OpenSolution = (path, filter) =>
        {
            duringLoad = ProjectNames(manager);
            return SolutionManager.CreateAsync(path, filter);
        };

        await manager.LoadSolutionAsync(_slnx, App);

        Assert.Equal(["Sample.Unrelated"], duringLoad);
        Assert.Equal(5, ProjectNames(manager).Length);
    }

    [Fact]
    public async Task LoadSolutionAsync_WholeSolution_WidensAFilteredLoad_AndKeepsAWholeOne()
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        await manager.LoadSolutionAsync(_slnx, Unrelated);

        await manager.LoadSolutionAsync(_slnx, wholeSolution: true);

        var whole = manager.Resolve(null);
        Assert.Equal(AllProjects, ProjectNames(manager).Length);

        await manager.LoadSolutionAsync(_slnx, wholeSolution: true);

        Assert.Same(whole, manager.Resolve(null));
    }

    [Fact]
    public async Task LoadSolutionAsync_WholeSolution_ReplacesAWholeOneThatDidNotCompile()
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        await manager.LoadSolutionAsync(_slnx);
        var failed = manager.Resolve(null);
        await failed.WaitForWarmupAsync();
        failed.FailWarmupForTest(new InvalidOperationException("compilation failed"));

        await manager.LoadSolutionAsync(_slnx, wholeSolution: true);

        Assert.Equal(AllProjects, ProjectNames(manager).Length);
    }

    [CaseInsensitivePathsFact]
    public async Task ListSolutions_PathGivenInAnotherCase_StillMarksTheSolutionActive()
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        await manager.LoadSolutionAsync(_slnx, Unrelated);

        await manager.LoadSolutionAsync(_slnx.ToUpperInvariant());

        Assert.True(Assert.Single(manager.ListSolutions()).IsActive);
    }

    [Fact]
    public async Task LoadSolutionAsync_WithoutAFilter_KeepsTheFilteredLoad()
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        await manager.LoadSolutionAsync(_slnx, Unrelated);
        var filtered = manager.Resolve(null);

        await manager.LoadSolutionAsync(_slnx);

        Assert.Same(filtered, manager.Resolve(null));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoadSolutionTool_WholeSolutionWithAFilter_IsRefused(bool background)
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        using var store = new BackgroundTaskStore();

        var error = await Assert.ThrowsAsync<McpToolException>(() => LoadSolutionTool.Execute(
            manager, store, _slnx, include: ["App.*"], background: background, wholeSolution: true));

        Assert.Equal(ToolErrorCode.InvalidArgument, error.Code);
        Assert.Empty(manager.ListSolutions());
    }

    // The loads are let go in the opposite order, which must not matter.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentLoads_RunInTheOrderTheyWereCalled_AndEachReturnsItsOwn(bool alreadyLoaded)
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        if (alreadyLoaded)
            await manager.LoadSolutionAsync(_slnx, Shared);
        var loads = new HeldLoads(manager);
        var earlier = manager.LoadSolutionAsync(_slnx, App);
        var later = manager.LoadSolutionAsync(_slnx, Unrelated);

        loads.LetGo(Unrelated);
        loads.LetGo(App);
        var first = (await earlier).Loaded;
        var second = (await later).Loaded;

        Assert.Equal([App, Unrelated], loads.Opened);
        Assert.Equal(5, first.Compilations.Count);
        Assert.Same(second, manager.Resolve(null).GetLoadedSolution());
        Assert.Equal(["Sample.Unrelated"], ProjectNames(manager));
        Assert.Single(manager.ListSolutions());
    }

    [Fact]
    public async Task ConcurrentLoads_AFailedOneDoesNotStopTheNext()
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        var earlier = manager.LoadSolutionAsync(_slnx, new ProjectFilter([], ["No.Such.Project"]));
        var later = manager.LoadSolutionAsync(_slnx, Unrelated);

        await Assert.ThrowsAsync<McpToolException>(() => earlier);
        await later;

        Assert.Equal(["Sample.Unrelated"], ProjectNames(manager));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentLoads_OfTheWholeSolution_OpenItOnce(bool wholeSolution)
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        var loads = new HeldLoads(manager);
        var earlier = manager.LoadSolutionAsync(_slnx, wholeSolution: wholeSolution);
        var later = manager.LoadSolutionAsync(_slnx, wholeSolution: wholeSolution);

        loads.LetGo(null);

        Assert.Same((await earlier).Loaded, (await later).Loaded);
        Assert.Single(loads.Opened);
    }

    [Fact]
    public async Task WholeSolution_AfterAFirstLoadThatDidNotCompile_LoadsItAgain()
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        var opened = 0;
        manager.OpenSolution = async (path, filter) =>
        {
            var solution = await SolutionManager.CreateAsync(path, filter);
            await solution.WaitForWarmupAsync();
            if (++opened == 1)
                solution.FailWarmupForTest(new InvalidOperationException("compilation failed"));
            return solution;
        };

        var earlier = manager.LoadSolutionAsync(_slnx, wholeSolution: true);
        var later = manager.LoadSolutionAsync(_slnx, wholeSolution: true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => earlier);
        await later;

        Assert.Equal(2, opened);
        Assert.Equal(AllProjects, ProjectNames(manager).Length);
    }

    [Fact]
    public async Task LoadWithoutAFilter_WhileAReplacementLoads_ActivatesWithoutWaiting()
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        var loaded = (await manager.LoadSolutionAsync(_slnx, Unrelated)).Loaded;
        var loads = new HeldLoads(manager);
        var replacement = manager.LoadSolutionAsync(_slnx, App);

        var activation = await manager.LoadSolutionAsync(_slnx).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Same(loaded, activation.Loaded);
        Assert.False(replacement.IsCompleted);
        loads.LetGo(App);
        await replacement;
    }

    // The place in line is taken by the call, not when its task gets a thread.
    [Fact]
    public async Task BackgroundLoad_IsFollowedByTheCallAfterIt_AndReportsItsOwnProjects()
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        using var store = new BackgroundTaskStore();
        await manager.LoadSolutionAsync(_slnx);

        var task = (BackgroundTaskInfo)await LoadSolutionTool.Execute(
            manager, store, _slnx, include: ["App.*"], background: true);
        await LoadSolutionTool.Execute(manager, store, _slnx, wholeSolution: true);

        Assert.Equal(AllProjects, ProjectNames(manager).Length);
        Assert.Contains("\"loadedProjects\":5", await ResultAsync(store, task), StringComparison.Ordinal);
    }

    // An unload that was confirmed must not be undone by a load that was called before it.
    [Fact]
    public async Task Unload_WhileAReplacementLoads_FailsTheCallsBeforeIt_ButNotTheOneAfter()
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        await manager.LoadSolutionAsync(_slnx, Unrelated);
        var loads = new HeldLoads(manager);
        var running = manager.LoadSolutionAsync(_slnx, App);
        var waiting = manager.LoadSolutionAsync(_slnx, wholeSolution: true);
        var rebuild = manager.RebuildAsync(_slnx);

        await loads.StartedAsync(App);
        manager.UnloadSolution(_slnx);

        // A call made after the unload does not wait for the ones before it.
        loads.LetGo(Shared);
        await manager.LoadSolutionAsync(_slnx, Shared);
        Assert.False(running.IsCompleted);
        loads.LetGo(App);

        foreach (var call in new Task[] { running, waiting, rebuild })
        {
            var error = await Assert.ThrowsAsync<McpToolException>(() => call);
            Assert.Contains("was unloaded", error.Message, StringComparison.Ordinal);
        }
        Assert.Equal(["Shared.Common"], ProjectNames(manager));
        Assert.Equal([App, Shared], loads.Opened);
    }

    [Fact]
    public async Task Unload_WhileAReplacementLoads_LeavesNothingLoaded()
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        await manager.LoadSolutionAsync(_slnx, Unrelated);
        var loads = new HeldLoads(manager);
        var running = manager.LoadSolutionAsync(_slnx, App);

        await loads.StartedAsync(App);
        manager.UnloadSolution(_slnx);
        loads.LetGo(App);

        await Assert.ThrowsAsync<McpToolException>(() => running);
        Assert.Empty(manager.ListSolutions());
    }

    [Fact]
    public async Task Unload_WhileARebuildRuns_FailsTheRebuild()
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        await manager.LoadSolutionAsync(_slnx, Unrelated);
        manager.Resolve(null).WorkspaceReopenedForTest = _ => manager.UnloadSolution(_slnx);

        var error = await Assert.ThrowsAsync<McpToolException>(() => manager.RebuildAsync(_slnx));

        Assert.Contains("was unloaded", error.Message, StringComparison.Ordinal);
        Assert.Empty(manager.ListSolutions());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rebuild_WhileAReplacementLoads_RebuildsTheReplacement(bool background)
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        using var store = new BackgroundTaskStore();
        await manager.LoadSolutionAsync(_slnx, Unrelated);
        var loads = new HeldLoads(manager);
        var replacement = manager.LoadSolutionAsync(_slnx, App);

        string result;
        if (background)
        {
            var task = StartBackgroundTaskTool.Execute(manager, store, "rebuild_solution");
            loads.LetGo(App);
            result = await ResultAsync(store, task);
        }
        else
        {
            var rebuild = RebuildSolutionTool.Execute(manager);
            loads.LetGo(App);
            result = await rebuild;
        }

        Assert.Contains(background ? "\"projectCount\":5" : "5 project(s)", result, StringComparison.Ordinal);

        // The load reports what it loaded itself, not what the rebuild after it put in place.
        var loaded = (await replacement).Loaded;
        Assert.Equal(5, loaded.Compilations.Count);
        Assert.NotEqual(loaded.Solution.Id, manager.Resolve(null).GetLoadedSolution().Solution.Id);
    }

    // The replacement starts its watchers while the old solution still holds its own, which can exhaust the host's limit.
    [Fact]
    public async Task Replacement_WithoutWatchHandles_StartsWatchingOnceTheOldSolutionIsGone()
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        await manager.LoadSolutionAsync(_slnx, Unrelated);
        var reloads = 0;
        manager.OpenSolution = (path, filter) => OpenWithoutWatchHandlesAsync(path, filter, () => reloads++);

        var result = await manager.LoadSolutionAsync(_slnx, App);

        var replacement = manager.Resolve(null);
        Assert.Null(result.FileWatchWarning);
        Assert.Null(replacement.FileWatchFailure);

        // An edit made before that reached no watcher, so the first query reads the files again, once.
        _ = replacement.GetLoadedSolution();
        _ = replacement.GetLoadedSolution();
        Assert.Equal(1, reloads);
    }

    // The reload that catches up on missed edits belongs to the next query. In the reply it would read the solution twice.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplacementThatResumesWatching_IsNotReloadedForTheReply(bool background)
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        using var store = new BackgroundTaskStore();
        await manager.LoadSolutionAsync(_slnx, Unrelated);
        var reloads = 0;
        manager.OpenSolution = (path, filter) => OpenWithoutWatchHandlesAsync(path, filter, () => reloads++);

        var reply = await LoadSolutionTool.Execute(manager, store, _slnx, include: ["App.*"], background: background);
        if (reply is BackgroundTaskInfo task)
            await ResultAsync(store, task);

        Assert.Equal(0, reloads);
        Assert.Equal(5, ProjectNames(manager).Length);
        Assert.Equal(1, reloads);
    }

    [CaseSensitivePathsFact]
    public async Task SolutionsWhosePathsDifferOnlyInCase_AreLoadedSideBySide()
    {
        // Names of its own: the test runs for each target framework work in this folder at the same time.
        var folder = Path.GetDirectoryName(_slnx)!;
        var id = Guid.NewGuid().ToString("N");
        var first = Path.Combine(folder, $"case-{id}.slnx");
        var other = Path.Combine(folder, $"CASE-{id}.slnx");
        try
        {
            File.Copy(_slnx, first);
            File.Copy(_slnx, other);
            using var manager = MultiSolutionManager.CreateEmpty();
            await manager.LoadSolutionAsync(first, Unrelated);
            await manager.LoadSolutionAsync(other, App);

            var listed = manager.ListSolutions();
            Assert.Equal(1, Assert.Single(listed, s => string.Equals(s.Path, first, StringComparison.Ordinal)).ProjectCount);
            var active = Assert.Single(listed, s => s.IsActive);
            Assert.Equal(other, active.Path);
            Assert.Equal(5, active.ProjectCount);

            manager.UnloadSolution(other);
            Assert.Throws<McpToolException>(() => manager.UnloadSolution(other));

            Assert.Equal(first, Assert.Single(manager.ListSolutions(), s => s.IsActive).Path);
        }
        finally
        {
            File.Delete(first);
            File.Delete(other);
        }
    }

    // What the call was reading is gone, so its own error would send the caller the wrong way.
    [Fact]
    public async Task Unload_WhileAFirstLoadThatDidNotCompileEnds_ReportsTheUnload()
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        manager.OpenSolution = async (path, filter) =>
        {
            var solution = await SolutionManager.CreateAsync(path, filter);
            await solution.WaitForWarmupAsync();
            var loaded = solution.GetLoadedSolution();
            solution.FailWarmupForTest(new InvalidOperationException("compilation failed"));
            var starts = 0;
            solution.AttachTrackerForTest(new FileChangeTracker(loaded, path, _ =>
            {
                if (++starts == 1)
                    throw new IOException("no inotify instance left");
                if (starts == 2)
                    manager.UnloadSolution(path);
            }));
            return solution;
        };

        var error = await Assert.ThrowsAsync<McpToolException>(() => manager.LoadSolutionAsync(_slnx));

        Assert.Contains("was unloaded", error.Message, StringComparison.Ordinal);
    }

    // Activating does not wait in line, but the unload still ends it.
    [Fact]
    public async Task Unload_WhileAnActivationReadsTheSolution_FailsTheActivation()
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        await manager.LoadSolutionAsync(_slnx, Unrelated);
        manager.OpenSolution = (path, filter) =>
            OpenWithoutWatchHandlesAsync(path, filter, () => manager.UnloadSolution(path));
        await manager.LoadSolutionAsync(_slnx, App);

        // Its read is the first one after watching resumed, so it reloads the solution, and that unloads it.
        var error = await Assert.ThrowsAsync<McpToolException>(() => manager.LoadSolutionAsync(_slnx));

        Assert.Contains("was unloaded", error.Message, StringComparison.Ordinal);
        Assert.Empty(manager.ListSolutions());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dispose_WhileALoadRuns_DisposesWhatItOpened(bool alreadyLoaded)
    {
        var manager = MultiSolutionManager.CreateEmpty();
        if (alreadyLoaded)
            await manager.LoadSolutionAsync(_slnx, Unrelated);
        SolutionManager? opened = null;
        manager.OpenSolution = async (path, filter) =>
        {
            opened = await SolutionManager.CreateAsync(path, filter);
            manager.Dispose();
            return opened;
        };

        await Assert.ThrowsAsync<ObjectDisposedException>(() => manager.LoadSolutionAsync(_slnx, App));

        await Assert.ThrowsAsync<ObjectDisposedException>(() => opened!.ForceReloadAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => manager.LoadSolutionAsync(_slnx, App));
    }

    // A solution named at startup is registered before it has compiled, so whether it is usable is not known yet.
    [Fact]
    public async Task WholeSolution_WhileTheStartupCompilationFails_DoesNotActivateTheFailedSolution()
    {
        const string healthy = "/x/Healthy.slnx";
        var compiled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var starting = await SolutionManager.CreateAsync(_slnx);
        await starting.WaitForWarmupAsync();
        starting.FailWarmupForTest(compiled.Task, new InvalidOperationException("compilation failed"));
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        starting.WarmupAwaitedForTest = () => waiting.TrySetResult();
        using var manager = MultiSolutionManager.CreateForTesting(
            new Dictionary<string, SolutionManager>(StringComparer.Ordinal)
            {
                [healthy] = SolutionManager.CreateEmpty(),
                [_slnx] = starting,
            }, healthy);
        manager.OpenSolution = (_, _) => throw new IOException("cannot be opened");

        var load = manager.LoadSolutionAsync(_slnx, wholeSolution: true);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(60));
        compiled.SetResult();

        await Assert.ThrowsAsync<IOException>(() => load);
        Assert.Equal(healthy, Assert.Single(manager.ListSolutions(), s => s.IsActive).Path);
    }

    [Fact]
    public async Task Unload_WhileAWholeSolutionLoadWaitsForTheStartupCompilation_FailsTheLoad()
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        await manager.LoadSolutionAsync(_slnx);
        var compiled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var starting = manager.Resolve(null);
        starting.FailWarmupForTest(compiled.Task, new InvalidOperationException("compilation failed"));
        starting.WarmupAwaitedForTest = () => waiting.TrySetResult();
        var loads = new HeldLoads(manager);

        var load = manager.LoadSolutionAsync(_slnx, wholeSolution: true);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(60));
        manager.UnloadSolution(_slnx);
        compiled.SetResult();

        var error = await Assert.ThrowsAsync<McpToolException>(() => load);
        Assert.Contains("was unloaded", error.Message, StringComparison.Ordinal);
        Assert.Empty(loads.Opened);
        Assert.Empty(manager.ListSolutions());
    }

    // By then the new solution is in place, so it must not be cleaned up in place of the old one.
    [Fact]
    public async Task Replacement_WhenCleaningUpTheOldSolutionFails_StaysLoaded()
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        await manager.LoadSolutionAsync(_slnx, Unrelated);
        manager.IdleRelease = new IdleMemoryRelease(() => { }, TimeSpan.FromSeconds(1), new BrokenTimers());

        var result = await manager.LoadSolutionAsync(_slnx, App);

        Assert.Equal(5, result.Loaded.Compilations.Count);
        await manager.Resolve(null).ForceReloadAsync();   // throws on a disposed manager
    }

    private sealed class BrokenTimers : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => new Broken();

        private sealed class Broken : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new IOException("clean-up failed");
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    /// <summary>Opens a solution whose watchers do not start the first time, as when the host is out of watch handles.</summary>
    private static async Task<SolutionManager> OpenWithoutWatchHandlesAsync(
        string path, ProjectFilter? filter, Action reloaded)
    {
        var starts = 0;
        var solution = await SolutionManager.CreateAsync(path, filter);
        await solution.WaitForWarmupAsync();
        solution.AttachTrackerForTest(new FileChangeTracker(solution.GetLoadedSolution(), path, _ =>
        {
            if (++starts == 1)
                throw new IOException("no inotify instance left");
        }));
        Assert.NotNull(solution.FileWatchFailure);
        solution.WorkspaceReopenedForTest = _ => reloaded();
        return solution;
    }

    private static async Task<string> ResultAsync(BackgroundTaskStore store, BackgroundTaskInfo task)
    {
        for (var i = 0; i < 600; i++)
        {
            var info = store.Get(task.TaskId)!;
            if (info.Status != BackgroundTaskStatus.Running)
            {
                Assert.True(info.Status == BackgroundTaskStatus.Succeeded, info.ErrorMessage);
                return System.Text.Json.JsonSerializer.Serialize(info.Result);
            }
            await Task.Delay(100);
        }
        throw new TimeoutException("The background task did not finish.");
    }

    private static string[] ProjectNames(MultiSolutionManager manager) =>
        manager.Resolve(null).GetLoadedSolution().Solution.Projects.Select(p => p.Name).ToArray();

    /// <summary>Holds each load of a manager until the test lets the one with that filter go, before or after it starts.</summary>
    private sealed class HeldLoads
    {
        private static readonly ProjectFilter Whole = new([], []);
        private readonly ConcurrentDictionary<ProjectFilter, TaskCompletionSource> _held = new(ReferenceEqualityComparer.Instance);
        private readonly ConcurrentDictionary<ProjectFilter, TaskCompletionSource> _started = new(ReferenceEqualityComparer.Instance);
        private readonly ConcurrentQueue<ProjectFilter?> _opened = new();

        public HeldLoads(MultiSolutionManager manager) => manager.OpenSolution = async (path, filter) =>
        {
            _opened.Enqueue(filter);
            Started(filter).TrySetResult();
            await Hold(filter).Task;
            return await SolutionManager.CreateAsync(path, filter);
        };

        public IEnumerable<ProjectFilter?> Opened => _opened;

        public void LetGo(ProjectFilter? filter) => Hold(filter).TrySetResult();

        /// <summary>Ends once the load with that filter has started to open the solution.</summary>
        public Task StartedAsync(ProjectFilter? filter) => Started(filter).Task.WaitAsync(TimeSpan.FromSeconds(60));

        private TaskCompletionSource Hold(ProjectFilter? filter) => Signal(_held, filter);

        private TaskCompletionSource Started(ProjectFilter? filter) => Signal(_started, filter);

        private static TaskCompletionSource Signal(
            ConcurrentDictionary<ProjectFilter, TaskCompletionSource> signals, ProjectFilter? filter) =>
            signals.GetOrAdd(filter ?? Whole, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
    }
}
