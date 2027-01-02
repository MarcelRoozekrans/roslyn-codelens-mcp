using System.Collections.Concurrent;
using System.ComponentModel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using RoslynCodeLens;

namespace RoslynCodeLens.Tests;

/// <summary>
/// A host can run out of file-watch handles: on Linux, starting a <see cref="FileSystemWatcher"/>
/// throws <see cref="IOException"/> once the inotify instance limit is reached, and raises its Error
/// event once the watch limit is (#904). The solution itself loaded fine, so the tracker carries on
/// without watching and says why, instead of failing the warm-up and with it every tool call (#671).
/// The watcher start is injected, so these tests use no inotify instances.
/// </summary>
public class FileChangeTrackerWatchFailureTests
{
    private static readonly string SolutionPath = Path.Combine(Path.GetTempPath(), "WatchFailure.slnx");

    [Fact]
    public void WatcherStartFails_TrackerKeepsWorkingWithoutWatching()
    {
        var created = new List<FileSystemWatcher>();
        var disposed = new List<FileSystemWatcher>();
        void Start(FileSystemWatcher watcher)
        {
            created.Add(watcher);
            watcher.Disposed += (_, _) => disposed.Add(watcher);
            if (created.Count == 3)
                throw new IOException("The configured user limit (128) on the number of inotify instances has been reached.");
        }

        using var tracker = new FileChangeTracker(LoadedSolution.Empty, SolutionPath, Start);

        Assert.False(tracker.IsWatching);
        Assert.Contains("inotify", tracker.WatchFailure, StringComparison.Ordinal);
        // Every watcher created before the failure, and the one that failed, is released.
        Assert.Equal(3, created.Count);
        Assert.Equal(created, disposed);
    }

    [Fact]
    public void SolutionFolderRemoved_RetryRecordsTheFailureInsteadOfThrowing()
    {
        var dir = Directory.CreateTempSubdirectory("codelens-671-");
        var limitReached = true;
        using var tracker = new FileChangeTracker(LoadedSolution.Empty, Path.Combine(dir.FullName, "Gone.slnx"), _ =>
        {
            if (limitReached)
                throw new IOException("no inotify instance left");
        });
        dir.Delete(recursive: true);
        limitReached = false;

        Assert.False(tracker.RetryWatching());
        Assert.False(tracker.IsWatching);
        Assert.NotNull(tracker.WatchFailure);
    }

    [Fact]
    public void WatcherStartFails_TrackerStillClassifiesChanges()
    {
        using var tracker = new FileChangeTracker(LoadedSolution.Empty, SolutionPath,
            _ => throw new IOException("no inotify instance left"));

        tracker.NotifyChangedPathForTest(Path.Combine(Path.GetTempPath(), "New.cs"));

        Assert.True(tracker.DrainStale().RequiresFullReload);
    }

    [Fact]
    public void RetryWatching_AfterTheLimitIsRaised_StartsWatching()
    {
        var limitReached = true;
        var started = 0;
        void Start(FileSystemWatcher _)
        {
            if (limitReached)
                throw new IOException("no inotify instance left");
            started++;
        }

        using var tracker = new FileChangeTracker(LoadedSolution.Empty, SolutionPath, Start);
        Assert.False(tracker.RetryWatching());
        Assert.False(tracker.IsWatching);

        limitReached = false;

        Assert.True(tracker.RetryWatching());
        Assert.True(tracker.IsWatching);
        Assert.Null(tracker.WatchFailure);
        Assert.Equal(5, started);
    }

    [Fact]
    public void RetryWatching_WhileWatching_StartsNothingNew()
    {
        var started = 0;
        using var tracker = new FileChangeTracker(LoadedSolution.Empty, SolutionPath, _ => started++);

        Assert.True(tracker.RetryWatching());
        Assert.Equal(5, started);
    }

    [Fact]
    public void RetryWatching_DisposedWhileStarting_ReleasesTheNewWatchers()
    {
        var limitReached = true;
        FileChangeTracker? tracker = null;
        var started = new List<FileSystemWatcher>();
        var disposed = new List<FileSystemWatcher>();
        void Start(FileSystemWatcher watcher)
        {
            if (limitReached)
                throw new IOException("no inotify instance left");
            started.Add(watcher);
            watcher.Disposed += (_, _) => disposed.Add(watcher);
            // The solution is unloaded while the retry is still starting watchers.
            if (started.Count == 2)
                tracker!.Dispose();
        }

        tracker = new FileChangeTracker(LoadedSolution.Empty, SolutionPath, Start);
        limitReached = false;

        Assert.False(tracker.RetryWatching());
        Assert.Equal(5, started.Count);
        Assert.Equal(started, disposed);
    }

    [Fact]
    public void RetryWatching_AfterDispose_StartsNothing()
    {
        var limitReached = true;
        var started = 0;
        var tracker = new FileChangeTracker(LoadedSolution.Empty, SolutionPath, _ =>
        {
            if (limitReached)
                throw new IOException("no inotify instance left");
            started++;
        });
        tracker.Dispose();
        limitReached = false;

        Assert.False(tracker.RetryWatching());
        Assert.Equal(0, started);
    }

    [Fact]
    public void RemapStale_ResolvesAChangeMadeDuringAReloadAgainstTheNewSolution()
    {
        var docPath = Path.Combine(Path.GetTempPath(), "Remap", "Greeter.cs");
        var before = SolutionWithDocument(docPath, out var oldProject);
        var after = SolutionWithDocument(docPath, out var newProject);
        using var tracker = new FileChangeTracker(before, SolutionPath, _ => { });

        // Saved while the reload ran: recorded against the old solution's project id.
        tracker.NotifyChangedPathForTest(docPath);
        tracker.UpdateMappings(after);
        tracker.RemapStale();

        var snapshot = tracker.DrainStale();
        Assert.Equal(new[] { newProject }, snapshot.StaleProjectIds);
        Assert.DoesNotContain(oldProject, snapshot.StaleProjectIds);
        Assert.Equal(new[] { docPath }, snapshot.ChangedDocumentPaths);
        Assert.False(snapshot.RequiresFullReload);
    }

    [Fact]
    public void RemapStale_KeepsAStructuralChangeAsAFullReload()
    {
        var docPath = Path.Combine(Path.GetTempPath(), "Remap", "Greeter.cs");
        var before = SolutionWithDocument(docPath, out _);
        var after = SolutionWithDocument(docPath, out var newProject);
        using var tracker = new FileChangeTracker(before, SolutionPath, _ => { });

        tracker.NotifyChangedPathForTest(Path.Combine(Path.GetTempPath(), "Remap", "Directory.Build.props"));
        tracker.UpdateMappings(after);
        tracker.RemapStale();

        var snapshot = tracker.DrainStale();
        Assert.True(snapshot.RequiresFullReload);
        Assert.Equal(new[] { newProject }, snapshot.StaleProjectIds);
    }

    [Fact]
    public void RequireFullReload_MarksEveryProjectStaleForAFullReload()
    {
        var docPath = Path.Combine(Path.GetTempPath(), "Remap", "Greeter.cs");
        var loaded = SolutionWithDocument(docPath, out var project);
        using var tracker = new FileChangeTracker(loaded, SolutionPath, _ => { });

        tracker.RequireFullReload();

        var snapshot = tracker.DrainStale();
        Assert.True(snapshot.RequiresFullReload);
        Assert.Equal(new[] { project }, snapshot.StaleProjectIds);
    }

    private static LoadedSolution SolutionWithDocument(string docPath, out ProjectId projectId)
    {
        var workspace = new AdhocWorkspace();
        var project = workspace.AddProject("Remap", LanguageNames.CSharp);
        workspace.AddDocument(DocumentInfo.Create(
            DocumentId.CreateNewId(project.Id), "Greeter.cs",
            loader: TextLoader.From(TextAndVersion.Create(SourceText.From("class Greeter { }"), VersionStamp.Create())),
            filePath: docPath));
        projectId = project.Id;
        return new LoadedSolution
        {
            Solution = workspace.CurrentSolution,
            Compilations = new ConcurrentDictionary<ProjectId, Compilation>(),
        };
    }

    [Fact]
    public void AllWatchersStart_TrackerIsWatching()
    {
        var started = 0;
        using var tracker = new FileChangeTracker(LoadedSolution.Empty, SolutionPath, _ => started++);

        Assert.True(tracker.IsWatching);
        Assert.Null(tracker.WatchFailure);
        Assert.Equal(5, started);
    }

    [Fact]
    public void ListSolutions_ReportsThatFileWatchingIsUnavailable()
    {
        var manager = SolutionManager.CreateFromLoaded(LoadedSolution.Empty);
        manager.AttachTrackerForTest(new FileChangeTracker(LoadedSolution.Empty, SolutionPath,
            _ => throw new IOException("no inotify instance left")));
        using var multi = MultiSolutionManager.CreateForTesting(
            new Dictionary<string, SolutionManager>(StringComparer.Ordinal) { [SolutionPath] = manager },
            SolutionPath);

        var info = Assert.Single(multi.ListSolutions());

        Assert.NotNull(info.FileWatchWarning);
        Assert.Contains("no inotify instance left", info.FileWatchWarning, StringComparison.Ordinal);
        Assert.Contains("rebuild_solution", info.FileWatchWarning, StringComparison.Ordinal);
        Assert.Equal(info.FileWatchWarning, MultiSolutionManager.DescribeWatchFailure(multi.Resolve(SolutionPath)));
    }

    [Fact]
    public void ListSolutions_NoWarningWhileWatching()
    {
        var manager = SolutionManager.CreateFromLoaded(LoadedSolution.Empty);
        manager.AttachTrackerForTest(new FileChangeTracker(LoadedSolution.Empty, SolutionPath, _ => { }));
        using var multi = MultiSolutionManager.CreateForTesting(
            new Dictionary<string, SolutionManager>(StringComparer.Ordinal) { [SolutionPath] = manager },
            SolutionPath);

        Assert.Null(Assert.Single(multi.ListSolutions()).FileWatchWarning);
        Assert.Null(MultiSolutionManager.DescribeWatchFailure(multi.Resolve(SolutionPath)));
    }

    // The inotify *watch* limit does not throw when a watcher starts. The runtime reports it through the Error event.
    [Fact]
    public void WatcherReportsTheWatchLimitAfterItStarted_TrackerSaysItIsNotWatching()
    {
        var watchers = new List<FileSystemWatcher>();
        using var tracker = new FileChangeTracker(LoadedSolution.Empty, SolutionPath, watchers.Add);

        WatcherErrors.Raise(watchers[0], WatcherErrors.WatchLimit());

        Assert.False(tracker.IsWatching);
        Assert.Contains("inotify watches", tracker.WatchFailure, StringComparison.Ordinal);
    }

    // A build that adds a folder at the limit must not end the watching of the folders that have a watch.
    [Fact]
    public void WatchLimitReachedAfterTheStart_EditsInWatchedFoldersStillCount()
    {
        var docPath = Path.Combine(Path.GetTempPath(), "Remap", "Greeter.cs");
        var watchers = new List<FileSystemWatcher>();
        using var tracker = new FileChangeTracker(
            SolutionWithDocument(docPath, out _), SolutionPath, watchers.Add, debounce: TimeSpan.FromHours(1));
        WatcherErrors.Raise(watchers[0], WatcherErrors.WatchLimit());

        WatcherErrors.RaiseChanged(watchers[0], docPath);
        tracker.ClassifyPendingChanges();

        Assert.Equal([docPath], tracker.DrainStale().ChangedDocumentPaths);
    }

    [Fact]
    public void WatcherBufferOverflowsAfterTheWatchLimit_StillForcesAFullReload()
    {
        var watchers = new List<FileSystemWatcher>();
        using var tracker = new FileChangeTracker(LoadedSolution.Empty, SolutionPath, watchers.Add);
        WatcherErrors.Raise(watchers[0], WatcherErrors.WatchLimit());

        WatcherErrors.Raise(watchers[1], WatcherErrors.Overflow());

        Assert.True(tracker.DrainStale().RequiresFullReload);
        Assert.False(tracker.IsWatching);
    }

    [Fact]
    public void Dispose_AfterTheWatchLimitWasReached_ReleasesTheWatchers()
    {
        var watchers = new List<FileSystemWatcher>();
        var disposed = new List<FileSystemWatcher>();
        var tracker = new FileChangeTracker(LoadedSolution.Empty, SolutionPath, Recording(watchers, disposed));
        WatcherErrors.Raise(watchers[0], WatcherErrors.WatchLimit());

        tracker.Dispose();

        Assert.Equal(5, watchers.Count);
        Assert.Equal(watchers, disposed);
    }

    // The runtime raises the event before EnableRaisingEvents returns, once per folder it could not watch.
    [Fact]
    public void WatcherReportsTheWatchLimitWhileItStarts_TrackerSaysItIsNotWatching()
    {
        var watchers = new List<FileSystemWatcher>();
        var disposed = new List<FileSystemWatcher>();
        var disposedDuringTheStart = 0;
        var record = Recording(watchers, disposed);

        using var tracker = new FileChangeTracker(LoadedSolution.Empty, SolutionPath, watcher =>
        {
            record(watcher);
            WatcherErrors.Raise(watcher, WatcherErrors.WatchLimit());
            WatcherErrors.Raise(watcher, WatcherErrors.WatchLimit());
            disposedDuringTheStart += disposed.Count;
        });

        Assert.False(tracker.IsWatching);
        Assert.Contains("inotify watches", tracker.WatchFailure, StringComparison.Ordinal);
        // The other watchers would fail too. The failed one is released after its start: a watcher disposed during it
        // goes on running.
        Assert.Single(watchers);
        Assert.Equal(0, disposedDuringTheStart);
        Assert.Equal(watchers, disposed);
    }

    // .NET 11 raises the event from another thread, so it can come from a watcher that started before this one.
    [Fact]
    public void EarlierWatcherReportsTheWatchLimitWhileAnotherStarts_ReleasesThemAll()
    {
        var watchers = new List<FileSystemWatcher>();
        var disposed = new List<FileSystemWatcher>();
        var record = Recording(watchers, disposed);

        using var tracker = new FileChangeTracker(LoadedSolution.Empty, SolutionPath, watcher =>
        {
            record(watcher);
            if (watchers.Count == 3)
                WatcherErrors.Raise(watchers[0], WatcherErrors.WatchLimit());
        });

        Assert.False(tracker.IsWatching);
        Assert.Equal(3, watchers.Count);
        Assert.Equal(watchers, disposed);
    }

    [Fact]
    public void WatcherReportsSeveralErrors_TheFirstOneIsTheFailure()
    {
        var watchers = new List<FileSystemWatcher>();
        using var tracker = new FileChangeTracker(LoadedSolution.Empty, SolutionPath, watchers.Add);

        WatcherErrors.Raise(watchers[0], WatcherErrors.WatchLimit());
        WatcherErrors.Raise(watchers[0], new DirectoryNotFoundException("a second error"));
        WatcherErrors.Raise(watchers[1], new DirectoryNotFoundException("an error of another watcher"));

        Assert.Contains("inotify watches", tracker.WatchFailure, StringComparison.Ordinal);
    }

    // On Windows a watcher that had to stop reports a Win32Exception, which is no IOException.
    [Fact]
    public void WatcherStopsForAnotherReason_TrackerSaysItIsNotWatching()
    {
        var watchers = new List<FileSystemWatcher>();
        using var tracker = new FileChangeTracker(LoadedSolution.Empty, SolutionPath, watchers.Add);

        WatcherErrors.Raise(watchers[0], new Win32Exception(64, "The specified network name is no longer available."));

        Assert.Contains("network name", tracker.WatchFailure, StringComparison.Ordinal);
    }

    // The runtime cannot watch a folder without read permission. MSBuild's globs skip such a folder too.
    [Fact]
    public void WatcherCannotReadOneFolder_TrackerKeepsWatchingTheOthers()
    {
        var watchers = new List<FileSystemWatcher>();
        var disposed = new List<FileSystemWatcher>();
        var record = Recording(watchers, disposed);
        var denied = new UnauthorizedAccessException("Access to the path '/repo/data' is denied.");

        using var tracker = new FileChangeTracker(LoadedSolution.Empty, SolutionPath, watcher =>
        {
            record(watcher);
            WatcherErrors.Raise(watcher, denied);
        });
        WatcherErrors.Raise(watchers[0], denied);

        Assert.True(tracker.IsWatching);
        Assert.False(tracker.HasStaleProjects);
        Assert.Equal(5, watchers.Count);
        Assert.Empty(disposed);

        // The handler is attached: another error does count.
        WatcherErrors.Raise(watchers[0], WatcherErrors.WatchLimit());
        Assert.False(tracker.IsWatching);
    }

    [Fact]
    public void WatcherBufferOverflows_LostChangesForceAFullReload()
    {
        var loaded = SolutionWithDocument(Path.Combine(Path.GetTempPath(), "Remap", "Greeter.cs"), out var project);
        var watchers = new List<FileSystemWatcher>();
        using var tracker = new FileChangeTracker(loaded, SolutionPath, watchers.Add);

        WatcherErrors.Raise(watchers[0], WatcherErrors.Overflow());

        Assert.True(tracker.HasStaleProjects);
        Assert.True(tracker.IsWatching); // the runtime restarts the watcher
        var snapshot = tracker.DrainStale();
        Assert.True(snapshot.RequiresFullReload);
        Assert.Equal([project], snapshot.StaleProjectIds);
        Assert.False(tracker.HasStaleProjects);
    }

    // Nothing tells yet which projects there are, so the reload has to wait for the first query after the load.
    [Fact]
    public void WatcherBufferOverflowsWhileTheSolutionLoads_TheLoadedSolutionIsReloaded()
    {
        var watchers = new List<FileSystemWatcher>();
        using var tracker = new FileChangeTracker(SolutionPath, watchers.Add);

        WatcherErrors.Raise(watchers[0], WatcherErrors.Overflow());
        tracker.UpdateMappings(LoadedSolution.Empty);
        tracker.ClassifyPendingChanges();

        Assert.True(tracker.DrainStale().RequiresFullReload);
    }

    [Theory]
    [InlineData(typeof(InternalBufferOverflowException), false, false, true)]
    [InlineData(typeof(InternalBufferOverflowException), false, true, true)]
    [InlineData(typeof(InternalBufferOverflowException), true, false, true)]
    [InlineData(typeof(IOException), false, false, false)] // the watch limit, on Linux
    [InlineData(typeof(IOException), true, false, true)]
    [InlineData(typeof(IOException), true, true, false)] // the watcher could not start
    [InlineData(typeof(DirectoryNotFoundException), true, false, false)] // the watched folder is gone
    [InlineData(typeof(Win32Exception), false, false, false)]
    public void LostChanges_AreAnIOExceptionOnMacOS(Type error, bool macOS, bool duringStart, bool lost) =>
        Assert.Equal(lost, FileChangeTracker.ReportsLostChanges(
            (Exception)Activator.CreateInstance(error)!, macOS, duringStart));

    // macOS reports a watcher that could not start before the start returns, with the same type as lost changes.
    [Fact]
    public void WatcherCannotStartOnMacOS_TrackerSaysItIsNotWatchingUntilARetry()
    {
        var canStart = false;
        var watchers = new List<FileSystemWatcher>();
        var disposed = new List<FileSystemWatcher>();
        var record = Recording(watchers, disposed);
        using var tracker = new FileChangeTracker(LoadedSolution.Empty, SolutionPath, watcher =>
        {
            record(watcher);
            if (!canStart)
                WatcherErrors.Raise(watcher, new IOException("Failed to start the EventStream"));
        }, macOS: true);

        Assert.Contains("EventStream", tracker.WatchFailure, StringComparison.Ordinal);
        Assert.False(tracker.HasStaleProjects);
        Assert.Single(watchers);
        Assert.Equal(watchers, disposed);

        canStart = true;

        Assert.True(tracker.RetryWatching());
        Assert.Null(tracker.WatchFailure);
    }

    // Lost changes come from the runtime's own thread, and can do so while another watcher still starts.
    [Fact]
    public void ChangesLostOnMacOSWhileAnotherWatcherStarts_ForceAFullReload()
    {
        var watchers = new List<FileSystemWatcher>();
        using var tracker = new FileChangeTracker(LoadedSolution.Empty, SolutionPath, watcher =>
        {
            watchers.Add(watcher);
            if (watchers.Count != 3)
                return;
            var runLoop = new Thread(() => WatcherErrors.Raise(watchers[0], new IOException("Too many changes at once.")));
            runLoop.Start();
            runLoop.Join();
        }, macOS: true);

        Assert.True(tracker.IsWatching);
        Assert.Equal(5, watchers.Count);
        Assert.True(tracker.DrainStale().RequiresFullReload);
    }

    // Raised on the thread that started the watchers, because the runtime can reuse the id of a thread that ended.
    [Fact]
    public void ChangesLostOnMacOSAfterTheStart_ForceAFullReload()
    {
        var watchers = new List<FileSystemWatcher>();
        using var tracker = new FileChangeTracker(LoadedSolution.Empty, SolutionPath, watchers.Add, macOS: true);

        WatcherErrors.Raise(watchers[0], new IOException("Too many changes at once."));

        Assert.True(tracker.IsWatching);
        Assert.True(tracker.DrainStale().RequiresFullReload);
    }

    [Fact]
    public void RetryWatching_AfterTheWatchLimitIsRaised_StartsWatching()
    {
        var limitReached = false;
        var watchers = new List<FileSystemWatcher>();
        using var tracker = new FileChangeTracker(LoadedSolution.Empty, SolutionPath, watcher =>
        {
            watchers.Add(watcher);
            if (limitReached)
                WatcherErrors.Raise(watcher, WatcherErrors.WatchLimit());
        });
        WatcherErrors.Raise(watchers[4], WatcherErrors.WatchLimit());
        limitReached = true;

        Assert.False(tracker.RetryWatching());
        Assert.Contains("inotify watches", tracker.WatchFailure, StringComparison.Ordinal);

        limitReached = false;
        watchers.Clear();

        Assert.True(tracker.RetryWatching());
        Assert.True(tracker.IsWatching);
        Assert.Equal(5, watchers.Count);
    }

    // The failed watchers hold watches that the new ones need.
    [Fact]
    public void RetryWatching_ReleasesTheFailedWatchersBeforeItStartsNewOnes()
    {
        var watchers = new List<FileSystemWatcher>();
        var disposed = new List<FileSystemWatcher>();
        var releasedBeforeTheRetry = -1;
        var record = Recording(watchers, disposed);
        using var tracker = new FileChangeTracker(LoadedSolution.Empty, SolutionPath, watcher =>
        {
            if (watchers.Count == 5)
                releasedBeforeTheRetry = disposed.Count;
            record(watcher);
        });
        WatcherErrors.Raise(watchers[0], WatcherErrors.WatchLimit());

        Assert.True(tracker.RetryWatching());

        Assert.Equal(5, releasedBeforeTheRetry);
        Assert.Equal(watchers.Take(5), disposed);
    }

    [Fact]
    public void RetryWatching_DisposedWhileStarting_ReleasesEveryWatcherOnce()
    {
        FileChangeTracker? tracker = null;
        var watchers = new List<FileSystemWatcher>();
        var disposed = new List<FileSystemWatcher>();
        var record = Recording(watchers, disposed);
        tracker = new FileChangeTracker(LoadedSolution.Empty, SolutionPath, watcher =>
        {
            record(watcher);
            if (watchers.Count == 7)
                tracker!.Dispose();
        });
        WatcherErrors.Raise(watchers[0], WatcherErrors.WatchLimit());

        Assert.False(tracker.RetryWatching());

        Assert.Equal(10, watchers.Count);
        Assert.Equal(watchers, disposed);
    }

    [Fact]
    public void LateErrorOfAReplacedWatcher_TrackerStaysWatching()
    {
        var delayed = new WatcherErrors.Delayed();
        var watchers = new List<FileSystemWatcher>();
        using var tracker = new FileChangeTracker(LoadedSolution.Empty, SolutionPath, watchers.Add);
        var replaced = watchers[1];
        replaced.SynchronizingObject = delayed;
        WatcherErrors.Raise(replaced, WatcherErrors.WatchLimit());
        Assert.Equal(1, delayed.Count);

        WatcherErrors.Raise(watchers[0], WatcherErrors.WatchLimit());
        Assert.True(tracker.RetryWatching());
        delayed.Deliver();

        Assert.True(tracker.IsWatching);
    }

    [Fact]
    public void LateErrorAfterDispose_ChangesNothing()
    {
        var delayed = new WatcherErrors.Delayed();
        var watchers = new List<FileSystemWatcher>();
        var disposed = new List<FileSystemWatcher>();
        var record = Recording(watchers, disposed);
        var tracker = new FileChangeTracker(LoadedSolution.Empty, SolutionPath, watcher =>
        {
            record(watcher);
            watcher.SynchronizingObject = delayed;
        });
        WatcherErrors.Raise(watchers[0], WatcherErrors.Overflow());
        WatcherErrors.Raise(watchers[0], WatcherErrors.WatchLimit());
        Assert.Equal(2, delayed.Count);

        tracker.Dispose();
        delayed.Deliver();

        Assert.False(tracker.HasStaleProjects);
        Assert.Null(tracker.WatchFailure);
        Assert.Equal(watchers, disposed); // once each
    }

    [Fact]
    public void ListSolutions_ReportsTheWatchLimit()
    {
        var watchers = new List<FileSystemWatcher>();
        var manager = SolutionManager.CreateFromLoaded(LoadedSolution.Empty);
        manager.AttachTrackerForTest(new FileChangeTracker(LoadedSolution.Empty, SolutionPath, watchers.Add));
        using var multi = MultiSolutionManager.CreateForTesting(
            new Dictionary<string, SolutionManager>(StringComparer.Ordinal) { [SolutionPath] = manager },
            SolutionPath);
        Assert.Null(Assert.Single(multi.ListSolutions()).FileWatchWarning);

        WatcherErrors.Raise(watchers[0], WatcherErrors.WatchLimit());

        Assert.Contains("inotify watches", Assert.Single(multi.ListSolutions()).FileWatchWarning, StringComparison.Ordinal);
    }

    private static Action<FileSystemWatcher> Recording(List<FileSystemWatcher> started, List<FileSystemWatcher> disposed) =>
        watcher =>
        {
            started.Add(watcher);
            watcher.Disposed += (_, _) => disposed.Add(watcher);
        };
}
