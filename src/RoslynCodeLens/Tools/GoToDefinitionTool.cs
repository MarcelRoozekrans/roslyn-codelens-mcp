using System.ComponentModel;
using ModelContextProtocol.Server;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Tools;

[McpServerToolType]
public static class GoToDefinitionTool
{
    private const int DefaultLimit = 50;

    [McpServerTool(Name = "go_to_definition", ReadOnly = true),
     Description("Find the source file and line where a symbol is defined. " +
                 "Returns an envelope with items, totalCount, truncated, limit, and a summary that is null unless the solution " +
                 "loaded degraded or its last reload failed: then it has `unreliable`, and results may be incomplete or out of date.")]
    public static ToolListResult<SymbolLocation> Execute(
        MultiSolutionManager manager,
        [Description("Symbol name: simple type (MyClass), fully qualified (Namespace.MyClass), or member (MyClass.DoWork)")] string symbol,
        [Description("Maximum number of items to return (default: 50). Items are sorted by file, then line.")]
            int? limit = null,
        [Description(SolutionArgument.Description)] string? solution = null)
    {
        var sm = manager.Resolve(solution);
        var context = sm.EnsureLoaded();
        var raw = GoToDefinitionLogic.Execute(context.Resolver, context.Metadata, symbol);

        var sorted = Sort(raw);
        var summary = DegradedLoadNotice.ForLookup(context.Loaded.LoadDiagnostics) is { } unreliable
            ? new { unreliable }
            : null;
        return ToolListResult.Create(sorted, limit ?? DefaultLimit, summary);
    }

    internal static IReadOnlyList<SymbolLocation> Sort(IReadOnlyList<SymbolLocation> items)
        => items
            .OrderBy(s => s.File, StringComparer.Ordinal)
            .ThenBy(s => s.Line)
            .ToList();
}
