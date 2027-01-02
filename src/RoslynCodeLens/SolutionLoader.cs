using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;
using RoslynCodeLens.Analyzers;

namespace RoslynCodeLens;

public class SolutionLoader
{
    private const int DefaultOpenProjectTimeoutSec = 300;
    private const int MaxDefaultParallelism = 8;

    internal static int GetOpenProjectTimeoutSec() =>
        int.TryParse(
            Environment.GetEnvironmentVariable("ROSLYN_CODELENS_OPEN_PROJECT_TIMEOUT_SECONDS"),
            out var n) && n > 0
                ? n
                : DefaultOpenProjectTimeoutSec;

    // Each worker opens projects in its own MSBuildWorkspace, which spins up a
    // separate out-of-process BuildHost. That is the only way to get genuine
    // build parallelism (one workspace serialises its builds through one
    // BuildHost), but each process costs memory — so the fan-out is bounded.
    // Override with ROSLYN_CODELENS_LOAD_PARALLELISM; 1 forces single-worker
    // loading (deterministic, used by tests and as an escape hatch).
    internal static int GetLoadParallelism() =>
        int.TryParse(
            Environment.GetEnvironmentVariable("ROSLYN_CODELENS_LOAD_PARALLELISM"),
            out var n) && n > 0
                ? n
                : Math.Max(1, Math.Min(Environment.ProcessorCount, MaxDefaultParallelism));

    // Concurrent MSBuildWorkspace design-time builds contend for the out-of-process
    // BuildHost and can silently drop a project's references (partial or total),
    // after which discovery/coverage over that project returns empty/wrong results.
    // A single load in isolation is reliable; contention is the trigger. This
    // process-wide gate caps how many design-time builds run at once ACROSS all
    // concurrent loads, so independent load_solution calls (and each per-project
    // worker) can't oversubscribe the BuildHost. Default equals the per-load
    // parallelism, so a single load is never throttled; override with
    // ROSLYN_CODELENS_MAX_CONCURRENT_LOADS.
    internal static int GetMaxConcurrentBuildHosts() =>
        int.TryParse(
            Environment.GetEnvironmentVariable("ROSLYN_CODELENS_MAX_CONCURRENT_LOADS"),
            out var n) && n > 0
                ? n
                : GetLoadParallelism();

    // How many times to re-open a solution whose design-time build reported
    // reference-resolution failures, on a fresh workspace. Each load is an
    // independent draw, so a small number of retries clears the transient
    // contention drop. 0 disables retry. Override with ROSLYN_CODELENS_LOAD_RETRIES.
    internal static int GetLoadRetryCount() =>
        int.TryParse(
            Environment.GetEnvironmentVariable("ROSLYN_CODELENS_LOAD_RETRIES"),
            out var n) && n >= 0
                ? n
                : 2;

    private static readonly SemaphoreSlim s_buildHostGate = new(GetMaxConcurrentBuildHosts());

    /// <summary>Result of opening a solution: the loaded workspace plus what could not
    /// be loaded (<see cref="Skipped"/>) and reference-resolution failures on projects
    /// that did load (<see cref="LoadDiagnostics"/>).</summary>
    public readonly record struct SolutionOpen(
        Solution Solution,
        Workspace Workspace,
        IReadOnlyList<SkippedProject> Skipped,
        IReadOnlyList<string> LoadDiagnostics)
    {
        // Back-compat deconstruction for callers that predate LoadDiagnostics.
        public void Deconstruct(out Solution solution, out Workspace workspace, out IReadOnlyList<SkippedProject> skipped)
        {
            solution = Solution;
            workspace = Workspace;
            skipped = Skipped;
        }
    }

    internal static async Task<T?> RunWithTimeoutAsync<T>(
        Func<CancellationToken, Task<T?>> work,
        int timeoutSec,
        CancellationToken outerCt) where T : class
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));

        try
        {
            return await work(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!outerCt.IsCancellationRequested)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            // User cancellation — surface a plain OperationCanceledException so callers
            // can distinguish internal timeout (null return) from user-requested cancellation.
            throw new OperationCanceledException(outerCt);
        }
    }

    public async Task<SolutionOpen> OpenAsync(string solutionPath, ProjectFilter? filter = null, ShadowCopyAnalyzerAssemblyLoader? analyzerLoader = null, CancellationToken ct = default)
    {
        var classified = ProjectClassifier.EnumerateProjects(solutionPath);

        if (filter is not null && filter.HasSeeds)
        {
            return await OpenFilteredAsync(solutionPath, classified, filter, analyzerLoader, ct).ConfigureAwait(false);
        }

        var legacyCount = classified.Count(p => p.Kind == ProjectClassifier.ProjectKind.Legacy);
        if (legacyCount > 0 && !OperatingSystem.IsWindows())
        {
            await Console.Error.WriteLineAsync(
                $"[roslyn-codelens] Detected {legacyCount} legacy non-SDK project(s) in {Path.GetFileName(solutionPath)}; loading SDK-style projects only.")
                .ConfigureAwait(false);
            return await OpenPerProjectAsync(solutionPath, classified, analyzerLoader, ct).ConfigureAwait(false);
        }

        await Console.Error.WriteLineAsync($"[roslyn-codelens] Loading solution: {Path.GetFileName(solutionPath)}").ConfigureAwait(false);

        // Re-open on a fresh workspace when the design-time build drops a project's
        // references under contention (a load is an independent draw). Keep the least
        // degraded attempt; if all attempts drop references, surface them rather than
        // returning a silently-degraded solution.
        var maxAttempts = GetLoadRetryCount() + 1;
        MSBuildWorkspace? bestWorkspace = null;
        Solution? bestSolution = null;
        IReadOnlyList<DegradedProject> bestDropped = Array.Empty<DegradedProject>();
        // Workspace failures are kept per attempt, so a project MSBuild could not load can report why and a message
        // from a discarded attempt cannot decide the fate of a project in the attempt that is returned.
        ConcurrentQueue<string> bestFailures = new();

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var workspace = MSBuildWorkspace.Create(SolutionProperties(solutionPath));
            var workspaceFailures = new ConcurrentQueue<string>();
            workspace.WorkspaceFailed += (_, e) =>
            {
                workspaceFailures.Enqueue(e.Diagnostic.Message);
                Console.Error.WriteLine($"[roslyn-codelens] Warning: {e.Diagnostic.Message}");
            };

            Solution? solution;
            try
            {
                await s_buildHostGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    solution = await RunWithTimeoutAsync<Solution>(
                        innerCt => workspace.OpenSolutionAsync(solutionPath, cancellationToken: innerCt),
                        GetOpenProjectTimeoutSec(),
                        ct).ConfigureAwait(false);
                }
                finally
                {
                    s_buildHostGate.Release();
                }
            }
            catch (Exception ex)
            {
                // Fallback: solution-level open threw (often a legacy project we did not classify, or
                // an SDK project with a broken import). Reuse per-project loading so we still surface
                // whatever can be loaded plus a list of what was skipped.
                workspace.Dispose();
                bestWorkspace?.Dispose();
                await Console.Error.WriteLineAsync(
                    $"[roslyn-codelens] Solution-level load failed ({ex.GetType().Name}: {ex.Message}); falling back to per-project loading.")
                    .ConfigureAwait(false);
                return await OpenPerProjectAsync(
                    solutionPath, classified, analyzerLoader, ct,
                    fallbackCause: $"the solution-level load failed with {ex.GetType().Name}").ConfigureAwait(false);
            }

            if (solution is null)
            {
                workspace.Dispose();
                bestWorkspace?.Dispose();
                await Console.Error.WriteLineAsync(
                    $"[roslyn-codelens] Solution-level load timed out; falling back to per-project loading.")
                    .ConfigureAwait(false);
                return await OpenPerProjectAsync(
                    solutionPath, classified, analyzerLoader, ct,
                    fallbackCause: "the solution-level load timed out").ConfigureAwait(false);
            }

            var dropped = FindDegradedProjects(solution);
            if (dropped.Count == 0)
            {
                bestWorkspace?.Dispose();
                if (analyzerLoader is not null)
                    solution = RemapSolutionAnalyzers(solution, analyzerLoader);
                return await WithAnalyzerSkewAsync(
                    RemoveUnloadedProjects(new SolutionOpen(solution, workspace, [], []), classified, workspaceFailures))
                    .ConfigureAwait(false);
            }

            // Degraded: retain the attempt with the fewest dropped projects.
            if (bestSolution is null || dropped.Count < bestDropped.Count)
            {
                bestWorkspace?.Dispose();
                bestWorkspace = workspace;
                bestSolution = solution;
                bestDropped = dropped;
                bestFailures = workspaceFailures;
            }
            else
            {
                workspace.Dispose();
            }

            var (retry, message) = AfterDegradedAttempt(dropped, bestDropped.Count, attempt, maxAttempts);
            await Console.Error.WriteLineAsync($"[roslyn-codelens] {message}").ConfigureAwait(false);
            if (!retry)
                break;
        }

        var finalSolution = analyzerLoader is not null
            ? RemapSolutionAnalyzers(bestSolution!, analyzerLoader)
            : bestSolution!;
        return await WithAnalyzerSkewAsync(
            RemoveUnloadedProjects(
                new SolutionOpen(finalSolution, bestWorkspace!, [], MessagesOf(bestDropped)),
                classified, bestFailures))
            .ConfigureAwait(false);
    }

    // The first workspace failure that names the project says what MSBuild is missing, for example a
    // targeting pack (MSB3644) or an import, so list_solutions shows the prerequisite.
    // A legacy project reaches the per-project path after an unfiltered Windows load only through a fallback;
    // telling that user to do an unfiltered load again would be wrong, so the reason names the fallback cause.
    internal static string LegacyFallbackReason(string fallbackCause) =>
        $"Legacy (non-SDK-style) project; it was not loaded because {fallbackCause}.";

    internal static string LegacyLoadFailureReason(string projectPath, IReadOnlyCollection<string> workspaceFailures)
    {
        const string Prefix = "MSBuild could not load the legacy non-SDK-style project";
        var cause = workspaceFailures.FirstOrDefault(
            message => NamesProject(message, projectPath));
        return cause is null ? Prefix + "." : $"{Prefix}: {cause}";
    }

    /// <summary>
    /// The properties MSBuild sets when it restores or builds a solution. A project can build its paths from them, so
    /// every load of a project of the solution, and the check of its restore output, must use the same ones.
    /// </summary>
    internal static Dictionary<string, string> SolutionProperties(string? solutionPath)
    {
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(solutionPath))
            return properties;

        var fullPath = Path.GetFullPath(solutionPath);
        // The directory of a solution in a file system root ends in the separator already.
        var directory = Path.GetDirectoryName(fullPath)!;
        properties["SolutionDir"] = Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar;
        properties["SolutionPath"] = fullPath;
        properties["SolutionFileName"] = Path.GetFileName(fullPath);
        properties["SolutionName"] = Path.GetFileNameWithoutExtension(fullPath);
        properties["SolutionExt"] = Path.GetExtension(fullPath);
        return properties;
    }

    // File systems differ in case sensitivity: on Linux two project files whose paths differ only in case are
    // different projects, so every path keyed map uses the comparer of the platform's file system. That of macOS ignores case by default.
    internal static StringComparer PathComparer { get; } =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>
    /// The documents of one file. <see cref="Solution.GetDocumentIdsWithFilePath"/> ignores case on every platform; on
    /// a case-sensitive one, Foo.cs and foo.cs are two files and must not receive each other's text.
    /// </summary>
    internal static List<DocumentId> DocumentIdsOfFile(Solution solution, string path)
    {
        var ids = new List<DocumentId>();
        foreach (var id in solution.GetDocumentIdsWithFilePath(path))
        {
            if (PathComparer.Equals(solution.GetDocument(id)?.FilePath, path))
                ids.Add(id);
        }
        return ids;
    }

    // A workspace failure names a project by its full path. A plain substring test would also match a project whose
    // path merely starts with this one, as Lib.csproj does in Lib.csproj.Legacy.csproj, so the path must not be
    // followed by more of a file name.
    internal static bool NamesProject(string message, string projectPath)
    {
        var from = 0;
        while (from <= message.Length - projectPath.Length)
        {
            var index = message.IndexOf(projectPath, from, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
                return false;
            var end = index + projectPath.Length;
            if (end == message.Length
                || !(char.IsLetterOrDigit(message[end]) || message[end] is '_' or '-'
                    || (message[end] == '.' && end + 1 < message.Length && char.IsLetterOrDigit(message[end + 1]))))
                return true;
            from = index + 1;
        }
        return false;
    }

    // Roslyn returns an empty project for one MSBuild could not evaluate; a loaded project has documents or an output path.
    internal static bool IsPlaceholder(Project project) =>
        project.OutputFilePath is null && project.DocumentIds.Count == 0;

    // MSBuild falls back to the runtime directory for the framework assemblies when the targeting pack is missing,
    // so the project keeps its references and only this workspace failure (MSB3644) says they are the wrong ones.
    // The text is MSBuild's own and can be localised; an unmatched message leaves the project loaded and its
    // failure is still reported as a load diagnostic.
    internal static string? FindMissingReferenceAssembliesFailure(string projectPath, IReadOnlyCollection<string> workspaceFailures) =>
        workspaceFailures.FirstOrDefault(message =>
            NamesProject(message, projectPath)
            && message.Contains("reference assemblies", StringComparison.OrdinalIgnoreCase)
            && message.Contains("were not found", StringComparison.OrdinalIgnoreCase));

    internal static string PlaceholderReason(ProjectClassifier.ClassifiedProject entry, IReadOnlyCollection<string> workspaceFailures)
    {
        if (entry.Kind == ProjectClassifier.ProjectKind.Legacy)
            return LegacyLoadFailureReason(entry.Path, workspaceFailures);

        var cause = workspaceFailures.FirstOrDefault(
            message => NamesProject(message, entry.Path));
        var reason = entry.Reason ?? "MSBuild could not evaluate the project and returned an empty placeholder.";
        return cause is null ? reason : $"{reason} {cause}";
    }

    internal static SolutionOpen RemoveUnloadedProjects(
        SolutionOpen open,
        IReadOnlyList<ProjectClassifier.ClassifiedProject> projects,
        IReadOnlyCollection<string> workspaceFailures)
    {
        if (projects.Count == 0)
            return open;

        var solution = open.Solution;
        var pathComparer = PathComparer;
        var projectsByPath = solution.Projects.ToLookup(p => p.FilePath, pathComparer);
        var skipped = new List<SkippedProject>();
        foreach (var entry in projects)
        {
            var loaded = projectsByPath[entry.Path].ToArray();
            // Roslyn may return an empty placeholder if MSBuild could not evaluate the project. This holds for
            // SDK-style projects too, for example after a broken import or an invalid condition.
            var placeholder = loaded.All(IsPlaceholder);
            // Roslyn's design-time build ignores missing imports and falls back to the runtime's framework assemblies
            // without a targeting pack, so a legacy project can keep its documents and references and still have
            // every framework type resolve against the wrong assemblies.
            var missingReferenceAssemblies = placeholder || entry.Kind != ProjectClassifier.ProjectKind.Legacy
                ? null
                : FindMissingReferenceAssembliesFailure(entry.Path, workspaceFailures);
            if (placeholder)
                skipped.Add(new SkippedProject(entry.Path, entry.Name, entry.Kind.ToString(), PlaceholderReason(entry, workspaceFailures)));
            else if (missingReferenceAssemblies is not null)
                skipped.Add(new SkippedProject(entry.Path, entry.Name, entry.Kind.ToString(),
                    $"The legacy non-SDK-style project loaded without the reference assemblies of its target framework. Install its targeting pack: {missingReferenceAssemblies}"));
        }

        foreach (var entry in skipped)
        {
            foreach (var project in projectsByPath[entry.Path])
                solution = solution.RemoveProject(project.Id);
        }

        // A legacy project that stayed in the solution can still have failed partly, for example an unresolved
        // reference; its workspace failures mark the load as degraded instead of passing unnoticed.
        var skippedPaths = skipped.Select(entry => entry.Path).ToHashSet(pathComparer);
        var keptLegacyPaths = projects
            .Where(entry => entry.Kind == ProjectClassifier.ProjectKind.Legacy && !skippedPaths.Contains(entry.Path))
            .Select(entry => entry.Path)
            .ToArray();
        var diagnostics = new List<string>(open.LoadDiagnostics);
        diagnostics.AddRange(workspaceFailures
            .Where(message => keptLegacyPaths.Any(path => NamesProject(message, path)))
            .Distinct(StringComparer.Ordinal));

        return open with { Solution = solution, Skipped = skipped.ToArray(), LoadDiagnostics = diagnostics };
    }

    private const string DroppedReferencesCause = "design-time build dropped references";

    private const int MaxNamedUnrestoredProjects = 10;

    /// <summary>A project that loaded without all its references: it is not restored, or it has none at all.</summary>
    internal sealed record DegradedProject(string Name, bool NotRestored);

    /// <summary>
    /// Whether to load again after an attempt that left <paramref name="dropped"/> projects degraded, and the line to
    /// log. A project without restore output misses its packages on every attempt, so when every degraded project
    /// lacks it, retrying cannot help.
    /// </summary>
    internal static (bool Retry, string Message) AfterDegradedAttempt(
        IReadOnlyList<DegradedProject> dropped, int bestDroppedCount, int attempt, int maxAttempts)
    {
        if (dropped.All(d => d.NotRestored))
            return (false, $"{dropped.Count} project(s) are not restored (no project.assets.json); run 'dotnet restore'. Not retrying.");

        return attempt < maxAttempts
            ? (true, $"{dropped.Count} project(s) loaded with dropped references; retrying ({attempt}/{maxAttempts - 1})...")
            : (false, $"Solution remained degraded after {maxAttempts} attempt(s); {bestDroppedCount} project(s) have unresolved references and will be reported.");
    }

    /// <summary>
    /// The load diagnostics: the cause, and what clears it. The projects that are not restored share one, because every
    /// lookup repeats the load diagnostics, a fresh clone has no restored project at all, and one restore clears them.
    /// </summary>
    internal static string[] MessagesOf(IReadOnlyList<DegradedProject> degraded)
    {
        var messages = new List<string>();
        var notRestored = degraded.Where(d => d.NotRestored).Select(d => d.Name).ToList();
        if (notRestored.Count > 0)
        {
            var more = notRestored.Count > MaxNamedUnrestoredProjects
                ? $" and {notRestored.Count - MaxNamedUnrestoredProjects} more"
                : "";
            messages.Add(
                $"{notRestored.Count} project(s) not restored (no project.assets.json), so any package references are missing: " +
                $"{string.Join(", ", notRestored.Take(MaxNamedUnrestoredProjects))}{more}. " +
                "Run 'dotnet restore', then rebuild_solution");
        }

        messages.AddRange(degraded.Where(d => !d.NotRestored)
            .Select(d => $"{d.Name}: no metadata references resolved ({DroppedReferencesCause})"));
        return messages.ToArray();
    }

    /// <summary>
    /// Whether a load diagnostic describes a reference drop that loading again may clear: one the design-time build
    /// dropped under contention, not a project without restore output or an analyzer version skew.
    /// </summary>
    internal static bool IsRetryable(string loadDiagnostic)
        => loadDiagnostic.EndsWith($"({DroppedReferencesCause})", StringComparison.Ordinal);

    /// <summary>
    /// Detects projects that loaded without all their references, for one of two causes. An SDK-style project without
    /// restore output (no <c>project.assets.json</c>) loses its package references on every attempt; it is reported
    /// whatever its reference count, because its framework references can still resolve from the targeting pack.
    /// Restore writes that file for a project without package references too. A legacy project may never have it, so it
    /// is exempt. Otherwise a source-bearing project with zero metadata references had them dropped by the design-time
    /// build under contention, which a retry may clear. (Partial drops in a restored project are not detectable this
    /// way; the concurrency gate is what keeps those rare.)
    /// </summary>
    internal static IReadOnlyList<DegradedProject> FindDegradedProjects(Solution solution)
    {
        List<DegradedProject>? degraded = null;
        var restoreOutput = new RestoreOutputLocator(solution.FilePath);
        var unrestoredPaths = new HashSet<string>(PathComparer);
        foreach (var project in solution.Projects)
        {
            // RemoveUnloadedProjects reports a placeholder as skipped.
            if (IsPlaceholder(project))
                continue;

            // Evaluating the project is the slow, exact answer, so it runs only when the usual places have no file.
            var notRestored = !HasRestoreOutput(project)
                && ProjectClassifier.IsSdkStyle(project.FilePath!)
                && restoreOutput.LacksAssetsFile(project.FilePath!);
            if (notRestored)
            {
                // A multi-targeted project is one Roslyn project per target framework, and one to restore.
                if (unrestoredPaths.Add(project.FilePath!))
                    (degraded ??= new List<DegradedProject>()).Add(new(Path.GetFileNameWithoutExtension(project.FilePath!), true));
            }
            else if (project.DocumentIds.Count > 0 && project.MetadataReferences.Count == 0)
            {
                (degraded ??= new List<DegradedProject>()).Add(new(project.Name, false));
            }
        }
        return (IReadOnlyList<DegradedProject>?)degraded ?? Array.Empty<DegradedProject>();
    }

    /// <summary>
    /// Whether the project's <c>project.assets.json</c> exists in one of the usual places. It is looked for in <c>obj</c> next to the project file
    /// and in the directories above the intermediate assembly, which also covers a custom
    /// <c>BaseIntermediateOutputPath</c> such as the artifacts layout. A project without a file path counts as
    /// restored: nothing proves otherwise.
    /// </summary>
    private static bool HasRestoreOutput(Project project)
    {
        if (string.IsNullOrEmpty(project.FilePath))
            return true;

        const string AssetsFile = "project.assets.json";
        var projectDirectory = Path.GetDirectoryName(project.FilePath)!;
        if (File.Exists(Path.Combine(projectDirectory, "obj", AssetsFile)))
            return true;

        var directory = Path.GetDirectoryName(project.CompilationOutputInfo.AssemblyPath ?? project.OutputFilePath);
        for (var depth = 0; depth < 5 && !string.IsNullOrEmpty(directory); depth++)
        {
            if (File.Exists(Path.Combine(directory, AssetsFile)))
                return true;
            directory = Path.GetDirectoryName(directory);
        }

        return false;
    }

    /// <summary>
    /// Appends analyzer/generator compiler-version skew to a load's diagnostics (issue #399).
    /// Kept out of <see cref="FindDegradedProjects"/> on purpose: dropped references
    /// are a contention artefact a retry can clear, whereas skew is deterministic — folding it
    /// into the retry predicate would buy nothing and cost two extra full solution loads.
    /// </summary>
    private static async Task<SolutionOpen> WithAnalyzerSkewAsync(SolutionOpen open)
    {
        var skew = AnalyzerCompilerVersionCheck.FindSkewedAnalyzers(open.Solution);
        if (skew.Count == 0)
            return open;

        foreach (var message in skew)
            await Console.Error.WriteLineAsync($"[roslyn-codelens] {message}").ConfigureAwait(false);

        var combined = new List<string>(open.LoadDiagnostics.Count + skew.Count);
        combined.AddRange(open.LoadDiagnostics);
        combined.AddRange(skew);
        return open with { LoadDiagnostics = combined };
    }

    private static Solution RemapSolutionAnalyzers(Solution solution, ShadowCopyAnalyzerAssemblyLoader loader)
    {
        foreach (var projectId in solution.ProjectIds)
        {
            var project = solution.GetProject(projectId)!;
            if (project.AnalyzerReferences.Count == 0)
                continue;
            var remapped = AnalyzerReferenceRemapper.Remap(project.AnalyzerReferences, loader);
            solution = solution.WithProjectAnalyzerReferences(projectId, remapped);
        }
        return solution;
    }

    private static async Task<SolutionOpen> OpenPerProjectAsync(
        string solutionPath,
        IReadOnlyList<ProjectClassifier.ClassifiedProject> classified,
        ShadowCopyAnalyzerAssemblyLoader? analyzerLoader,
        CancellationToken ct,
        string? fallbackCause = null)
    {
        var skipped = new List<SkippedProject>();

        // Non-SDK entries (legacy/missing/unknown) are never opened; report them
        // up front, exactly as the old sequential loader did.
        var targets = new List<ProjectClassifier.ClassifiedProject>(classified.Count);
        foreach (var entry in classified)
        {
            if (entry.Kind == ProjectClassifier.ProjectKind.SdkStyle)
            {
                targets.Add(entry);
            }
            else
            {
                var kind = entry.Kind.ToString();
                var reason = fallbackCause is not null && entry.Kind == ProjectClassifier.ProjectKind.Legacy
                    ? LegacyFallbackReason(fallbackCause)
                    : entry.Reason ?? "Unsupported project format.";
                await Console.Error.WriteLineAsync(
                    $"[roslyn-codelens] Skipping {kind} project {entry.Name}: {reason}").ConfigureAwait(false);
                skipped.Add(new SkippedProject(entry.Path, entry.Name, kind, reason));
            }
        }

        if (targets.Count == 0)
        {
            return new SolutionOpen(new AdhocWorkspace().CurrentSolution, new AdhocWorkspace(), skipped, []);
        }

        // On-disk ProjectReference graph, restricted to the target set. Used both
        // to order roots-first (so a few big transitive opens populate the cache
        // and the leaves are skipped before they are scheduled) and to re-wire
        // references after re-stitch. Reuses the same lightweight XML reader and
        // separator normalisation as the filter feature, so it is cross-platform.
        var targetPaths = new HashSet<string>(targets.Select(t => t.Path), PathComparer);
        // Keep the first entry per path, as the capture below does, so a duplicate entry cannot throw.
        var targetsByPath = new Dictionary<string, ProjectClassifier.ClassifiedProject>(PathComparer);
        foreach (var t in targets)
            targetsByPath.TryAdd(t.Path, t);
        var graph = new Dictionary<string, IReadOnlyList<string>>(PathComparer);
        foreach (var t in targets)
        {
            var refs = new List<string>();
            foreach (var refPath in ProjectGraphReader.ReadProjectReferences(t.Path))
                if (targetPaths.Contains(refPath))
                    refs.Add(refPath);
            graph[t.Path] = refs;
        }

        var ordered = OrderRootsFirst(targets, graph);

        // path -> detached ProjectInfo (text materialised in-memory, ProjectReferences
        // stripped). Keep-first wins: a project pulled in transitively by an earlier
        // worker is captured once and not re-opened standalone.
        var captured = new ConcurrentDictionary<string, ProjectInfo>(PathComparer);
        var failures = new ConcurrentDictionary<string, SkippedProject>(PathComparer);

        var degree = GetLoadParallelism();
        var timeoutSec = GetOpenProjectTimeoutSec();
        var solutionProperties = SolutionProperties(solutionPath);
        using var gate = new SemaphoreSlim(degree);
        var loadedCount = 0;

        var tasks = new List<Task>(ordered.Count);
        foreach (var entry in ordered)
        {
            if (captured.ContainsKey(entry.Path))
                continue;

            await gate.WaitAsync(ct).ConfigureAwait(false);
            tasks.Add(Task.Run(async () =>
            {
                try
                {
                    // Re-check after acquiring the gate: an in-flight worker may have
                    // captured this project transitively while we were queued.
                    if (captured.ContainsKey(entry.Path))
                        return;

                    var index = Interlocked.Increment(ref loadedCount);
                    await Console.Error.WriteLineAsync(
                        $"[roslyn-codelens] Loading {index}/{targets.Count}: {entry.Name}").ConfigureAwait(false);

                    using var ws = MSBuildWorkspace.Create(solutionProperties);
                    var workerFailures = new ConcurrentQueue<string>();
                    ws.WorkspaceFailed += (_, e) =>
                    {
                        workerFailures.Enqueue(e.Diagnostic.Message);
                        Console.Error.WriteLine($"[roslyn-codelens] Warning: {e.Diagnostic.Message}");
                    };

                    Project? loaded;
                    try
                    {
                        // Bound concurrent design-time builds across all in-flight loads so
                        // independent workers/loads don't oversubscribe the BuildHost and
                        // drop references.
                        await s_buildHostGate.WaitAsync(ct).ConfigureAwait(false);
                        try
                        {
                            loaded = await RunWithTimeoutAsync<Project>(
                                innerCt => ws.OpenProjectAsync(entry.Path, cancellationToken: innerCt),
                                timeoutSec,
                                ct).ConfigureAwait(false);
                        }
                        finally
                        {
                            s_buildHostGate.Release();
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        await Console.Error.WriteLineAsync(
                            $"[roslyn-codelens] Skipping project {entry.Name}: {ex.GetType().Name}: {ex.Message}").ConfigureAwait(false);
                        failures[entry.Path] = new SkippedProject(entry.Path, entry.Name, "Failed",
                            $"{ex.GetType().Name}: {ex.Message}");
                        return;
                    }

                    if (loaded is null)
                    {
                        await Console.Error.WriteLineAsync(
                            $"[roslyn-codelens] Timeout loading project {entry.Name} (exceeded {timeoutSec}s).").ConfigureAwait(false);
                        failures[entry.Path] = new SkippedProject(entry.Path, entry.Name, "Timeout",
                            $"Project load exceeded {timeoutSec}s. " +
                            $"Set ROSLYN_CODELENS_OPEN_PROJECT_TIMEOUT_SECONDS to override.");
                        return;
                    }

                    // Capture this project plus every in-set project the workspace
                    // pulled in transitively, detaching each into a workspace-free
                    // ProjectInfo before the worker workspace is disposed.
                    foreach (var p in ws.CurrentSolution.Projects)
                    {
                        if (p.FilePath is null || !targetPaths.Contains(p.FilePath))
                            continue;
                        if (captured.ContainsKey(p.FilePath))
                            continue;
                        // An empty placeholder means MSBuild could not evaluate the project; report it instead of
                        // keeping an empty project in the solution.
                        if (IsPlaceholder(p))
                        {
                            var target = targetsByPath[p.FilePath];
                            failures.TryAdd(p.FilePath, new SkippedProject(target.Path, target.Name,
                                target.Kind.ToString(), PlaceholderReason(target, workerFailures)));
                            continue;
                        }
                        var info = await ToDetachedInfoAsync(p, analyzerLoader).ConfigureAwait(false);
                        captured.TryAdd(p.FilePath, info);
                    }
                }
                finally
                {
                    gate.Release();
                }
            }, ct));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);

        // Re-stitch: rebuild every captured project into a single AdhocWorkspace,
        // re-wiring ProjectReferences from the on-disk graph (their original ids
        // were local to each worker workspace and are meaningless now).
        var idByPath = new Dictionary<string, ProjectId>(PathComparer);
        foreach (var (path, info) in captured)
            idByPath[path] = info.Id;

        // In the order of the solution file: the workers finish in any order.
        var finalInfos = new List<ProjectInfo>(captured.Count);
        foreach (var path in targets.Select(t => t.Path).Distinct(PathComparer))
        {
            if (!captured.TryGetValue(path, out var info))
                continue;

            var projectRefs = new List<ProjectReference>();
            foreach (var refPath in graph[path])
                if (idByPath.TryGetValue(refPath, out var refId))
                    projectRefs.Add(new ProjectReference(refId));
            finalInfos.Add(info.WithProjectReferences(projectRefs));
        }

        // Any target SDK project that is neither captured nor already recorded as a
        // failure could not be loaded — surface it through the same skip channel.
        foreach (var t in targets)
        {
            if (captured.ContainsKey(t.Path))
                continue;
            skipped.Add(failures.TryGetValue(t.Path, out var f)
                ? f
                : new SkippedProject(t.Path, t.Name, "Failed", "Project could not be loaded."));
        }

        var workspace = new AdhocWorkspace();
        var solutionInfo = SolutionInfo.Create(
            SolutionId.CreateNewId(), VersionStamp.Create(), solutionPath, finalInfos);
        workspace.AddSolution(solutionInfo);

        var dropped = MessagesOf(FindDegradedProjects(workspace.CurrentSolution));
        return await WithAnalyzerSkewAsync(
            new SolutionOpen(workspace.CurrentSolution, workspace, skipped, dropped)).ConfigureAwait(false);
    }

    /// <summary>
    /// Orders target projects by descending transitive in-set dependency count, so
    /// dependency roots open first. Their transitive loads populate the capture
    /// cache, letting leaf projects be skipped before they are ever scheduled.
    /// Ordering affects only efficiency, never correctness (keep-first dedup).
    /// </summary>
    private static List<ProjectClassifier.ClassifiedProject> OrderRootsFirst(
        IReadOnlyList<ProjectClassifier.ClassifiedProject> targets,
        IReadOnlyDictionary<string, IReadOnlyList<string>> graph)
    {
        int ClosureSize(string path)
        {
            var seen = new HashSet<string>(PathComparer);
            var stack = new Stack<string>();
            stack.Push(path);
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                if (!graph.TryGetValue(cur, out var refs))
                    continue;
                foreach (var r in refs)
                    if (seen.Add(r))
                        stack.Push(r);
            }
            return seen.Count;
        }

        return targets
            .OrderByDescending(t => ClosureSize(t.Path))
            .ThenBy(t => t.Name, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Detaches a workspace-loaded <see cref="Project"/> into a self-contained
    /// <see cref="ProjectInfo"/> with document text materialised in memory and all
    /// ProjectReferences stripped, so it survives disposal of its source workspace
    /// and can be re-stitched into a fresh workspace. The project keeps its own
    /// (globally-unique) id and document ids.
    /// </summary>
    internal static async Task<ProjectInfo> ToDetachedInfoAsync(Project project, ShadowCopyAnalyzerAssemblyLoader? loader)
    {
        var documents = new List<DocumentInfo>();
        foreach (var d in project.Documents)
            documents.Add(await ToDocumentInfoAsync(d, d.SourceCodeKind).ConfigureAwait(false));

        var additional = new List<DocumentInfo>();
        foreach (var d in project.AdditionalDocuments)
            additional.Add(await ToDocumentInfoAsync(d, SourceCodeKind.Regular).ConfigureAwait(false));

        var analyzerConfig = new List<DocumentInfo>();
        foreach (var d in project.AnalyzerConfigDocuments)
            analyzerConfig.Add(await ToDocumentInfoAsync(d, SourceCodeKind.Regular).ConfigureAwait(false));

        return ProjectInfo.Create(
                project.Id,
                VersionStamp.Create(),
                project.Name,
                project.AssemblyName,
                project.Language,
                filePath: project.FilePath,
                outputFilePath: project.OutputFilePath,
                compilationOptions: project.CompilationOptions,
                parseOptions: project.ParseOptions,
                documents: documents,
                projectReferences: Array.Empty<ProjectReference>(),
                metadataReferences: project.MetadataReferences,
                analyzerReferences: loader is null
                    ? project.AnalyzerReferences
                    : AnalyzerReferenceRemapper.Remap(project.AnalyzerReferences, loader),
                additionalDocuments: additional)
            .WithAnalyzerConfigDocuments(analyzerConfig)
            .WithDefaultNamespace(project.DefaultNamespace)
            // The intermediate assembly path locates project.assets.json outside obj, as in the artifacts layout.
            .WithCompilationOutputInfo(project.CompilationOutputInfo);
    }

    private static async Task<DocumentInfo> ToDocumentInfoAsync(TextDocument document, SourceCodeKind kind)
    {
        var text = await document.GetTextAsync().ConfigureAwait(false);
        var loader = TextLoader.From(
            TextAndVersion.Create(text, VersionStamp.Create(), document.FilePath ?? document.Name));

        return DocumentInfo.Create(
            document.Id,
            document.Name,
            folders: document.Folders,
            sourceCodeKind: kind,
            loader: loader,
            filePath: document.FilePath);
    }

    private static async Task<SolutionOpen> OpenFilteredAsync(
        string solutionPath,
        IReadOnlyList<ProjectClassifier.ClassifiedProject> classified,
        ProjectFilter filter,
        ShadowCopyAnalyzerAssemblyLoader? analyzerLoader,
        CancellationToken ct)
    {
        // Build a name -> referenced-project-names graph. References are read as
        // absolute paths and resolved back to project names via the classified set,
        // so only references that point at projects in this solution form edges.
        var nameByPath = new Dictionary<string, string>(PathComparer);
        foreach (var entry in classified)
            nameByPath[entry.Path] = entry.Name;

        var graph = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var entry in classified)
        {
            if (entry.Kind != ProjectClassifier.ProjectKind.SdkStyle)
            {
                graph[entry.Name] = Array.Empty<string>();
                continue;
            }

            var refPaths = ProjectGraphReader.ReadProjectReferences(entry.Path);
            var refNames = new List<string>(refPaths.Count);
            foreach (var refPath in refPaths)
            {
                if (nameByPath.TryGetValue(refPath, out var refName))
                    refNames.Add(refName);
            }
            graph[entry.Name] = refNames;
        }

        // May throw InvalidOperationException for empty seeds / unknown roots /
        // invalid globs; callers surface that as a load error.
        var closure = ProjectClosure.Compute(filter, classified.Select(p => p.Name), graph);

        await Console.Error.WriteLineAsync(
            $"[roslyn-codelens] Loading {closure.Loaded.Count}/{classified.Count} project(s) from {Path.GetFileName(solutionPath)} (filtered).")
            .ConfigureAwait(false);

        // Projects excluded by the filter are reported up front; the remaining
        // (in-closure) projects are loaded per-project, reusing the exact same
        // loading/timeout/skip logic as the unfiltered fallback path.
        var inClosure = new List<ProjectClassifier.ClassifiedProject>(closure.Loaded.Count);
        var filteredOut = new List<SkippedProject>();
        foreach (var entry in classified)
        {
            if (closure.Loaded.Contains(entry.Name))
                inClosure.Add(entry);
            else
                filteredOut.Add(new SkippedProject(entry.Path, entry.Name, "FilteredOut",
                    "Excluded by load_solution filter."));
        }

        var open = await OpenPerProjectAsync(solutionPath, inClosure, analyzerLoader, ct).ConfigureAwait(false);

        var skipped = new List<SkippedProject>(filteredOut.Count + open.Skipped.Count);
        skipped.AddRange(filteredOut);
        skipped.AddRange(open.Skipped);

        return open with { Skipped = skipped };
    }

    public async Task<ConcurrentDictionary<ProjectId, Compilation>> CompileAllParallelAsync(Solution solution)
    {
        var compilations = new ConcurrentDictionary<ProjectId, Compilation>();
        var levels = GetCompilationLevels(solution);
        var totalProjects = levels.Sum(l => l.Count);
        var compiled = 0;

#pragma warning disable ZA0601 // async method; Select in loop is required for parallel task projection
        foreach (var level in levels)
        {
            var tasks = level.Select(async project =>
            {
                var index = Interlocked.Increment(ref compiled);
                await Console.Error.WriteLineAsync(
                    $"[roslyn-codelens] Compiling project {index}/{totalProjects}: {project.Name}").ConfigureAwait(false);

                var compilation = await project.GetCompilationAsync().ConfigureAwait(false);
                if (compilation != null)
                {
                    compilations[project.Id] = compilation;
                }
            });

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
#pragma warning restore ZA0601

        return compilations;
    }

    public async Task<LoadedSolution> LoadAsync(string solutionPath)
    {
        var open = await OpenAsync(solutionPath).ConfigureAwait(false);
        var compilations = await CompileAllParallelAsync(open.Solution).ConfigureAwait(false);

        await Console.Error.WriteLineAsync(
            $"[roslyn-codelens] Ready. {compilations.Count} projects compiled, {open.Skipped.Count} skipped, {open.LoadDiagnostics.Count} degraded.").ConfigureAwait(false);

        return new LoadedSolution
        {
            Solution = open.Solution,
            Compilations = compilations,
            SkippedProjects = open.Skipped,
            LoadDiagnostics = open.LoadDiagnostics
        };
    }

    public static string? FindSolutionFile(string startDirectory)
    {
        var dir = new DirectoryInfo(startDirectory);
        while (dir != null)
        {
            FileInfo? shortest = null;
            foreach (var f in dir.GetFiles("*.sln"))
            {
                if (shortest == null || f.FullName.Length < shortest.FullName.Length)
                    shortest = f;
            }
            foreach (var f in dir.GetFiles("*.slnx"))
            {
                if (shortest == null || f.FullName.Length < shortest.FullName.Length)
                    shortest = f;
            }
            if (shortest != null)
                return shortest.FullName;
            dir = dir.Parent;
        }
        return null;
    }

    /// <summary>
    /// Returns projects grouped by dependency level (leaves first).
    /// Level 0 = no project dependencies, Level 1 = depends only on level 0, etc.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<Project>> GetCompilationLevels(Solution solution)
    {
        var projects = solution.Projects.ToList();
        var projectIds = new HashSet<ProjectId>(projects.Select(p => p.Id));
        var assigned = new Dictionary<ProjectId, int>();
        var visiting = new HashSet<ProjectId>();

        int GetLevel(Project project)
        {
            if (assigned.TryGetValue(project.Id, out var cached))
                return cached;

            if (!visiting.Add(project.Id))
                return 0;

            var maxDep = -1;
            foreach (var dep in project.ProjectReferences)
            {
                if (!projectIds.Contains(dep.ProjectId))
                    continue;
                var depProject = solution.GetProject(dep.ProjectId);
                if (depProject != null)
                    maxDep = Math.Max(maxDep, GetLevel(depProject));
            }

            var level = maxDep + 1;
            assigned[project.Id] = level;
            visiting.Remove(project.Id);
            return level;
        }

        foreach (ref readonly var project in CollectionsMarshal.AsSpan(projects))
            GetLevel(project);

        if (assigned.Count == 0)
            return [];

        var maxLevel = assigned.Values.Max();
        var levels = new List<List<Project>>(maxLevel + 1);
        for (var i = 0; i <= maxLevel; i++)
            levels.Add(new List<Project>());

        foreach (ref readonly var project in CollectionsMarshal.AsSpan(projects))
            levels[assigned[project.Id]].Add(project);

        return levels;
    }
}
