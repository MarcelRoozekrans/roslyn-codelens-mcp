using System.ComponentModel;
using ModelContextProtocol.Server;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Tools;

[McpServerToolType]
public static class ListSolutionsTool
{
    private const int DefaultLimit = 50;

    [McpServerTool(Name = "list_solutions", ReadOnly = true),
     Description("List all solutions loaded by this server, showing which one is currently active. " +
                 "Each entry includes any projects that were skipped during load (e.g. legacy non-SDK-style projects), " +
                 "with the kind and reason for each skip. " +
                 "fileWatchWarning is set when the server cannot watch all of that solution's files, so edits on disk may " +
                 "not be picked up until rebuild_solution is called. " +
                 "loadDiagnostics is set when the solution loaded degraded, such as a project that is not restored, or its last reload failed, so " +
                 "lookups in it may be incomplete; each entry names the cause and the fix. " +
                 "Returns an envelope with items sorted by solution path, totalCount, truncated, and limit (default 50).")]
    public static ToolListResult<SolutionInfo> Execute(
        MultiSolutionManager manager,
        [Description("Maximum number of items to return (default: 50). Items are sorted by solution path.")]
            int? limit = null)
    {
        var raw = manager.ListSolutions();
        var sorted = Sort(raw);
        return ToolListResult.Create(sorted, limit ?? DefaultLimit);
    }

    internal static IReadOnlyList<SolutionInfo> Sort(IReadOnlyList<SolutionInfo> items)
        => items
            .OrderBy(s => s.Path, StringComparer.Ordinal)
            .ToList();
}
