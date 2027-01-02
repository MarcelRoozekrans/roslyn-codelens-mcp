using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using RoslynCodeLens.Metadata;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;

namespace RoslynCodeLens;

public sealed class MultiSolutionManager : IDisposable
{
    // Keyed by path as the file system compares paths: App.sln and app.sln are two solutions on Linux.
    private readonly ConcurrentDictionary<string, SolutionManager> _managers;
    private string? _activeKey;
    private readonly Lock _lock = new();

    // The line of each path that is loaded or has a load under way. Made when first needed. Guarded by _lock.
    private readonly Dictionary<string, Line> _lines = new(SolutionLoader.PathComparer);

    /// <summary>
    /// The calls for one path. Loads and rebuilds run one after another in the order they were called; a call that only
    /// activates does not wait, but belongs to the line too. Unloading the solution closes its line: the calls in it fail,
    /// and a later load starts a line of its own without waiting for them. Whatever changes the registry for a call checks
    /// under the same lock that its line is open.
    /// </summary>
    private sealed class Line
    {
        /// <summary>Ends when the last call in the line does.</summary>
        public Task Last { get; set; } = Task.CompletedTask;

        public bool IsClosed { get; set; }
    }

    // Guarded by _lock.
    private bool _disposed;

    // Runs after an unload, once the unloaded manager is out of reach. Replaceable so a test can observe it
    // without forcing a collection.
    internal Action MemoryReleaser { get; set; } = MemoryRelease.CollectAndDecommit;

    // Asked for a release after load_solution replaced a loaded solution. Replaceable for the same reason.
    internal IdleMemoryRelease IdleRelease { get; set; } = IdleMemoryRelease.Shared;

    // Opens a solution for load_solution. Replaceable so a test can hold a load.
    internal Func<string, ProjectFilter?, Task<SolutionManager>> OpenSolution { get; set; } = SolutionManager.CreateAsync;

    private MultiSolutionManager(ConcurrentDictionary<string, SolutionManager> managers, string? activeKey)
    {
        _managers = managers;
        _activeKey = activeKey;
    }

    public static async Task<MultiSolutionManager> CreateAsync(IReadOnlyList<string> solutionPaths)
    {
        if (solutionPaths.Count == 0)
            return CreateEmpty();

        var managers = new ConcurrentDictionary<string, SolutionManager>(SolutionLoader.PathComparer);
        string? firstSuccessfulKey = null;
        foreach (var path in solutionPaths)
        {
            var normalised = Path.GetFullPath(path);
            if (managers.ContainsKey(normalised))
                continue;

            SolutionManager manager;
            try
            {
                manager = await SolutionManager.CreateAsync(normalised).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await Console.Error.WriteLineAsync(
                    $"[roslyn-codelens] Skipping solution '{Path.GetFileName(normalised)}': {ex.Message}").ConfigureAwait(false);
                continue;
            }

            managers[normalised] = manager;
            if (firstSuccessfulKey == null && !manager.HasLoadFailure)
                firstSuccessfulKey = normalised;
        }

        var activeKey = firstSuccessfulKey ?? (managers.IsEmpty ? null : Path.GetFullPath(solutionPaths[0]));
        return new MultiSolutionManager(managers, activeKey);
    }

    /// <summary>Builds a manager over already-created solutions, for tests that need no file watcher.</summary>
    internal static MultiSolutionManager CreateForTesting(
        IReadOnlyDictionary<string, SolutionManager> managers, string? activeKey) =>
        new(new ConcurrentDictionary<string, SolutionManager>(managers, SolutionLoader.PathComparer), activeKey);

    public static MultiSolutionManager CreateEmpty() =>
        new(new ConcurrentDictionary<string, SolutionManager>(SolutionLoader.PathComparer), null);

    private KeyValuePair<string, SolutionManager> ActiveEntry
    {
        get
        {
            string? key;
            lock (_lock) { key = _activeKey; }
            if (key == null || !_managers.TryGetValue(key, out var m))
                throw new McpToolException(
                    ToolErrorCode.InvalidArgument,
                    key == null
                        ? "No solution loaded. Pass a .sln/.slnx path as argument."
                        : $"Active solution key '{key}' not found in loaded solutions.",
                    new { activeKey = key });
            return new(key, m);
        }
    }

    /// <summary>
    /// The solution a single tool call runs against. <paramref name="solution"/> is matched like
    /// <see cref="SetActiveSolution"/>; null, empty or whitespace means the active solution, read once.
    /// A tool resolves once and uses the result for the whole call, so a concurrent
    /// <c>set_active_solution</c> or <c>load_solution</c> from another caller cannot switch it mid-call.
    /// A named solution never falls back to the active one.
    /// </summary>
    public SolutionManager Resolve(string? solution) => ResolveEntry(solution).Value;

    private KeyValuePair<string, SolutionManager> ResolveEntry(string? solution)
    {
        if (string.IsNullOrWhiteSpace(solution))
            return ActiveEntry;

        // Match over one snapshot so the key and its manager come from the same moment.
        var snapshot = _managers.ToArray().ToDictionary(kv => kv.Key, kv => kv.Value, SolutionLoader.PathComparer);
        var key = SolutionMatcher.Match(snapshot.Keys, solution);
        return new(key, snapshot[key]);
    }


    public IReadOnlyList<SolutionInfo> ListSolutions()
    {
        string? activeKey;
        lock (_lock) { activeKey = _activeKey; }

        return _managers
            .Select(kvp =>
            {
                var m = kvp.Value;
                int projectCount = 0;
                string status;
                IReadOnlyList<SkippedProjectInfo> skipped = Array.Empty<SkippedProjectInfo>();
                IReadOnlyList<string>? loadDiagnostics = null;
                if (m.HasLoadFailure)
                {
                    status = "error";
                }
                else
                {
                    try
                    {
                        var loaded = m.GetLoadedSolution();
                        projectCount = loaded.Compilations.Count;
                        status = loaded.IsEmpty ? "empty" : "ready";
                        skipped = loaded.SkippedProjects
                            .Select(s => new SkippedProjectInfo(s.Name, s.Path, s.Kind, s.Reason))
                            .ToList();
                        if (loaded.Degraded)
                            loadDiagnostics = loaded.LoadDiagnostics;
                    }
                    catch (InvalidOperationException ex) when (ex.Message.Contains("warmup failed", StringComparison.OrdinalIgnoreCase))
                    {
                        status = "error";
                        if (m.ReloadFailure is { } failure)
                            loadDiagnostics = [failure];
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"[roslyn-codelens] Error reading solution status ({kvp.Key}): {ex}");
                        status = "unknown";
                    }
                }
                return new SolutionInfo(kvp.Key, SolutionLoader.PathComparer.Equals(kvp.Key, activeKey), projectCount, status, skipped,
                    DescribeWatchFailure(m), loadDiagnostics);
            })
            .ToList();
    }

    /// <summary>The warning to show when a solution's files are not all being watched, or <c>null</c> while they are.</summary>
    internal static string? DescribeWatchFailure(SolutionManager manager) =>
        manager.FileWatchFailure is { } failure ? FileChangeTracker.DescribeWatchFailure(failure) : null;

    public string SetActiveSolution(string name)
    {
        // Under one lock, so no unload can come between finding the solution and making it active.
        lock (_lock)
        {
            var key = SolutionMatcher.Match(_managers.Keys.ToList(), name);
            _activeKey = key;
            return key;
        }
    }

    /// <summary>
    /// Loads a solution at runtime. Returns what this call loaded or activated, which a later call can replace. The active
    /// solution changes to it, unless <paramref name="activate"/> is false and there is an active one, so a caller that
    /// passes <c>solution</c> per call does not switch it for everyone else.
    /// <para>
    /// For a path that is already loaded, a call without a filter only activates it, and so does
    /// <paramref name="wholeSolution"/> when it is loaded whole. A filter with seeds, or
    /// <paramref name="wholeSolution"/> on a filtered load, replaces it (no coexisting filtered views). The loaded
    /// solution answers until the replacement is ready and stays when that fails; both are in memory meanwhile (#796).
    /// </para>
    /// <para>
    /// Takes its place in line before it returns, so of two loads of one path the later call stays loaded. Only a call
    /// without a filter and without <paramref name="wholeSolution"/> does not wait when the path is loaded. With
    /// <paramref name="wholeSolution"/> it does, also when the whole solution is loaded now: a filtered load called
    /// earlier could still replace that. A load that was called before the solution was unloaded fails.
    /// </para>
    /// </summary>
    public Task<LoadResult> LoadSolutionAsync(
        string solutionPath, ProjectFilter? filter = null, bool activate = true, bool wholeSolution = false)
    {
        var path = Path.GetFullPath(solutionPath);
        if (filter is { HasSeeds: false })
            filter = null;
        if (wholeSolution && filter is not null)
            throw new ArgumentException("The whole solution has no filter.", nameof(filter));

        if (filter is null && !wholeSolution)
        {
            lock (_lock)
            {
                if (_managers.ContainsKey(path))
                {
                    var line = LineOf(path);
                    var loaded = TryActivate(path, wholeSolution: false, activate, line)!;

                    // Not on this thread: reading it can wait for its compilation.
                    return Task.Run(() => WhileOpenAsync(path, line, () => Task.FromResult(Describe(path, loaded))));
                }
            }
        }

        return InLineAsync(path, line => LoadInTurnAsync(path, filter, activate, wholeSolution, line));
    }

    /// <summary>
    /// Reloads a solution, matched as <see cref="Resolve"/> does when this is called, not when its turn comes: a later
    /// set_active_solution from another caller must not redirect it. It waits for the loads of that solution called
    /// before it, so it reloads what those put in place and not a solution about to be replaced.
    /// </summary>
    public Task<(int ProjectCount, TimeSpan Elapsed)> RebuildAsync(string? solution)
    {
        // Under one lock, so no unload and new load can come between finding the solution and joining its line.
        lock (_lock)
        {
            var path = ResolveEntry(solution).Key;
            return InLineAsync(path, async line =>
            {
                SolutionManager manager;
                lock (_lock)
                {
                    ThrowIfClosed(path, line);
                    manager = _managers[path]; // only an unload removes it, and that closes the line
                }
                manager.EnsureReloadable();
                return await manager.ForceReloadAsync().ConfigureAwait(false);
            });
        }
    }

    /// <summary>
    /// Runs <paramref name="work"/> once everything called before it for this path has ended, and fails when the solution
    /// was unloaded before it was done. Never runs it on the caller's thread, so a background task can take its place in
    /// line before it starts.
    /// </summary>
    private async Task<T> InLineAsync<T>(string path, Func<Line, Task<T>> work)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task previous;
        Line line;
        lock (_lock)
        {
            line = LineOf(path);
            previous = line.Last;
            line.Last = done.Task;
        }

        try
        {
            await previous.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            return await WhileOpenAsync(path, line, () => work(line)).ConfigureAwait(false);
        }
        finally
        {
            lock (_lock)
            {
                // The line of a loaded solution stays, so an unload can close it for a call that only activates.
                if (line.Last == done.Task && !_managers.ContainsKey(path) && _lines.GetValueOrDefault(path) == line)
                    _lines.Remove(path);
            }
            done.SetResult();
        }
    }

    /// <summary>Runs <paramref name="work"/> and fails when the line was closed before it was done.</summary>
    private async Task<T> WhileOpenAsync<T>(string path, Line line, Func<Task<T>> work)
    {
        try
        {
            ThrowIfClosed(path, line);
            return await work().ConfigureAwait(false);
        }
        finally
        {
            // Also when the work failed: the unload disposed the solution it was using, so its own error would mislead.
            ThrowIfClosed(path, line);
        }
    }

    /// <summary>The open line of a path. Called under <see cref="_lock"/>.</summary>
    private Line LineOf(string path)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_lines.TryGetValue(path, out var line))
            _lines[path] = line = new Line();
        return line;
    }

    private async Task<LoadResult> LoadInTurnAsync(
        string path, ProjectFilter? filter, bool activate, bool wholeSolution, Line line)
    {
        // A solution named at startup is registered before it has compiled, and only then is it known to be usable.
        if (wholeSolution)
            await WaitForLoadedAsync(path).ConfigureAwait(false);

        if (filter is null && TryActivate(path, wholeSolution, activate, line) is { } activated)
            return Describe(path, activated);

        LoadedSolution? loaded = null;
        var manager = await OpenAsync(path, filter).ConfigureAwait(false);
        try
        {
            // Only an unload can change the answer, and then the installation fails.
            if (_managers.ContainsKey(path))
            {
                await manager.WaitForWarmupAsync().ConfigureAwait(false);
                loaded = manager.GetLoadedSolution(); // throws when the warm-up failed
            }
            InstallAndDisposeReplaced(path, manager, activate, line);
        }
        catch
        {
            manager.Dispose();
            IdleRelease.Request();
            throw;
        }

        // The replaced solution may have held the watch handles that this one needs.
        manager.RetryWatching();

        // A first load is in place as soon as it is open, but its turn ends when it has compiled, so the next in line
        // sees whether that worked. A replacement was read before it was installed. Reading it again could reload it.
        await manager.WaitForWarmupAsync().ConfigureAwait(false);
        return new LoadResult(path, loaded ?? manager.GetLoadedSolution(), DescribeWatchFailure(manager));
    }

    /// <summary>
    /// Ends when the solution loaded at <paramref name="path"/>, if any, has compiled or failed to. A method of its own, so
    /// the caller does not hold on to a solution it may replace.
    /// </summary>
    private Task WaitForLoadedAsync(string path) =>
        _managers.TryGetValue(path, out var loaded) ? loaded.WaitForWarmupAsync() : Task.CompletedTask;

    /// <summary>Reads the solution once: each read retries a reload that keeps failing (#798).</summary>
    private static LoadResult Describe(string path, SolutionManager manager) =>
        new(path, manager.GetLoadedSolution(), DescribeWatchFailure(manager));

    /// <summary>
    /// Activates the solution at <paramref name="path"/> and returns it, or returns null when there is none or, with
    /// <paramref name="wholeSolution"/>, when it is not the whole solution in a usable state.
    /// </summary>
    private SolutionManager? TryActivate(string path, bool wholeSolution, bool activate, Line line)
    {
        lock (_lock)
        {
            ThrowIfClosed(path, line);
            if (!_managers.TryGetValue(path, out var loaded)
                || (wholeSolution && loaded is not { Filter: null, HasLoadFailure: false, HasWarmupFailure: false }))
            {
                return null;
            }

            _activeKey = NextActiveKey(_activeKey, path, activate);
            return loaded;
        }
    }

    private void ThrowIfClosed(string path, Line line)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (line.IsClosed)
                throw Unloaded(path);
        }
    }

    private static McpToolException Unloaded(string path) => new(
        ToolErrorCode.InvalidArgument,
        "The solution was unloaded while this call was waiting or running, so it stays unloaded. Call load_solution " +
        "to load it again.",
        new { solutionPath = path });

    /// <summary>
    /// Puts <paramref name="manager"/> in place and disposes the one it replaces. A method of its own, so that one is no
    /// longer a live local when a collection runs after the load.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void InstallAndDisposeReplaced(string path, SolutionManager manager, bool activate, Line line)
    {
        SolutionManager? replaced;
        lock (_lock)
        {
            ThrowIfClosed(path, line);
            _managers.TryGetValue(path, out replaced);
            _managers[path] = manager;
            _activeKey = NextActiveKey(_activeKey, path, activate);
        }

        if (replaced is null)
            return;

        // Outside the lock, to avoid blocking other callers. The load has succeeded by now, so a failure here must not
        // fail it: the caller would dispose the solution that was just put in place.
        try
        {
            replaced.Dispose();
            IdleRelease.Request();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[roslyn-codelens] Cleaning up the replaced solution failed: {ex}");
        }
    }

    /// <summary>Opens the solution. Throws when that fails.</summary>
    private async Task<SolutionManager> OpenAsync(string path, ProjectFilter? filter)
    {
        // Reports an open failure through HasLoadFailure rather than throwing.
        var manager = await OpenSolution(path, filter).ConfigureAwait(false);
        if (!manager.HasLoadFailure)
            return manager;

        var message = manager.LoadFailureMessage!;
        manager.Dispose();
        IdleRelease.Request();
        throw new McpToolException(
            ToolErrorCode.InvalidArgument,
            message,
            new { solutionPath = path, reason = message });
    }

    /// <summary>
    /// The active key after loading <paramref name="loaded"/>. Without activation the current key stays,
    /// except when nothing is active: no caller can depend on an empty key, and the server would
    /// otherwise have a loaded solution but answer "No solution loaded" to every call without one.
    /// </summary>
    internal static string? NextActiveKey(string? current, string loaded, bool activate) =>
        activate || current is null ? loaded : current;

    /// <summary>
    /// Unload a solution by partial name match, freeing its memory.
    /// If the unloaded solution is currently active, another loaded solution (if any)
    /// will become active; otherwise there will be no active solution.
    /// The memory is handed back to the operating system afterwards (#595).
    /// </summary>
    public string UnloadSolution(string name)
    {
        var key = UnloadAndDispose(name);

        // A separate method, so the disposed manager is no longer a live local when the collection runs.
        MemoryReleaser();
        return key;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private string UnloadAndDispose(string name)
    {
        SolutionManager? managerToDispose = null;
        string key;

        lock (_lock)
        {
            var keysSnapshot = _managers.Keys.ToList();

            key = SolutionMatcher.Match(keysSnapshot, name);

            if (SolutionLoader.PathComparer.Equals(_activeKey, key))
            {
                var remaining = keysSnapshot
                    .Where(k => !SolutionLoader.PathComparer.Equals(k, key))
                    .ToList();
                _activeKey = remaining.Count > 0 ? remaining[0] : null;
            }

            if (_managers.TryRemove(key, out var manager))
            {
                managerToDispose = manager;
                if (_lines.Remove(key, out var line))
                    line.IsClosed = true;
            }
        }

        managerToDispose?.Dispose();
        return key;
    }

    public void Dispose()
    {
        // From here on every call fails, so a load that is still running disposes what it opened.
        lock (_lock)
            _disposed = true;

        foreach (var m in _managers.Values)
            m.Dispose();
    }
}
