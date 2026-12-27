using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using RoslynCodeLens.Metadata;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;

namespace RoslynCodeLens;

public sealed class MultiSolutionManager : IDisposable
{
    private readonly ConcurrentDictionary<string, SolutionManager> _managers;
    private string? _activeKey;
    private readonly Lock _lock = new();

    // The order in which load_solution calls were made and finished, by solution path. Guarded by _lock, and only
    // meaningful while the path is in _managers.
    private readonly Dictionary<string, LoadTimes> _loadTimes = new(StringComparer.OrdinalIgnoreCase);
    private long _loadClock;

    // Requested: when the last call that got this solution was made. Registered: when its projects were put in place.
    [StructLayout(LayoutKind.Auto)]
    private readonly record struct LoadTimes(long Requested, long Registered);

    // Runs after an unload, once the unloaded manager is out of reach. Replaceable so a test can observe it
    // without forcing a collection.
    internal Action MemoryReleaser { get; set; } = MemoryRelease.CollectAndDecommit;

    // Asked for a release after load_solution replaced a loaded solution. Replaceable for the same reason.
    internal IdleMemoryRelease IdleRelease { get; set; } = IdleMemoryRelease.Shared;

    // Opens a solution for load_solution. Replaceable so a test can decide in which order concurrent loads finish.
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

        var managers = new ConcurrentDictionary<string, SolutionManager>(StringComparer.OrdinalIgnoreCase);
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
        new(new ConcurrentDictionary<string, SolutionManager>(managers, StringComparer.OrdinalIgnoreCase), activeKey);

    public static MultiSolutionManager CreateEmpty() =>
        new(new ConcurrentDictionary<string, SolutionManager>(StringComparer.OrdinalIgnoreCase), null);

    private SolutionManager Active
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
            return m;
        }
    }

    /// <summary>
    /// The solution a single tool call runs against. <paramref name="solution"/> is matched like
    /// <see cref="SetActiveSolution"/>; null, empty or whitespace means the active solution, read once.
    /// A tool resolves once and uses the result for the whole call, so a concurrent
    /// <c>set_active_solution</c> or <c>load_solution</c> from another caller cannot switch it mid-call.
    /// A named solution never falls back to the active one.
    /// </summary>
    public SolutionManager Resolve(string? solution)
    {
        if (string.IsNullOrWhiteSpace(solution))
            return Active;

        // Match over one snapshot so the key and its manager come from the same moment.
        var snapshot = _managers.ToArray().ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        return snapshot[SolutionMatcher.Match(snapshot.Keys, solution)];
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
                return new SolutionInfo(kvp.Key, string.Equals(kvp.Key, activeKey, StringComparison.OrdinalIgnoreCase), projectCount, status, skipped,
                    DescribeWatchFailure(m), loadDiagnostics);
            })
            .ToList();
    }

    /// <summary>
    /// The warning to show when the given solution's files are not being watched (see <see cref="Resolve"/>),
    /// or <c>null</c> while they are.
    /// </summary>
    public string? GetFileWatchWarning(string? solution) => DescribeWatchFailure(Resolve(solution));

    private static string? DescribeWatchFailure(SolutionManager manager) =>
        manager.FileWatchFailure is { } failure ? FileChangeTracker.DescribeWatchFailure(failure) : null;

    public string SetActiveSolution(string name)
    {
        var key = SolutionMatcher.Match(_managers.Keys.ToList(), name);
        lock (_lock) { _activeKey = key; }
        return key;
    }

    /// <summary>
    /// Loads a solution at runtime and returns its normalised path. The active solution changes to it, unless
    /// <paramref name="activate"/> is false and there is an active one, so a caller that passes <c>solution</c> per
    /// call does not switch it for everyone else.
    /// <para>
    /// For a path that is already loaded, a call without a filter only activates it, and so does
    /// <paramref name="wholeSolution"/> when it is loaded whole. A filter with seeds, or
    /// <paramref name="wholeSolution"/> on a filtered load, replaces it (no coexisting filtered views). The loaded
    /// solution answers until the replacement is ready and stays when that fails; both are in memory meanwhile (#796).
    /// </para>
    /// <para>
    /// Of two loads of one path at the same time, the one asked for last stays loaded. The other fails when it finishes
    /// last, unless both asked for the same projects.
    /// </para>
    /// </summary>
    public async Task<string> LoadSolutionAsync(
        string solutionPath, ProjectFilter? filter = null, bool activate = true, bool wholeSolution = false)
    {
        var normalised = Path.GetFullPath(solutionPath);
        if (filter is { HasSeeds: false })
            filter = null;
        if (wholeSolution && filter is not null)
            throw new ArgumentException("The whole solution has no filter.", nameof(filter));

        long requested;
        lock (_lock)
        {
            requested = ++_loadClock;
            if (filter is null && _managers.TryGetValue(normalised, out var loaded)
                && (!wholeSolution || loaded is { Filter: null, HasLoadFailure: false, HasWarmupFailure: false }))
            {
                // Asked for the whole solution, so an earlier filtered load that is still running must not replace it.
                if (wholeSolution)
                    _loadTimes[normalised] = LoadTimesOf(normalised) with { Requested = requested };
                _activeKey = NextActiveKey(_activeKey, normalised, activate);
                return normalised;
            }
        }

        var manager = await OpenAsync(normalised, filter).ConfigureAwait(false);
        var outcome = InstallAndDispose(normalised, manager, requested, activate, compiled: false);
        if (outcome == InstallOutcome.NotCompiled)
        {
            await CompileAsync(manager).ConfigureAwait(false);
            outcome = InstallAndDispose(normalised, manager, requested, activate, compiled: true);
        }

        if (outcome == InstallOutcome.Superseded)
            throw new McpToolException(
                ToolErrorCode.InvalidArgument,
                "A later load_solution call for this solution asked for other projects and finished first, so this load " +
                "was dropped and the projects of the later call stay loaded. Call load_solution again to replace them.",
                new { solutionPath = normalised });

        return normalised;
    }

    private enum InstallOutcome
    {
        /// <summary>The projects asked for are loaded, by this call or by another one.</summary>
        Loaded,

        /// <summary>Nothing changed: the manager would replace a loaded solution and has to compile first.</summary>
        NotCompiled,

        /// <summary>Nothing changed: a later call loaded other projects.</summary>
        Superseded,
    }

    /// <summary>
    /// Puts <paramref name="manager"/> in place unless a call made after <paramref name="requested"/> already loaded the
    /// path, and disposes the manager that is no longer needed. A method of its own, so that manager is no longer a live
    /// local when a collection runs after the load.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private InstallOutcome InstallAndDispose(string path, SolutionManager manager, long requested, bool activate, bool compiled)
    {
        var outcome = Install(path, manager, requested, activate, compiled, out var dropped);

        // Outside the lock, to avoid blocking other callers.
        if (dropped is not null)
        {
            dropped.Dispose();
            IdleRelease.Request();
        }
        return outcome;
    }

    private InstallOutcome Install(
        string path, SolutionManager manager, long requested, bool activate, bool compiled, out SolutionManager? dropped)
    {
        lock (_lock)
        {
            if (_managers.TryGetValue(path, out var current))
            {
                var times = LoadTimesOf(path);
                var laterRequest = times.Requested > requested;
                if ((laterRequest || times.Registered > requested) && ProjectFilter.SelectSame(current.Filter, manager.Filter))
                {
                    // Another call loaded the same projects meanwhile. Keep those: its caller may be using them.
                    _loadTimes[path] = times with { Requested = Math.Max(times.Requested, requested) };
                    _activeKey = NextActiveKey(_activeKey, path, activate);
                    dropped = manager;
                    return InstallOutcome.Loaded;
                }

                if (laterRequest)
                {
                    dropped = manager;
                    return InstallOutcome.Superseded;
                }

                if (!compiled)
                {
                    dropped = null;
                    return InstallOutcome.NotCompiled;
                }
            }

            _managers[path] = manager;
            _loadTimes[path] = new LoadTimes(requested, ++_loadClock);
            _activeKey = NextActiveKey(_activeKey, path, activate);
            dropped = current;
            return InstallOutcome.Loaded;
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

    /// <summary>Waits until an opened solution has compiled. Disposes it and throws when that fails.</summary>
    private async Task CompileAsync(SolutionManager manager)
    {
        try
        {
            await manager.WaitForWarmupAsync().ConfigureAwait(false);
            _ = manager.GetLoadedSolution(); // throws when the warm-up failed
        }
        catch
        {
            manager.Dispose();
            IdleRelease.Request();
            throw;
        }
    }

    // Read under _lock. A solution given at startup has no times: every load is later than it.
    private LoadTimes LoadTimesOf(string path) => _loadTimes.GetValueOrDefault(path);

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

            if (string.Equals(_activeKey, key, StringComparison.OrdinalIgnoreCase))
            {
                var remaining = keysSnapshot
                    .Where(k => !string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                _activeKey = remaining.Count > 0 ? remaining[0] : null;
            }

            if (_managers.TryRemove(key, out var manager))
                managerToDispose = manager;
        }

        managerToDispose?.Dispose();
        return key;
    }

    public void Dispose()
    {
        foreach (var m in _managers.Values)
            m.Dispose();
    }
}
