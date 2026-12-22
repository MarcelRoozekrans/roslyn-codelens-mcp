using System.ComponentModel;
using ModelContextProtocol.Server;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Tools;

[McpServerToolType]
public static class FindImplementationsTool
{
    private const int DefaultLimit = 200;

    [McpServerTool(Name = "find_implementations"),
     Description("Find all classes/structs implementing an interface or extending a class. " +
                 "Returns an envelope with items, totalCount, truncated, limit, and a summary with status: `ok`, " +
                 "or `notFound` when the name resolves to no type (unlike `ok` with no items), plus `unreliable` when " +
                 "the solution loaded degraded or its last reload failed, and results may be incomplete or out of date.")]
    public static ToolListResult<SymbolLocation> Execute(
        MultiSolutionManager manager,
        [Description("Type name (simple or fully qualified)")] string symbol,
        [Description("Maximum number of items to return (default: 200). Items are sorted by file, then line.")]
            int? limit = null,
        [Description(SolutionArgument.Description)] string? solution = null)
    {
        var sm = manager.Resolve(solution);
        sm.EnsureLoaded();
        var context = sm.GetAnalysisContext();
        var result = FindImplementationsLogic.Execute(context.Loaded, context.Resolver, context.Metadata, symbol);
        return BuildResult(result, limit ?? DefaultLimit, context.Loaded.LoadDiagnostics);
    }

    /// <summary>
    /// The sorted envelope, with the status and an <c>unreliable</c> block when the solution loaded degraded
    /// (<see cref="DegradedLoadNotice"/>) in its summary.
    /// </summary>
    internal static ToolListResult<SymbolLocation> BuildResult(
        FindImplementationsResult result, int limit, IReadOnlyList<string>? loadDiagnostics = null)
    {
        var status = result.Found ? "ok" : "notFound";
        object summary = DegradedLoadNotice.ForLookup(loadDiagnostics ?? []) is { } unreliable
            ? new { status, unreliable }
            : new { status };
        return ToolListResult.Create(Sort(result.Implementations), limit, summary);
    }

    internal static IReadOnlyList<SymbolLocation> Sort(IReadOnlyList<SymbolLocation> items)
        => items
            .OrderBy(s => s.File, StringComparer.Ordinal)
            .ThenBy(s => s.Line)
            .ToList();
}
