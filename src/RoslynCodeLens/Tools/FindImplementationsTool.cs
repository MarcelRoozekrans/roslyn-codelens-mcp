using System.ComponentModel;
using ModelContextProtocol.Server;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Tools;

[McpServerToolType]
public static class FindImplementationsTool
{
    private const int DefaultLimit = 200;

    [McpServerTool(Name = "find_implementations", ReadOnly = true),
     Description("Find all classes/structs implementing an interface or extending a class, or, for a member name such as " +
                 "`IWorker.Run`, the members that implement or override it, explicit implementations included. " +
                 "Returns an envelope with items, totalCount, truncated, limit, and a summary with status: `ok`, " +
                 "or `notFound` when the name resolves to no type or member (unlike `ok` with no items), plus `unreliable` when " +
                 "the solution loaded degraded or its last reload failed, and results may be incomplete or out of date.")]
    public static ToolListResult<SymbolLocation> Execute(
        MultiSolutionManager manager,
        [Description("Type name (simple or fully qualified), or a member as Type.Member, optionally with a parameter list " +
                     "to select one overload: Type.Member(int)")] string symbol,
        [Description("Maximum number of items to return (default: 200). Items are sorted by file, then line; for a member, " +
                     "those in compiled assemblies, which have no file, come last.")]
            int? limit = null,
        [Description(SolutionArgument.Description)] string? solution = null)
    {
        var sm = manager.Resolve(solution);
        var context = sm.EnsureLoaded();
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
        var sorted = Sort(result.Implementations);
        // Compiled implementations have no file, so they sort first, and hundreds of them implement a framework member
        // such as IDisposable.Dispose: they would push the source ones past the limit.
        if (result.IsMember)
        {
            sorted = sorted.OrderBy(s => s.File.Length == 0)
                .ThenBy(s => s.File, StringComparer.Ordinal).ThenBy(s => s.Line)
                .ThenBy(s => s.FullName, StringComparer.Ordinal).ThenBy(s => s.Origin?.AssemblyVersion, StringComparer.Ordinal)
                .ToList();
        }

        return ToolListResult.Create(sorted, limit, summary);
    }

    internal static IReadOnlyList<SymbolLocation> Sort(IReadOnlyList<SymbolLocation> items)
        => items
            .OrderBy(s => s.File, StringComparer.Ordinal)
            .ThenBy(s => s.Line)
            .ToList();
}
