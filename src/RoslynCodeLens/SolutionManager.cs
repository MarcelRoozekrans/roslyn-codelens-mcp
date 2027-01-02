using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;
using RoslynCodeLens.Analyzers;
using RoslynCodeLens.Metadata;
using RoslynCodeLens.Symbols;

namespace RoslynCodeLens;

public sealed class SolutionManager : IDisposable
{
    private LoadedSolution _loaded;
    private SymbolResolver _resolver;
    private MetadataSymbolResolver _metadataResolver;
    private readonly string? _solutionPath;
    private FileChangeTracker? _tracker;
    private Func<string, FileChangeTracker> _watch = static path => new FileChangeTracker(path);
    private readonly Lock _lock = new();

    // Serializes every operation that produces a new loaded solution — the watcher-driven
    // auto-rebuild (RebuildIfStale) and the explicit rebuild_solution (ForceReloadAsync). Only one
    // runs at a time so neither can read _loaded, have the other swap + dispose its workspace, and
    // then clobber the swap with a solution forked off a now-disposed workspace. Auto-rebuild
    // acquires it opportunistically (skips if busy, returning current data); ForceReloadAsync waits.
    private readonly SemaphoreSlim _rebuildGate = new(1, 1);
    private Task? _warmupTask;
    private Exception? _warmupException;
    private readonly Exception? _loadException;
    private readonly string? _loadFailureMessage;
    private readonly PEFileCache _peCache = new();
    private readonly IlDisassemblerAdapter _ilAdapter;

    // Process-lifetime shared shadow-copy cache (never disposed): the cross-solution
    // dedup layer. Individual solutions release their entries via their own facade
    // analyzer loader on dispose (refcount--), so entries unload when the last owner goes.
    private static readonly SharedAnalyzerAssemblyCache SharedCache = new();
    private ShadowCopyAnalyzerAssemblyLoader? _analyzerLoader;
    private Workspace? _workspace;
    private bool _disposed;

    // The filter the solution was loaded with. Every reload applies it again, so it stays the caller's subset (#778).
    private readonly ProjectFilter? _filter;

    // Asked for a release after every full reload. Replaceable so a test can observe it without waiting.
    internal IdleMemoryRelease IdleRelease { get; set; } = IdleMemoryRelease.Shared;

    private SolutionManager(LoadedSolution loaded, string? solutionPath, ProjectFilter? filter = null)
    {
        _loaded = loaded;
        _solutionPath = solutionPath;
        _filter = filter;
        _resolver = new SymbolResolver(loaded);
        _metadataResolver = new MetadataSymbolResolver(loaded, _resolver);
        _ilAdapter = new IlDisassemblerAdapter(_peCache);
    }

    private SolutionManager(string solutionPath, Exception loadException)
    {
        _loaded = LoadedSolution.Empty;
        _solutionPath = solutionPath;
        _resolver = new SymbolResolver(_loaded);
        _metadataResolver = new MetadataSymbolResolver(_loaded, _resolver);
        _ilAdapter = new IlDisassemblerAdapter(_peCache);
        _loadException = loadException;
        _loadFailureMessage = SolutionLoadFailure.Describe(solutionPath, loadException);
    }

    /// <summary>The filter the solution was loaded with, or null for the whole solution.</summary>
    internal ProjectFilter? Filter => _filter;

    public bool HasLoadFailure => _loadException != null;

    /// <summary>True when the solution opened but its compilation failed, until a reload succeeds.</summary>
    internal bool HasWarmupFailure => _warmupException != null;

    public string? LoadFailureMessage => _loadFailureMessage;

    public static Task<SolutionManager> CreateAsync(string solutionPath, ProjectFilter? filter = null) =>
        CreateAsync(solutionPath, filter, static path => new FileChangeTracker(path), new SolutionLoader().CompileAllParallelAsync);

    /// <summary>
    /// Opens the solution and compiles it in the background. Internal so a test can change files at a given moment of
    /// the load: <paramref name="watch"/> starts the file watchers and <paramref name="compile"/> does the warm-up.
    /// </summary>
    internal static async Task<SolutionManager> CreateAsync(
        string solutionPath, ProjectFilter? filter, Func<string, FileChangeTracker> watch,
        Func<Solution, Task<ConcurrentDictionary<ProjectId, Compilation>>> compile)
    {
        var solutionLoader = new SolutionLoader();
        var analyzerLoader = new ShadowCopyAnalyzerAssemblyLoader(SharedCache);
        FileChangeTracker? tracker = null;
        SolutionLoader.SolutionOpen open;
        try
        {
            // Before the first file is read, so every save from then on reaches the tracker (#857).
            tracker = watch(solutionPath);
            open = await solutionLoader.OpenAsync(solutionPath, filter, analyzerLoader).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            tracker?.Dispose();
            analyzerLoader.Dispose();
            await Console.Error.WriteLineAsync(
                $"[roslyn-codelens] {SolutionLoadFailure.Describe(solutionPath, ex)}").ConfigureAwait(false);
            return new SolutionManager(solutionPath, ex);
        }

        var emptyLoaded = new LoadedSolution
        {
            Solution = open.Solution,
            Compilations = new ConcurrentDictionary<ProjectId, Compilation>(),
            SkippedProjects = open.Skipped,
            LoadDiagnostics = open.LoadDiagnostics
        };

        var manager = new SolutionManager(emptyLoaded, solutionPath, filter);
        manager._analyzerLoader = analyzerLoader;
        manager._workspace = open.Workspace;
        manager._watch = watch;
        manager._tracker = tracker;
        tracker.OnDllChanged = manager._peCache.Invalidate; // changes wait until warm-up maps the tracker
        manager._warmupTask = manager.WarmupAsync(compile, open.Solution, open.Skipped, open.LoadDiagnostics);
        return manager;
    }

    public static SolutionManager CreateEmpty()
    {
        return new SolutionManager(LoadedSolution.Empty, null);
    }

    /// <summary>
    /// A manager over an already-compiled solution, with no solution file, file watcher or warm-up.
    /// For tests that need a loaded solution without opening one through MSBuild.
    /// </summary>
    internal static SolutionManager CreateFromLoaded(LoadedSolution loaded) => new(loaded, null);

    /// <summary>
    /// Compiles the opened solution and installs the result, unless the manager was disposed meanwhile. Internal so a
    /// test can run it on a manager that already is.
    /// </summary>
    internal async Task WarmupAsync(
        Func<Solution, Task<ConcurrentDictionary<ProjectId, Compilation>>> compile,
        Solution solution, IReadOnlyList<SkippedProject> skipped, IReadOnlyList<string> loadDiagnostics)
    {
        using var work = IdleRelease.BeginWork();
        try
        {
            await Console.Error.WriteLineAsync("[roslyn-codelens] Background compilation starting...").ConfigureAwait(false);
            var compilations = await compile(solution).ConfigureAwait(false);

            var newLoaded = new LoadedSolution
            {
                Solution = solution,
                Compilations = compilations,
                SkippedProjects = skipped,
                LoadDiagnostics = loadDiagnostics
            };
            if (!TryInstallWarmupResult(newLoaded))
            {
                // The compilation kept the solution in memory after the unload released what it could.
                IdleRelease.Request();
                await Console.Error.WriteLineAsync("[roslyn-codelens] Solution unloaded during background compilation; result dropped.").ConfigureAwait(false);
                return;
            }
            ApplyChangesOfTheLoad(newLoaded);

            var watchFailure = FileWatchFailure;
            if (watchFailure != null)
                await Console.Error.WriteLineAsync($"[roslyn-codelens] {FileChangeTracker.DescribeWatchFailure(watchFailure)}").ConfigureAwait(false);

            await Console.Error.WriteLineAsync($"[roslyn-codelens] Background compilation complete. {compilations.Count} project(s) compiled.").ConfigureAwait(false);
            _warmupTask = null;
        }
        catch (Exception ex)
        {
            _warmupException = ex;
            ReleaseTracker();
            IdleRelease.Request();
            await Console.Error.WriteLineAsync($"[roslyn-codelens] Background compilation failed: {ex}").ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Installs what warm-up compiled unless the manager was disposed meanwhile. Returns false, and changes nothing,
    /// when it was.
    /// </summary>
    private bool TryInstallWarmupResult(LoadedSolution compiled)
    {
        var resolver = new SymbolResolver(compiled);
        var metadataResolver = new MetadataSymbolResolver(compiled, resolver);
        lock (_lock)
        {
            if (_disposed)
                return false;

            _loaded = compiled;
            _resolver = resolver;
            _metadataResolver = metadataResolver;
            return true;
        }
    }

    /// <summary>
    /// Tells the tracker which projects were loaded, so what was saved since the load began goes stale and the next
    /// query applies it. A save that the load already read costs that query only a comparison.
    /// </summary>
    private void ApplyChangesOfTheLoad(LoadedSolution loaded)
    {
        var tracker = CurrentTracker;
        if (tracker == null)
            return;
        tracker.UpdateMappings(loaded);
        tracker.ClassifyPendingChanges();
    }

    /// <summary>The tracker. Null without a solution file, after a load that failed, and after a warm-up that failed until
    /// the first reload.</summary>
    private FileChangeTracker? CurrentTracker
    {
        get { lock (_lock) return _tracker; }
    }

    /// <summary>
    /// Stops watching after a warm-up that failed. The solution cannot answer queries, so it must not hold watch handles
    /// that another one needs, or collect changes that only a full reload can apply.
    /// </summary>
    private void ReleaseTracker()
    {
        FileChangeTracker? tracker;
        lock (_lock)
        {
            tracker = _tracker;
            _tracker = null;
        }
        tracker?.Dispose();
    }

    /// <summary>
    /// The tracker, created over the loaded state when there is none, for the first reload after a warm-up that failed.
    /// It stays when that reload fails too, because it is what makes the next query try again.
    /// Returns null without a solution file, or once the manager is disposed, when nothing would release the watchers.
    /// </summary>
    private FileChangeTracker? EnsureTracker()
    {
        lock (_lock)
        {
            if (_tracker == null && _solutionPath != null && !_disposed)
            {
                _tracker = _watch(_solutionPath);
                _tracker.OnDllChanged = _peCache.Invalidate;
                _tracker.UpdateMappings(_loaded);
            }
            return _tracker;
        }
    }

    public Task WaitForWarmupAsync()
    {
        WarmupAwaitedForTest?.Invoke();
        return _warmupTask ?? Task.CompletedTask;
    }

    /// <summary>Runs when a caller is about to wait for the warm-up, so a test can let it end only after that.</summary>
    internal Action? WarmupAwaitedForTest { get; set; }

    public LoadedSolution GetLoadedSolution()
    {
        BringUpToDate();
        return _loaded;
    }

    public SymbolResolver GetResolver()
    {
        BringUpToDate();
        return _resolver;
    }

    public IlDisassemblerAdapter GetIlDisassembler() => _ilAdapter;

    /// <summary>
    /// The state a tool call runs on, brought up to date first. Throws when there is nothing to query. The loaded
    /// solution and both resolvers are read under one lock, so they come from the same swap: a rebuild between two
    /// separate reads could pair a solution with a resolver of another snapshot, the identity mismatch behind #282.
    /// A tool calls this once and uses the result for the whole call, because every call retries a reload that keeps
    /// failing (#798).
    /// </summary>
    public SolutionAnalysisContext EnsureLoaded()
    {
        BringUpToDate();
        SolutionAnalysisContext context;
        lock (_lock)
            context = new SolutionAnalysisContext(_loaded, _resolver, _metadataResolver);

        var loaded = context.Loaded;
        if (loaded.IsEmpty)
        {
            var reason = DescribeEmptyWorkspace(_solutionPath, loaded.SkippedProjects);
            throw new InvalidOperationException(
                loaded.ReloadFailure is { } failure ? $"{reason} {failure}" : reason);
        }
        return context;
    }

    /// <summary>
    /// Throws when there is no solution to reload. An empty workspace is no reason to refuse: a reload that found the
    /// project files missing leaves one, and another reload is what brings the projects back.
    /// </summary>
    public void EnsureReloadable()
    {
        ThrowIfLoadFailed();
        if (_solutionPath == null)
            throw new InvalidOperationException(DescribeEmptyWorkspace(null, []));
    }

    /// <summary>
    /// An empty workspace has two very different causes and they need different messages. Saying
    /// "No .sln file found" when a solution WAS found but every project failed to open sends the
    /// reader off hunting for a missing file instead of at the load failure that actually happened
    /// (issue #399 was reported partly on the strength of this message).
    /// </summary>
    internal static string DescribeEmptyWorkspace(string? solutionPath, IReadOnlyList<SkippedProject> skipped)
    {
        if (solutionPath is null)
        {
            return "No solution found. Either run from a directory containing a .sln/.slnx file, " +
                   "or pass the solution path as argument: roslyn-codelens-mcp /path/to/Solution.sln";
        }

        var name = Path.GetFileName(solutionPath);
        if (skipped.Count == 0)
            return $"Solution '{name}' loaded but contains no projects that could be compiled.";

        var reasons = string.Join("; ", skipped.Take(5).Select(p => $"{p.Name}: {p.Reason}"));
        var more = skipped.Count > 5 ? $" (and {skipped.Count - 5} more)" : "";
        return $"Solution '{name}' loaded but all {skipped.Count} project(s) were skipped, so there is " +
               $"nothing to query. Reasons: {reasons}{more}. After fixing them, run rebuild_solution.";
    }

    /// <summary>
    /// What every query does first: waits for warm-up and applies pending changes. The rebuild runs before a failed
    /// warm-up is reported, because a pending full reload is what recovers from one.
    /// </summary>
    private void BringUpToDate()
    {
        ThrowIfLoadFailed();
        _warmupTask?.GetAwaiter().GetResult();
        RebuildIfStale();
        if (_warmupException != null)
        {
            throw new InvalidOperationException(
                ReloadFailure is { } failure ? $"Solution warmup failed. {failure}" : "Solution warmup failed.",
                _warmupException);
        }
    }

    /// <summary>
    /// Why the last reload failed, or <c>null</c> when none has since the last one that succeeded. Reads the state in
    /// place without bringing it up to date, so it also answers while queries are refused.
    /// </summary>
    public string? ReloadFailure
    {
        get { lock (_lock) return _loaded.ReloadFailure; }
    }

    private void ThrowIfLoadFailed()
    {
        if (_loadException != null)
            throw new InvalidOperationException(_loadFailureMessage!, _loadException);
    }

    private void RebuildIfStale()
    {
        _tracker?.ClassifyPendingChanges();
        if (_tracker == null || !_tracker.HasStaleProjects)
            return;

        // Opportunistic acquire: if a rebuild or a full reload (ForceReloadAsync) is already
        // running, skip and let this query return the current consistent data rather than start a
        // competing rebuild.
        if (!_rebuildGate.Wait(0))
            return;

        try
        {
            // Re-check under the gate: another rebuild may have drained the stale state between the
            // pre-check above and our acquiring the gate.
            if (_tracker == null || !_tracker.HasStaleProjects)
                return;

            // Drain (snapshot + clear) so edits that land DURING this rebuild accumulate into the
            // freshly-emptied tracker and trigger the next rebuild, instead of being wiped by a
            // blanket clear afterwards (that silently dropped saves made during a multi-second
            // rebuild). On failure we restore the drained state so it retries.
            var snapshot = _tracker.DrainStale();
            Console.Error.WriteLine(
                $"[roslyn-codelens] Rebuilding {snapshot.StaleProjectIds.Count} stale project(s)...");

            try
            {
                RebuildAsync(snapshot).GetAwaiter().GetResult();
                RecordReloadFailure(null);
            }
            catch (Exception ex)
            {
                _tracker.RestoreStale(snapshot);
                RecordReloadFailure(DescribeReloadFailure(ex));
                Console.Error.WriteLine(
                    $"[roslyn-codelens] Rebuild failed: {ex}. Using cached data.");
            }
        }
        finally
        {
            _rebuildGate.Release();
        }
    }

    private static string DescribeReloadFailure(Exception ex) =>
        "The last reload failed, so results may be behind the files on disk. It is tried again on the next query. " +
        $"Cause: {ex.Message}";

    // Queries go on answering from the state in place, so that state has to say it is behind.
    private void RecordReloadFailure(string? failure)
    {
        lock (_lock)
            _loaded = _loaded.WithReloadFailure(failure);
    }

    private async Task RebuildAsync(FileChangeTracker.StaleSnapshot snapshot)
    {
        // A pure .cs edit is applied to the existing Solution in place, preserving every
        // ProjectId/DocumentId and keeping the recompiled symbols identity-consistent with
        // loaded.Solution. Re-opening the solution (the #282 bug) minted fresh ProjectIds
        // that no longer matched the tracker's stale ids or the retained compilations, so
        // no project actually recompiled and SymbolFinder silently returned empty. Structural
        // changes (project files, new files) still need MSBuild re-evaluation via a full reload.
        if (!snapshot.RequiresFullReload
            && await TryRebuildIncrementalAsync(snapshot.StaleProjectIds, snapshot.ChangedDocumentPaths).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            await RebuildViaFullReloadAsync().ConfigureAwait(false);
        }
        finally
        {
            // Also after a failure, which leaves the solution it opened behind.
            IdleRelease.Request();
        }
    }

    /// <summary>
    /// Applies the changed source files' current on-disk text to the existing solution via
    /// <see cref="Solution.WithDocumentText(DocumentId, Microsoft.CodeAnalysis.Text.SourceText, PreservationMode)"/>,
    /// then recompiles only the stale projects. Because the solution snapshot lineage is
    /// preserved, the stale ids still resolve, unchanged projects reuse their carried-over
    /// compilations, and the resulting symbols stay valid against the same solution — so
    /// <c>SymbolFinder</c> works. Returns false (escalate to a full reload) if a changed file
    /// can't be read or isn't a document in the current solution. Recompiles nothing when every
    /// text is already compiled in: one save raises several events, and a late one arrives after
    /// a query, or the tool that wrote the file, applied it.
    /// </summary>
    private async Task<bool> TryRebuildIncrementalAsync(
        IReadOnlySet<ProjectId> staleIds, IReadOnlyList<string> changedDocumentPaths)
    {
        var solution = _loaded.Solution;
        var changed = false;

        foreach (var path in changedDocumentPaths)
        {
            var docIds = SolutionLoader.DocumentIdsOfFile(solution, path);
            if (docIds.Count == 0)
                return false; // no longer a known document — reload so the graph re-evaluates

            var text = await TryReadSourceTextAsync(path).ConfigureAwait(false);
            if (text == null)
                return false; // deleted or unreadable — reload

            foreach (var docId in docIds)
            {
                if (CompiledText(docId.ProjectId, path) is { } compiled && HoldsSameFile(compiled, text))
                    continue;

                solution = solution.WithDocumentText(docId, text);
                changed = true;
            }
        }

        if (!changed)
            return true;

        await RecompileAndSwapAsync(solution, staleIds).ConfigureAwait(false);

        await Console.Error.WriteLineAsync("[roslyn-codelens] Rebuild complete (incremental).").ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Commits already-written document texts to the in-memory snapshot immediately, so queries
    /// issued right after a tool wrote files (rename_symbol apply) see the new text instead of
    /// waiting out the file watcher's debounce window. Serialized with the watcher auto-rebuild
    /// and ForceReloadAsync via <see cref="_rebuildGate"/> (waits, like ForceReloadAsync does),
    /// then reuses the incremental-rebuild core: <c>WithDocumentText</c> per document, recompile
    /// the changed projects plus their transitive dependents (mirroring the watcher's
    /// transitive staleness), swap the snapshot, and re-map the tracker. Document ids that no
    /// longer exist (a full reload swapped in fresh ids mid-flight) are skipped — that reload
    /// already read the committed text from disk. A document is committed only when its file
    /// still holds the written text (#764): otherwise a save came after the write, and committing
    /// would put the snapshot out of step with the disk. The version of the snapshot document
    /// cannot tell, because a refresh leaves a document alone when the file was saved back to the
    /// text it was compiled from. A skipped document is not lost: that save raises its own watcher
    /// event. A document the write added is not in the snapshot; it surfaces through the watcher.
    /// </summary>
    /// <exception cref="IOException">A written file could not be read back, so it is unknown whether it still holds
    /// the written text. Thrown after the other documents are committed.</exception>
    public async Task CommitDocumentTextsAsync(
        IReadOnlyList<WrittenDocument> documents,
        CancellationToken ct = default)
    {
        if (documents.Count == 0)
            return;

        await _rebuildGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var solution = _loaded.Solution;
            var changedProjects = new HashSet<ProjectId>();
            var unreadable = new HashSet<string>(SolutionLoader.PathComparer);
            foreach (var written in documents)
            {
                var current = solution.GetDocument(written.Id);
                if (current?.FilePath is not { } path)
                    continue;

                var disk = await TryReadSourceTextAsync(path).ConfigureAwait(false);
                if (disk == null)
                    unreadable.Add(path);
                if (disk == null || !disk.ContentEquals(written.Text))
                    continue;

                solution = solution.WithDocumentText(written.Id, written.Text);
                changedProjects.Add(written.Id.ProjectId);
            }

            if (changedProjects.Count > 0)
            {
                var staleIds = new HashSet<ProjectId>(changedProjects);
                var graph = solution.GetProjectDependencyGraph();
                foreach (var projectId in changedProjects)
                    staleIds.UnionWith(graph.GetProjectsThatTransitivelyDependOnThisProject(projectId));

                await RecompileAndSwapAsync(solution, staleIds).ConfigureAwait(false);
                await Console.Error.WriteLineAsync(
                    $"[roslyn-codelens] Committed {documents.Count} written document(s) to the in-memory snapshot.")
                    .ConfigureAwait(false);
            }

            if (unreadable.Count > 0)
                throw new IOException($"only these files could not be read back: {string.Join(", ", unreadable)}");
        }
        finally
        {
            _rebuildGate.Release();
        }
    }

    /// <summary>
    /// Shared tail of the in-place update paths (#282 pattern): recompiles the stale projects of
    /// an already-updated solution fork (unchanged projects keep their carried-over compilations,
    /// preserving symbol identity), swaps in the new LoadedSolution + resolvers under
    /// <see cref="_lock"/>, and re-maps the tracker so future edits resolve against the new
    /// authoritative snapshot. Callers must hold <see cref="_rebuildGate"/>.
    /// </summary>
    private async Task RecompileAndSwapAsync(Solution solution, IReadOnlySet<ProjectId> staleIds)
    {
        var compilations = new ConcurrentDictionary<ProjectId, Compilation>(_loaded.Compilations);
        var staleProjects = solution.Projects.Where(p => staleIds.Contains(p.Id)).ToList();
        var tasks = staleProjects.Select(async project =>
        {
            await Console.Error.WriteLineAsync($"[roslyn-codelens] Recompiling: {project.Name}").ConfigureAwait(false);
            var compilation = await project.GetCompilationAsync().ConfigureAwait(false);
            if (compilation != null)
                compilations[project.Id] = compilation;
        });
        await Task.WhenAll(tasks).ConfigureAwait(false);

        // A failed reload stays on record: a written edit brings in only its own files. RebuildIfStale clears it.
        var newLoaded = new LoadedSolution
        {
            Solution = solution,
            Compilations = compilations,
            SkippedProjects = _loaded.SkippedProjects,
            LoadDiagnostics = _loaded.WithReloadFailure(null).LoadDiagnostics
        }.WithReloadFailure(_loaded.ReloadFailure);
        var newResolver = new SymbolResolver(newLoaded);
        var newMetadataResolver = new MetadataSymbolResolver(newLoaded, newResolver);

        lock (_lock)
        {
            _loaded = newLoaded;
            _resolver = newResolver;
            _metadataResolver = newMetadataResolver;
        }

        // Re-map file->project/document lookups against the new snapshot. Ids are preserved,
        // but a fresh snapshot instance is now authoritative and future edits resolve against it.
        _tracker?.UpdateMappings(newLoaded);
    }

    /// <summary>
    /// Opens the solution again with the filter it was loaded with. When the solution changed so that the filter no
    /// longer fits, the caller of rebuild_solution passed no filter itself, so the error says where it came from.
    /// </summary>
    private async Task<SolutionLoader.SolutionOpen> ReopenAsync(
        SolutionLoader solutionLoader, ShadowCopyAnalyzerAssemblyLoader? analyzerLoader)
    {
        try
        {
            return await solutionLoader.OpenAsync(_solutionPath!, _filter, analyzerLoader).ConfigureAwait(false);
        }
        catch (ProjectFilterException ex)
        {
            throw new ProjectFilterException(
                "the project filter this solution was loaded with no longer fits it. Call load_solution with a new " +
                $"filter, or with wholeSolution: true to load every project. {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Compiles a reopened solution. When that throws, the state in place stays and nothing would release the new
    /// workspace, so it is disposed here.
    /// </summary>
    private async Task<LoadedSolution> CompileReopenedAsync(
        SolutionLoader solutionLoader, SolutionLoader.SolutionOpen open)
    {
        try
        {
            WorkspaceReopenedForTest?.Invoke(open.Workspace);
            return new LoadedSolution
            {
                Solution = open.Solution,
                Compilations = await solutionLoader.CompileAllParallelAsync(open.Solution).ConfigureAwait(false),
                SkippedProjects = open.Skipped,
                LoadDiagnostics = open.LoadDiagnostics
            };
        }
        catch
        {
            open.Workspace.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Re-opens the solution from disk and recompiles every project. Used for structural
    /// changes (project files, added/removed files) that require MSBuild re-evaluation, and
    /// as the escalation path when an incremental edit can't be applied. Recompiling all
    /// projects is required for correctness: a freshly opened solution has new ProjectIds, so
    /// the old compilations cannot be mixed with it (mixing them was the #282 silent-empty bug).
    /// </summary>
    private async Task RebuildViaFullReloadAsync()
    {
        var solutionLoader = new SolutionLoader();

        // Reuse this solution's existing shadow-copy analyzer loader so generators load from
        // shadow copies (issue #254) instead of re-locking bin\Debug, and the returned solution
        // stays remapped. Snapshot under _lock in case a concurrent reload swapped it. Do NOT
        // dispose it here: its already-acquired analyzers are shared via the process-wide cache.
        ShadowCopyAnalyzerAssemblyLoader? analyzerLoader;
        lock (_lock) { analyzerLoader = _analyzerLoader; }

        var open = await ReopenAsync(solutionLoader, analyzerLoader).ConfigureAwait(false);
        var workspace = open.Workspace;
        var newLoaded = await CompileReopenedAsync(solutionLoader, open).ConfigureAwait(false);
        var newResolver = new SymbolResolver(newLoaded);
        var newMetadataResolver = new MetadataSymbolResolver(newLoaded, newResolver);

        if (!TrySwapIn(newLoaded, newResolver, newMetadataResolver, analyzerLoader, workspace, out _, out var oldWorkspace))
        {
            // Unloaded while reloading: Dispose released only the workspace it saw.
            workspace.Dispose();
            return;
        }

        // The reload minted new project ids, so re-resolve what went stale while it ran.
        _tracker!.UpdateMappings(newLoaded);
        _tracker.RemapStale();

        // Dispose the previous workspace AFTER the swap (fixes a pre-existing leak: each stale rebuild
        // otherwise leaks a workspace + its out-of-process BuildHost). The analyzer loader is REUSED, not disposed.
        oldWorkspace?.Dispose();

        await Console.Error.WriteLineAsync("[roslyn-codelens] Rebuild complete.").ConfigureAwait(false);
    }

    /// <summary>
    /// The text a file was compiled from in one project, which is what queries answer from. The document may load its
    /// text from disk again, and would then already hold a save that is not compiled in yet. Null when it was not compiled.
    /// </summary>
    private Microsoft.CodeAnalysis.Text.SourceText? CompiledText(ProjectId projectId, string path) =>
        _loaded.Compilations.GetValueOrDefault(projectId)?.SyntaxTrees
            .FirstOrDefault(t => SolutionLoader.PathComparer.Equals(t.FilePath, path))?.GetText();

    /// <summary>
    /// Whether two texts have the same content and the same byte order mark. A write tool saves a file in the encoding
    /// of the loaded text, so a save that only added or removed the mark counts as a change. The text from disk was read
    /// from a stream, so it always has an encoding.
    /// </summary>
    private static bool HoldsSameFile(
        Microsoft.CodeAnalysis.Text.SourceText compiled, Microsoft.CodeAnalysis.Text.SourceText disk) =>
        compiled.ContentEquals(disk)
        && Enumerable.SequenceEqual(compiled.Encoding?.GetPreamble() ?? [], disk.Encoding!.GetPreamble());

    private static async Task<Microsoft.CodeAnalysis.Text.SourceText?> TryReadSourceTextAsync(string path)
    {
        // The file may still be locked by the editor that just wrote it; a couple of short
        // retries clear that. A genuine failure (deleted, access denied) returns null so the
        // caller escalates to a full reload rather than applying stale text.
        const int attempts = 3;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            try
            {
                await using var stream = new FileStream(
                    path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                return Microsoft.CodeAnalysis.Text.SourceText.From(stream);
            }
            catch (IOException) when (attempt < attempts - 1)
            {
                await Task.Delay(50).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return null;
            }
        }
        return null;
    }

    /// <summary>
    /// Test-only seam: classify a changed path synchronously (bypassing the file watcher's
    /// debounce) so the incremental rebuild path can be exercised deterministically.
    /// </summary>
    internal void SimulateFileChangeForTest(string fullPath) => _tracker?.NotifyChangedPathForTest(fullPath);

    /// <summary>
    /// Installs a tracker in place of the one warm-up built, or on a manager made with
    /// <see cref="CreateFromLoaded"/>, which has none. The replaced tracker is disposed.
    /// </summary>
    internal void AttachTrackerForTest(FileChangeTracker tracker)
    {
        FileChangeTracker? previous;
        lock (_lock)
        {
            previous = _tracker;
            _tracker = tracker;
        }
        previous?.Dispose();
    }

    /// <summary>
    /// Runs between reopening the solution and compiling it, so a test can fail that step or unload the solution
    /// during it, and can see what happens to the new workspace.
    /// </summary>
    internal Action<Workspace>? WorkspaceReopenedForTest { get; set; }

    /// <summary>Has the manager warm up until <paramref name="until"/> ends, and then fail.</summary>
    internal void FailWarmupForTest(Task until, Exception failure)
    {
        _warmupTask = FailAsync();

        async Task FailAsync()
        {
            await until.ConfigureAwait(false);
            FailWarmupForTest(failure);
        }
    }

    /// <summary>
    /// Leaves the manager as a warm-up that threw does: the failure on record and no tracker.
    /// </summary>
    internal void FailWarmupForTest(Exception failure)
    {
        _warmupException = failure;
        ReleaseTracker();
    }

    /// <summary>
    /// Why this solution's files are not all being watched, or <c>null</c> while they are or when it
    /// has no tracker. See <see cref="FileChangeTracker.WatchFailure"/>.
    /// </summary>
    public string? FileWatchFailure
    {
        get { lock (_lock) return _tracker?.WatchFailure; }
    }

    /// <summary>
    /// Starts the file watchers again when they could not start or left a folder unwatched, and has the next query reload
    /// the solution, because an edit made meanwhile may have reached no watcher. Does nothing while they watch everything.
    /// </summary>
    internal void RetryWatching()
    {
        var tracker = CurrentTracker;
        if (tracker is { IsWatching: false } && tracker.RetryWatching())
            tracker.RequireFullReload();
    }

    public async Task<(int ProjectCount, TimeSpan Elapsed)> ForceReloadAsync()
    {
        if (_solutionPath == null)
            throw new InvalidOperationException("No solution path configured. Cannot reload.");

        // Warm-up installs the first loaded state and maps the tracker to it. A reload that ran
        // alongside it could be overwritten by that older state, in the solution and in the tracker. A
        // background rebuild_solution can start that early.
        await WaitForWarmupAsync().ConfigureAwait(false);

        // Hold the rebuild gate for the whole reload: wait for any in-progress auto-rebuild to
        // finish, then keep it out (auto-rebuilds skip and serve current data) so none can clobber
        // our swap or dispose a workspace we still reference.
        await _rebuildGate.WaitAsync().ConfigureAwait(false);
        try
        {
            // A queued rebuild keeps the manager it was queued for, which may since have been unloaded.
            ThrowIfDisposed();
            return await ReloadAndSwapAsync().ConfigureAwait(false);
        }
        finally
        {
            _rebuildGate.Release();
        }
    }

    /// <summary>
    /// Re-opens the solution from disk, recompiles everything, and swaps in the result, disposing
    /// the superseded workspace/loader afterwards. Must be called while holding <see cref="_rebuildGate"/>.
    /// </summary>
    // Internal so a test can drive the swap against a manager disposed mid-reload; callers go through
    // ForceReloadAsync, which holds the rebuild gate.
    internal async Task<(int ProjectCount, TimeSpan Elapsed)> ReloadAndSwapAsync()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var tracker = EnsureTracker();

        // An explicit rebuild is what the file-watch warning points the caller to, so it is also where
        // watching resumes once the host has a watch handle free again (#671). Started before the
        // solution is read, so a save made during the reload reaches the tracker.
        var resumedWatching = tracker is { IsWatching: false } && tracker.RetryWatching();
        if (resumedWatching)
            await Console.Error.WriteLineAsync("[roslyn-codelens] File watching resumed.").ConfigureAwait(false);

        // Everything stale so far is covered by the reload below. Taken now rather than cleared after
        // the swap, so changes made while the reload runs stay stale; put back if the reload fails.
        tracker?.ClassifyPendingChanges();
        var staleBefore = tracker?.DrainStale();
        try
        {
            return await ReloadAndSwapCoreAsync(sw, tracker).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (staleBefore is { } stale)
                tracker!.RestoreStale(stale);
            // What the caller wanted picked up may be in no watched file, or in an edit made while nothing watched.
            // Until a reload succeeds, the loaded state may be behind the disk, so it says so and the next query retries.
            tracker?.RequireFullReload();
            RecordReloadFailure(DescribeReloadFailure(ex));
            throw;
        }
        finally
        {
            IdleRelease.Request();
        }
    }

    private async Task<(int ProjectCount, TimeSpan Elapsed)> ReloadAndSwapCoreAsync(
        System.Diagnostics.Stopwatch sw, FileChangeTracker? tracker)
    {
        var solutionLoader = new SolutionLoader();
        var analyzerLoader = new ShadowCopyAnalyzerAssemblyLoader(SharedCache);
        SolutionLoader.SolutionOpen open;
        try
        {
            open = await ReopenAsync(solutionLoader, analyzerLoader).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            analyzerLoader.Dispose();
            throw new InvalidOperationException(SolutionLoadFailure.Describe(_solutionPath!, ex), ex);
        }
        var workspace = open.Workspace;
        LoadedSolution newLoaded;
        try
        {
            newLoaded = await CompileReopenedAsync(solutionLoader, open).ConfigureAwait(false);
        }
        catch
        {
            analyzerLoader.Dispose();
            throw;
        }
        var newResolver = new SymbolResolver(newLoaded);
        var newMetadataResolver = new MetadataSymbolResolver(newLoaded, newResolver);

        if (!TrySwapIn(newLoaded, newResolver, newMetadataResolver, analyzerLoader, workspace,
                out var oldLoader, out var oldWorkspace))
        {
            // Disposed while reloading: nothing would ever release the new workspace or its analyzers.
            workspace.Dispose();
            analyzerLoader.Dispose();
            throw new ObjectDisposedException(nameof(SolutionManager), "The solution was unloaded while it was being rebuilt.");
        }

        // The reload minted new project ids, so re-resolve what went stale while it ran.
        tracker?.UpdateMappings(newLoaded);
        tracker?.RemapStale();

        // Dispose the previous workspace/loader AFTER the state swap so nothing in-flight uses them.
        oldWorkspace?.Dispose();
        oldLoader?.Dispose();

        sw.Stop();
        return (newLoaded.Compilations.Count, sw.Elapsed);
    }

    /// <summary>
    /// Installs a freshly loaded state unless the manager was disposed meanwhile. Returns false, and
    /// changes nothing, when it was; the caller then owns the new workspace and loader.
    /// </summary>
    private bool TrySwapIn(
        LoadedSolution loaded, SymbolResolver resolver, MetadataSymbolResolver metadataResolver,
        ShadowCopyAnalyzerAssemblyLoader? analyzerLoader, Workspace workspace,
        out ShadowCopyAnalyzerAssemblyLoader? oldLoader, out Workspace? oldWorkspace)
    {
        lock (_lock)
        {
            oldLoader = null;
            oldWorkspace = null;
            if (_disposed)
                return false;

            _loaded = loaded;
            _resolver = resolver;
            _metadataResolver = metadataResolver;
            oldLoader = _analyzerLoader;
            oldWorkspace = _workspace;
            _analyzerLoader = analyzerLoader;
            _workspace = workspace;
            _warmupException = null; // this state replaces the one warm-up failed to compile
            return true;
        }
    }

    private void ThrowIfDisposed()
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
        }
    }

    public void Dispose()
    {
        // Idempotent: snapshot the swappable state under _lock (ForceReloadAsync swaps
        // _workspace/_analyzerLoader under the same lock), then dispose outside it. This
        // avoids a double release of refcounted analyzer handles that could prematurely
        // unload another live solution's analyzer ALC.
        Workspace? workspace;
        ShadowCopyAnalyzerAssemblyLoader? analyzerLoader;
        FileChangeTracker? tracker;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            workspace = _workspace;
            analyzerLoader = _analyzerLoader;
            tracker = _tracker;
            _workspace = null;
            _analyzerLoader = null;
        }
        tracker?.Dispose();
        _peCache.Dispose();
        workspace?.Dispose();
        analyzerLoader?.Dispose();   // releases each acquired analyzer -> refcount--, unload at zero
    }
}
