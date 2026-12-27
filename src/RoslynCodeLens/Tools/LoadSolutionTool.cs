using System.ComponentModel;
using ModelContextProtocol.Server;
using RoslynCodeLens.BackgroundTasks;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Tools;

[McpServerToolType]
public static class LoadSolutionTool
{
    [McpServerTool(Name = "load_solution", ReadOnly = false),
     Description("Load a .sln/.slnx solution at runtime and make it the active solution. " +
                 "Both `include` and `rootProjects` match against the project FILE NAME without " +
                 "extension (the .csproj/.vbproj base name), NOT the assembly name. " +
                 "Pass `include` (case-insensitive glob array, supporting only `*` and `?` " +
                 "wildcards — character classes like `[...]` are NOT supported) or `rootProjects` " +
                 "(EXACT, case-sensitive file names) to load only a subset; the loader walks ProjectReference " +
                 "transitively from those seeds to keep the workspace semantically complete. " +
                 "A filter that matches NO project is an ERROR (the call fails) — it does NOT " +
                 "silently fall back to a full load; if unsure of exact names, do a no-filter load " +
                 "first and call list_solutions to discover them. If the same `path` is already loaded, " +
                 "providing a filter replaces it: the loaded solution keeps answering until the new load is ready, and stays when that " +
                 "load fails. Both are in memory meanwhile. " +
                 "If you pass no filter for a solution that is already loaded, it simply activates it (~instant), with the filter it " +
                 "was loaded with; rebuild_solution keeps that filter too. To get the whole solution, pass `wholeSolution: true`. " +
                 "Loads of the same `path` run one after another in the order they were called, so the later call stays loaded; " +
                 "a call that only activates does not wait. " +
                 "New solutions take ~3 seconds to load and compile. " +
                 "For very large solutions (hundreds of projects) that take minutes to open, pass " +
                 "`background: true` to return a taskId immediately instead of blocking; wait on it with " +
                 "get_task_status and waitSeconds until it succeeds (its result carries the loaded/skipped counts). " +
                 "Unless `activate` is false, the new solution only becomes active once the background load finishes, so other " +
                 "tools keep working against the current solution meanwhile. " +
                 "Pass `activate: false` to load without switching the active solution for other callers.")]
    public static async Task<object> Execute(
        MultiSolutionManager manager,
        BackgroundTaskStore store,
        [Description("Full path to the .sln or .slnx file to load")] string path,
        [Description("Optional case-insensitive glob patterns against project file name without extension (e.g. 'MyApp.*')")] string[]? include = null,
        [Description("Optional exact project file names without extension; both arrays act as seeds for a transitive ProjectReference closure")] string[]? rootProjects = null,
        [Description("If true, load on a background task and return a taskId immediately (wait with get_task_status and waitSeconds) instead of blocking until the solution is ready. Default false.")] bool background = false,
        [Description("If false, load without changing the active solution for other callers; pass the returned path as `solution` on later calls. Default true. When no solution is active, it becomes active anyway.")] bool activate = true,
        [Description("If true, load every project, also when the solution is already loaded with a filter. Cannot be combined with include or rootProjects. Default false.")] bool wholeSolution = false)
    {
        // Validate up front in both modes so a bad path fails fast rather than
        // surfacing only when the caller polls the background task.
        if (!File.Exists(path))
            throw new FileNotFoundException($"Solution file not found: {path}");

        ProjectFilter? filter = (include?.Length > 0 || rootProjects?.Length > 0)
            ? new ProjectFilter(include ?? Array.Empty<string>(), rootProjects ?? Array.Empty<string>())
            : null;

        if (wholeSolution && filter is not null)
            throw new McpToolException(
                ToolErrorCode.InvalidArgument,
                "wholeSolution loads every project, so it cannot be combined with include or rootProjects.");

        // Called now also in the background, because this fixes its place among the loads of the same path.
        var load = manager.LoadSolutionAsync(path, filter, activate, wholeSolution);

        if (background)
            return store.Start("load_solution", async _ => await DescribeForTaskAsync(load).ConfigureAwait(false));

        // Read the result from what this call loaded, not from the active solution or by its path: with
        // activate: false, or a concurrent switch or load by another caller, those differ. Read it once: each read
        // retries a reload that keeps failing (#798).
        var (normalised, loadedManager) = await load.ConfigureAwait(false);
        var loadedSolution = loadedManager.GetLoadedSolution();
        var skipped = loadedSolution.SkippedProjects;
        var degraded = loadedSolution.LoadDiagnostics;
        var loadedCount = loadedSolution.Solution.ProjectIds.Count;

        var degradedNote = DegradedNote(degraded);
        degradedNote += MultiSolutionManager.DescribeWatchFailure(loadedManager) is { } watchWarning ? $" ⚠ {watchWarning}" : "";

        if (skipped.Count == 0)
            return $"Loaded {loadedCount} project(s) from: {normalised}.{degradedNote}";

        var summary = string.Join(", ", skipped.Take(10).Select(s => $"{s.Name} ({s.Kind})"));
        var ellipsis = skipped.Count > 10 ? $" and {skipped.Count - 10} more" : "";
        return $"Loaded {loadedCount} project(s) from: {normalised}; skipped {skipped.Count}: {summary}{ellipsis}. " +
               $"Call list_solutions for per-project reason details.{degradedNote}";
    }

    private static async Task<object?> DescribeForTaskAsync(Task<(string Path, SolutionManager Solution)> load)
    {
        var (loadedPath, solution) = await load.ConfigureAwait(false);
        // Read once: each read retries a reload that keeps failing (#798).
        var loaded = solution.GetLoadedSolution();
        var skippedProjects = loaded.SkippedProjects;
        var degraded = loaded.LoadDiagnostics;
        var projectCount = loaded.Solution.ProjectIds.Count;
        return new
        {
            path = loadedPath,
            loadedProjects = projectCount,
            skippedProjects = skippedProjects.Count,
            skipped = skippedProjects
                .Take(10)
                .Select(s => new { s.Name, s.Kind, s.Reason })
                .ToArray(),
            loadDiagnosticCount = degraded.Count,
            degraded = degraded.Take(10).ToArray(),
            fileWatchWarning = MultiSolutionManager.DescribeWatchFailure(solution),
        };
    }

    /// <summary>
    /// The warning for a degraded load, or an empty string. A degraded load means a project opened with unresolved
    /// references: it is not restored, or MSBuildWorkspace dropped them under contention, so results from those projects
    /// may be incomplete. A failed reload of a solution that is already loaded is listed too. A retry is suggested only for the cause a retry can clear; each diagnostic names its own fix.
    /// </summary>
    internal static string DegradedNote(IReadOnlyList<string> degraded)
    {
        if (degraded.Count == 0)
            return "";

        var retryHint = degraded.Any(SolutionLoader.IsRetryable) ? " Run rebuild_solution to re-attempt the load." : "";
        return $" ⚠ {degraded.Count} load diagnostic(s), so results may be incomplete or out of date: " +
               $"{string.Join("; ", degraded.Take(5))}{(degraded.Count > 5 ? " …" : "")}.{retryHint}";
    }
}
