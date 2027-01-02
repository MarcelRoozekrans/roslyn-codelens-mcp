using RoslynCodeLens;
using RoslynCodeLens.BackgroundTasks;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests;

/// <summary>
/// How a loaded solution behaves when its file watchers could not start (#671): load_solution reports
/// it and rebuild_solution starts the watchers again. Each test replaces the warm-up tracker with one
/// whose watcher start is injected, so no test depends on the host's inotify limit.
/// </summary>
public class SolutionManagerWatchRecoveryTests
{
    private static readonly string FixtureDir = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "Fixtures", "TestSolutionAlt"));

    [Fact]
    public async Task LoadSolution_WhenWatchingIsUnavailable_WarnsInTheResult()
    {
        var slnx = Path.Combine(FixtureDir, "TestSolutionAlt.slnx");
        using var manager = MultiSolutionManager.CreateEmpty();
        using var store = new BackgroundTaskStore();
        await manager.LoadSolutionAsync(slnx);
        var solution = manager.Resolve(slnx);
        solution.AttachTrackerForTest(new FileChangeTracker(solution.GetLoadedSolution(), slnx,
            _ => throw new IOException("no inotify instance left")));

        // Already loaded with no filter: load_solution activates it and reports its state.
        var result = (string)await LoadSolutionTool.Execute(manager, store, slnx);

        Assert.Contains("no inotify instance left", result, StringComparison.Ordinal);
        Assert.Contains("rebuild_solution", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RebuildSolution_StartsTheWatchersAgain()
    {
        var slnx = Path.Combine(FixtureDir, "TestSolutionAlt.slnx");
        using var manager = MultiSolutionManager.CreateEmpty();
        await manager.LoadSolutionAsync(slnx);
        var solution = manager.Resolve(slnx);
        var limitReached = true;
        solution.AttachTrackerForTest(new FileChangeTracker(solution.GetLoadedSolution(), slnx, _ =>
        {
            if (limitReached)
                throw new IOException("no inotify instance left");
        }));
        Assert.NotNull(solution.FileWatchFailure);

        limitReached = false;
        await solution.ForceReloadAsync();

        Assert.Null(solution.FileWatchFailure);
    }

    [Fact]
    public async Task RebuildSolution_AfterTheWatchLimitWasReached_StartsTheWatchersAgain()
    {
        var slnx = Path.Combine(FixtureDir, "TestSolutionAlt.slnx");
        using var manager = MultiSolutionManager.CreateEmpty();
        await manager.LoadSolutionAsync(slnx);
        var solution = manager.Resolve(slnx);
        var watchers = new List<FileSystemWatcher>();
        solution.AttachTrackerForTest(new FileChangeTracker(solution.GetLoadedSolution(), slnx, watchers.Add));
        WatcherErrors.Raise(watchers[0], WatcherErrors.WatchLimit());
        Assert.NotNull(solution.FileWatchFailure);

        await solution.ForceReloadAsync();

        Assert.Null(solution.FileWatchFailure);
        Assert.Equal(10, watchers.Count);
    }

    [Fact]
    public async Task WatchLimitReachedDuringARebuild_IsReportedAfterIt()
    {
        var slnx = Path.Combine(FixtureDir, "TestSolutionAlt.slnx");
        using var manager = MultiSolutionManager.CreateEmpty();
        await manager.LoadSolutionAsync(slnx);
        var solution = manager.Resolve(slnx);
        var watchers = new List<FileSystemWatcher>();
        solution.AttachTrackerForTest(new FileChangeTracker(solution.GetLoadedSolution(), slnx, watchers.Add));
        solution.WorkspaceReopenedForTest = _ => WatcherErrors.Raise(watchers[0], WatcherErrors.WatchLimit());

        await solution.ForceReloadAsync();

        Assert.Contains("inotify watches", solution.FileWatchFailure, StringComparison.Ordinal);
    }

    // The rebuild may have read a file before the change that was lost, so it does not cover it.
    [Fact]
    public async Task ChangesLostDuringARebuild_TheNextQueryReloadsOnce()
    {
        var slnx = Path.Combine(FixtureDir, "TestSolutionAlt.slnx");
        using var manager = MultiSolutionManager.CreateEmpty();
        await manager.LoadSolutionAsync(slnx);
        var solution = manager.Resolve(slnx);
        var watchers = new List<FileSystemWatcher>();
        solution.AttachTrackerForTest(new FileChangeTracker(solution.GetLoadedSolution(), slnx, watchers.Add));
        var reloads = 0;
        solution.WorkspaceReopenedForTest = _ =>
        {
            if (++reloads == 1)
                WatcherErrors.Raise(watchers[0], WatcherErrors.Overflow());
        };

        await solution.ForceReloadAsync();
        solution.GetLoadedSolution();
        solution.GetLoadedSolution();

        Assert.Equal(2, reloads);
        Assert.Null(solution.FileWatchFailure);
    }

    // The reload reads the file, so the change must not cause a second reload on the next query (#788).
    [Fact]
    public async Task RebuildSolution_CoversAChangeTheTrackerHasNotClassifiedYet()
    {
        var slnx = Path.Combine(FixtureDir, "TestSolutionAlt.slnx");
        using var manager = MultiSolutionManager.CreateEmpty();
        await manager.LoadSolutionAsync(slnx);
        var solution = manager.Resolve(slnx);
        using var tracker = new FileChangeTracker(
            solution.GetLoadedSolution(), slnx, _ => { }, debounce: TimeSpan.FromHours(1));
        solution.AttachTrackerForTest(tracker);
        tracker.OnFileChangedPath(Path.Combine(FixtureDir, "Directory.Build.props"));

        var reloads = 0;
        solution.WorkspaceReopenedForTest = _ => reloads++;

        await solution.ForceReloadAsync();
        solution.GetLoadedSolution();

        Assert.Equal(1, reloads);
    }
}
