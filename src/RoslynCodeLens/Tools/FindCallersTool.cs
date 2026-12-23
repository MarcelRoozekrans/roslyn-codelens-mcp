using System.ComponentModel;
using ModelContextProtocol.Server;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Tools;

[McpServerToolType]
public static class FindCallersTool
{
    private const int DefaultLimit = 500;

    [McpServerTool(Name = "find_callers"),
     Description("Find every call site for a method or constructor. For a constructor pass `Type.Type` (or " +
                 "`Type..ctor`): creation sites of every overload are returned, target-typed `new(...)` included. " +
                 "Returns an envelope with items, totalCount, truncated, limit, and a summary with byProject and " +
                 "status: `ok`, or `notFound` when the name resolves to no method (unlike `ok` with no items). The summary " +
                 "adds `unreliable` when the solution loaded degraded or its last reload failed, and results may be incomplete or out of date.")]
    public static ToolListResult<CallerInfo> Execute(
        MultiSolutionManager manager,
        [Description("Method name as Type.Method, or Type.Type for a constructor (simple or fully qualified)")] string symbol,
        [Description("Maximum number of items to return (default: 500). Items are sorted by file, then line.")]
            int? limit = null,
        [Description(SolutionArgument.Description)] string? solution = null)
    {
        var sm = manager.Resolve(solution);
        sm.EnsureLoaded();
        var context = sm.GetAnalysisContext();
        var result = FindCallersLogic.Execute(context.Loaded, context.Resolver, context.Metadata, symbol);
        return BuildResult(result, limit ?? DefaultLimit, context.Loaded.LoadDiagnostics);
    }

    internal static ToolListResult<CallerInfo> BuildResult(
        FindCallersResult result, int limit, IReadOnlyList<string>? loadDiagnostics = null)
        => ToolListResult.Create(Sort(result.Callers), limit, BuildSummary(result, loadDiagnostics));

    internal static IReadOnlyList<CallerInfo> Sort(IReadOnlyList<CallerInfo> items)
        => items
            .OrderBy(c => c.File, StringComparer.Ordinal)
            .ThenBy(c => c.Line)
            .ToList();

    /// <summary>
    /// Counts by project, the status, and an <c>unreliable</c> block when the solution loaded degraded
    /// (<see cref="DegradedLoadNotice"/>).
    /// </summary>
    internal static object BuildSummary(FindCallersResult result, IReadOnlyList<string>? loadDiagnostics = null)
    {
        var status = result.Found ? "ok" : "notFound";
        var byProject = result.Callers
            .GroupBy(c => c.Project, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        return DegradedLoadNotice.ForLookup(loadDiagnostics ?? []) is { } unreliable
            ? new { status, byProject, unreliable }
            : new { status, byProject };
    }
}
