using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using RoslynCodeLens;

namespace RoslynCodeLens.Tests;

/// <summary>
/// A host can run out of file-watch handles: on Linux, starting a <see cref="FileSystemWatcher"/>
/// throws <see cref="IOException"/> once the inotify instance limit is reached. The solution itself
/// loaded fine, so the tracker carries on without watching and says why, instead of failing the
/// warm-up and with it every tool call (#671). The watcher start is injected, so these tests use no
/// inotify instances.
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
}
