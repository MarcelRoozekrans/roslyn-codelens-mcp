using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;

namespace RoslynCodeLens;

public sealed class FileChangeTracker : IDisposable
{
    // A file belongs to several projects when it is linked, or when its project targets several frameworks: each
    // target framework is a project of its own, with the same documents and the same project file.
    private readonly Dictionary<string, List<ProjectId>> _fileToProjects;
    private readonly Dictionary<ProjectId, List<ProjectId>> _reverseDeps;
    private readonly HashSet<ProjectId> _staleProjects = new();
    private readonly HashSet<string> _changedDocumentPaths = new(SolutionLoader.PathComparer);
    private bool _requiresFullReload;

    // False while the solution still loads: nothing tells yet which project a changed file belongs to.
    private bool _mapped;
    private FileSystemWatcher[] _watchers;
    private string? _watchFailure;
    private bool _disposed;
    private readonly string _solutionDir;
    private readonly Action<FileSystemWatcher> _startWatcher;
    private readonly TimeSpan _debounce;
    private readonly Lock _lock = new();
    private Timer? _debounceTimer;
    private readonly HashSet<string> _pendingChanges = new(SolutionLoader.PathComparer);

    private static readonly string[] WatchedExtensions = [".cs", ".csproj", ".props", ".targets", ".dll"];

    /// <summary>Invoked (outside the lock) when a .dll file changes, so callers can invalidate PE caches.</summary>
    public Action<string>? OnDllChanged { get; set; }

    public FileChangeTracker(LoadedSolution loaded, string solutionPath)
        : this(loaded, solutionPath, static watcher => watcher.EnableRaisingEvents = true)
    {
    }

    /// <summary>
    /// Watches a solution that has not been read yet, so a save made while it loads is not missed (#857). Changes wait
    /// until <see cref="UpdateMappings"/> tells which projects there are.
    /// </summary>
    public FileChangeTracker(string solutionPath)
        : this(solutionPath, static watcher => watcher.EnableRaisingEvents = true)
    {
    }

    /// <param name="startWatcher">Starts one configured watcher. Injected by tests, so they can simulate
    /// a host that has no file-watch handle left without using one.</param>
    /// <param name="debounce">How long to collect changes before classifying them, 200 ms by default. Injected by
    /// tests, so that a change stays pending until a query asks for it.</param>
    internal FileChangeTracker(
        LoadedSolution loaded, string solutionPath, Action<FileSystemWatcher> startWatcher, TimeSpan? debounce = null)
        : this(solutionPath, startWatcher, debounce)
    {
        UpdateMappings(loaded);
    }

    /// <inheritdoc cref="FileChangeTracker(string)"/>
    internal FileChangeTracker(string solutionPath, Action<FileSystemWatcher> startWatcher, TimeSpan? debounce = null)
    {
        _debounce = debounce ?? TimeSpan.FromMilliseconds(200);
        _fileToProjects = new Dictionary<string, List<ProjectId>>(SolutionLoader.PathComparer);
        _reverseDeps = new Dictionary<ProjectId, List<ProjectId>>();

        _solutionDir = Path.GetDirectoryName(Path.GetFullPath(solutionPath))!;
        _startWatcher = startWatcher;
        _watchers = StartWatchers(out _watchFailure);
    }

    /// <summary>
    /// Why the tracker is not watching the solution folder, or <c>null</c> while it is. Without
    /// watching, edits on disk are not picked up until the solution is rebuilt explicitly.
    /// </summary>
    public string? WatchFailure
    {
        get { lock (_lock) return _watchFailure; }
    }

    public bool IsWatching => WatchFailure is null;

    /// <summary>Whether the tracker knows the projects of the solution. Until then it only collects changes.</summary>
    public bool IsMapped
    {
        get { lock (_lock) return _mapped; }
    }

    /// <summary>
    /// Tries again to start the watchers when an earlier start failed, for example after the
    /// inotify limit was raised. Does nothing while the tracker is watching. Returns whether it is
    /// watching afterwards; false once the tracker is disposed.
    /// </summary>
    public bool RetryWatching()
    {
        lock (_lock)
        {
            if (_disposed)
                return false;
            if (_watchFailure is null)
                return true;
        }

        // Started outside the lock: a watcher's events take it.
        var watchers = StartWatchers(out var failure);
        lock (_lock)
        {
            if (!_disposed)
            {
                _watchers = watchers;
                _watchFailure = failure;
                return failure is null;
            }
        }

        // Disposed while the watchers started: Dispose released only the watchers it saw, so release
        // these here, or they would hold their inotify instances for the life of the process.
        foreach (var watcher in watchers)
            watcher.Dispose();
        return false;
    }

    /// <summary>
    /// The message a tool shows when <see cref="WatchFailure"/> is set.
    /// </summary>
    public static string DescribeWatchFailure(string failure) =>
        $"File watching is unavailable ({failure}), so edits on disk are not picked up automatically. " +
        "Call rebuild_solution after changing files; it also retries the watchers.";

    /// <summary>
    /// Starts one watcher per watched extension. Starting one throws <see cref="IOException"/> when the
    /// host has no file-watch handle left, on Linux once the inotify instance limit is reached (#671).
    /// The loaded solution is still usable then, so the tracker releases the watchers it already
    /// started and carries on without watching instead of failing the load.
    /// </summary>
    private FileSystemWatcher[] StartWatchers(out string? failure)
    {
        var watchers = new List<FileSystemWatcher>(WatchedExtensions.Length);
        try
        {
            foreach (var ext in WatchedExtensions)
            {
                var watcher = CreateWatcher(_solutionDir, ext);
                watchers.Add(watcher);
                _startWatcher(watcher);
            }

            failure = null;
            return watchers.ToArray();
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            // ArgumentException: the solution folder no longer exists, so there is nothing to watch.
            foreach (var watcher in watchers)
                watcher.Dispose();

            failure = ex.Message;
            return [];
        }
    }

    private FileSystemWatcher CreateWatcher(string solutionDir, string ext)
    {
        var watcher = new FileSystemWatcher(solutionDir)
        {
            Filter = $"*{ext}",
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime
        };

        watcher.Changed += OnFileChanged;
        watcher.Created += OnFileChanged;
        watcher.Deleted += OnFileChanged;
        watcher.Renamed += (s, e) =>
        {
            OnFileChanged(s, e);
            if (e.OldFullPath != null)
                OnFileChangedPath(e.OldFullPath);
        };

        return watcher;
    }

    /// <summary>
    /// Whether anything waits for a rebuild. A pending full reload counts on its own: while no project is loaded,
    /// there is none to mark stale.
    /// </summary>
    public bool HasStaleProjects
    {
        get { lock (_lock) return _staleProjects.Count > 0 || _requiresFullReload; }
    }

    public IReadOnlySet<ProjectId> GetStaleProjectIds()
    {
        lock (_lock) return new HashSet<ProjectId>(_staleProjects);
    }

    /// <summary>
    /// A consistent snapshot of what has gone stale since the last drain: the transitively-closed
    /// set of stale projects, the source documents whose on-disk text changed (candidates for an
    /// in-place incremental rebuild via <c>Solution.WithDocumentText</c>), and whether any change
    /// is structural — a project file, an unknown/new file, etc. — and therefore needs a full
    /// solution reload rather than an incremental document edit.
    /// </summary>
    public readonly record struct StaleSnapshot(
        IReadOnlySet<ProjectId> StaleProjectIds,
        IReadOnlyList<string> ChangedDocumentPaths,
        bool RequiresFullReload);

    /// <summary>
    /// Atomically snapshots the current stale state <em>and clears it</em>, transferring ownership
    /// to the caller for the duration of a rebuild. Draining (rather than snapshot-then-clear-all
    /// afterwards) is what makes edits that arrive <em>during</em> a rebuild safe: they accumulate
    /// into the now-empty live sets instead of being wiped when the rebuild finishes. A rebuild can
    /// take tens of seconds on a large solution, so that window is real — clearing everything after
    /// the fact silently dropped any save made while it ran. On failure the caller must
    /// <see cref="RestoreStale"/> the returned snapshot so the work is retried, not lost.
    /// </summary>
    public StaleSnapshot DrainStale()
    {
        lock (_lock)
        {
            var snapshot = new StaleSnapshot(
                new HashSet<ProjectId>(_staleProjects),
                _changedDocumentPaths.ToList(),
                _requiresFullReload);
            _staleProjects.Clear();
            _changedDocumentPaths.Clear();
            _requiresFullReload = false;
            return snapshot;
        }
    }

    /// <summary>
    /// Merges a previously <see cref="DrainStale"/>d snapshot back into the live state (union with
    /// anything that arrived since), so a rebuild that failed re-arms and retries instead of
    /// silently dropping the changes it was meant to process.
    /// </summary>
    public void RestoreStale(StaleSnapshot snapshot)
    {
        lock (_lock)
        {
            _staleProjects.UnionWith(snapshot.StaleProjectIds);
            foreach (var path in snapshot.ChangedDocumentPaths)
                _changedDocumentPaths.Add(path);
            _requiresFullReload |= snapshot.RequiresFullReload;
        }
    }

    public void MarkProjectStale(ProjectId projectId)
    {
        lock (_lock)
        {
            MarkStaleTransitive(projectId);
        }
    }

    public IReadOnlyList<ProjectId> FindProjectsForFile(string filePath)
    {
        lock (_lock)
        {
            return _fileToProjects.TryGetValue(filePath, out var ids) ? ids.ToArray() : [];
        }
    }

    public void ClearStale()
    {
        lock (_lock)
        {
            _staleProjects.Clear();
            _changedDocumentPaths.Clear();
            _requiresFullReload = false;
        }
    }

    /// <summary>
    /// Synchronously classifies a single changed path, bypassing the file watcher and its
    /// debounce timer. Test-only seam so the rebuild path can be exercised deterministically.
    /// </summary>
    internal void NotifyChangedPathForTest(string fullPath)
    {
        lock (_lock)
        {
            ClassifyChange(fullPath);
        }
    }

    /// <summary>
    /// Re-resolves the stale state against the current mappings, after <see cref="UpdateMappings"/>
    /// installed a solution with new project ids. A full reload opens the solution again, so a change
    /// recorded while it ran names a project of the superseded solution. Each changed document is
    /// classified again, and a structural change still forces a full reload of the new solution.
    /// </summary>
    public void RemapStale()
    {
        lock (_lock)
        {
            var changedPaths = _changedDocumentPaths.ToList();
            var requiresFullReload = _requiresFullReload;
            _staleProjects.Clear();
            _changedDocumentPaths.Clear();
            _requiresFullReload = false;

            foreach (var path in changedPaths)
                ClassifyChange(path);

            if (requiresFullReload)
            {
                _requiresFullReload = true;
                MarkAllStale();
            }
        }
    }

    /// <summary>
    /// Marks every project stale and requires a full reload, for when files may have changed without
    /// the tracker seeing it, such as while it was not watching.
    /// </summary>
    public void RequireFullReload()
    {
        lock (_lock)
        {
            _requiresFullReload = true;
            MarkAllStale();
        }
    }

    public void UpdateMappings(LoadedSolution loaded)
    {
        lock (_lock)
        {
            _fileToProjects.Clear();
            _reverseDeps.Clear();
            PopulateMappings(loaded);
            _mapped = true;
        }
    }

    private void PopulateMappings(LoadedSolution loaded)
    {
        foreach (var project in loaded.Solution.Projects)
        {
            foreach (var doc in project.Documents)
            {
                if (doc.FilePath != null)
                    AddFile(doc.FilePath, project.Id);
            }
            if (project.FilePath != null)
                AddFile(project.FilePath, project.Id);
        }

        foreach (var project in loaded.Solution.Projects)
        {
            foreach (var projRef in project.ProjectReferences)
            {
                if (!_reverseDeps.TryGetValue(projRef.ProjectId, out var dependents))
                {
                    dependents = new List<ProjectId>();
                    _reverseDeps[projRef.ProjectId] = dependents;
                }
                dependents.Add(project.Id);
            }
        }
    }

    private void AddFile(string filePath, ProjectId projectId)
    {
        if (!_fileToProjects.TryGetValue(filePath, out var projectIds))
        {
            projectIds = new List<ProjectId>(1);
            _fileToProjects[filePath] = projectIds;
        }
        projectIds.Add(projectId);
    }

    /// <summary>
    /// Classifies one changed path and records its effect. Must be called under <see cref="_lock"/>.
    /// A change to a known <c>.cs</c> document is incremental (its text can be re-applied in
    /// place). A change to a project file, or to any file we don't recognise as a document
    /// (a new source file, a <c>.props</c>/<c>.targets</c>, an MSBuild import), is structural
    /// and forces a full reload so MSBuild re-evaluates. <c>.dll</c> changes are handled
    /// separately via the PE-cache notification and are ignored here.
    /// </summary>
    private void ClassifyChange(string filePath)
    {
        if (filePath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            return;

        if (_fileToProjects.TryGetValue(filePath, out var projectIds))
        {
            foreach (var projectId in projectIds)
                MarkStaleTransitive(projectId);
            if (filePath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                _changedDocumentPaths.Add(filePath);
            else
                _requiresFullReload = true; // project file edit — needs MSBuild re-evaluation
        }
        else
        {
            // Unknown file (new source file, props/targets, unmapped import) — mark all
            // projects stale and force a full reload.
            _requiresFullReload = true;
            MarkAllStale();
        }
    }

    private void MarkAllStale()
    {
        foreach (var projectIds in _fileToProjects.Values)
            _staleProjects.UnionWith(projectIds);
    }

    private void MarkStaleTransitive(ProjectId projectId)
    {
        if (!_staleProjects.Add(projectId))
            return;

        if (_reverseDeps.TryGetValue(projectId, out var dependents))
        {
            foreach (ref readonly var dep in CollectionsMarshal.AsSpan(dependents))
                MarkStaleTransitive(dep);
        }
    }

    private void OnFileChanged(object sender, FileSystemEventArgs e)
    {
        OnFileChangedPath(e.FullPath);
    }

    /// <summary>What a watcher event does. Internal so a test can raise one without a file watcher.</summary>
    internal void OnFileChangedPath(string fullPath)
    {
        if (fullPath.Contains("/obj/") || fullPath.Contains("\\obj\\")
            || fullPath.Contains("/bin/") || fullPath.Contains("\\bin\\"))
            return;

        lock (_lock)
        {
            if (_disposed)
                return; // a late event must not start a timer that nothing disposes
            _pendingChanges.Add(fullPath);
            _debounceTimer?.Dispose();
            _debounceTimer = new Timer(ProcessPendingChanges, null, _debounce, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>
    /// Classifies the changes that still wait for the debounce timer. A query calls this before it looks for stale
    /// projects, so a save made just before it counts (#788). An event the operating system has not delivered yet
    /// is still missed. Does nothing while the solution loads: the changes keep waiting.
    /// </summary>
    public void ClassifyPendingChanges() => ProcessPendingChanges(null);

    private void ProcessPendingChanges(object? state)
    {
        HashSet<string> changes;
        lock (_lock)
        {
            if (_disposed || !_mapped)
                return;
            changes = new HashSet<string>(_pendingChanges, SolutionLoader.PathComparer);
            _pendingChanges.Clear();

            foreach (var filePath in changes)
                ClassifyChange(filePath);
        }

        // Notify DLL changes outside the lock
        var onDll = OnDllChanged;
        if (onDll != null)
        {
            foreach (var filePath in changes)
            {
                if (filePath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    onDll(filePath);
            }
        }
    }

    public void Dispose()
    {
        FileSystemWatcher[] watchers;
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            watchers = _watchers;
            _watchers = [];
            _debounceTimer?.Dispose();
        }
        foreach (var watcher in watchers)
            watcher.Dispose();
    }
}
