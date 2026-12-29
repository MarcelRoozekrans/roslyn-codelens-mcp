using System.ComponentModel;
using ModelContextProtocol.Server;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Tools;

[McpServerToolType]
public static class SearchSymbolsTool
{
    private const int DefaultLimit = 200;

    [McpServerTool(Name = "search_symbols", ReadOnly = true),
     Description("Search for types, methods, properties, and fields by name (case-insensitive substring match). " +
                 "Returns an envelope with items sorted by match quality (exact → prefix → substring), " +
                 "totalCount, truncated, limit (default 200), and a byKind summary, plus `unreliable` when the solution " +
                 "loaded degraded or its last reload failed, and results may be incomplete or out of date.")]
    public static ToolListResult<SymbolLocation> Execute(
        MultiSolutionManager manager,
        [Description("Search query (substring match against symbol names)")] string query,
        [Description("Maximum number of items to return (default: 200). Items are sorted by match quality.")]
            int? limit = null,
        [Description(SolutionArgument.Description)] string? solution = null)
    {
        var sm = manager.Resolve(solution);
        var context = sm.EnsureLoaded();
        var sorted = SearchSymbolsLogic.Execute(context.Resolver, context.Metadata, query);
        var summary = BuildSummary(sorted, context.Loaded.LoadDiagnostics);
        return ToolListResult.Create(sorted, limit ?? DefaultLimit, summary);
    }

    internal static object BuildSummary(
        IReadOnlyList<SymbolLocation> items, IReadOnlyList<string>? loadDiagnostics = null)
    {
        var byKind = items
            .GroupBy(s => s.Type, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        return DegradedLoadNotice.ForLookup(loadDiagnostics ?? []) is { } unreliable
            ? new { byKind, unreliable }
            : new { byKind };
    }
}
