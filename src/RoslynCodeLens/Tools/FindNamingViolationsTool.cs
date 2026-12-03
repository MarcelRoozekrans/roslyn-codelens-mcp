using System.ComponentModel;
using ModelContextProtocol.Server;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Tools;

[McpServerToolType]
public static class FindNamingViolationsTool
{
    private const int DefaultLimit = 500;

    [McpServerTool(Name = "find_naming_violations"),
     Description("Check .NET naming convention compliance. A file whose .editorconfig or global analyzer config in a project sets dotnet_naming_rule.* keys " +
                 "is checked in that project with those rules by Roslyn's own IDE1006 analyzer, and only those rules apply to it there (source 'editorconfig'); " +
                 "a rule with severity silent or none reports nothing. Every other file, and a linked file in a project that doesn't configure it, gets the " +
                 "built-in conventions (source 'built-in'): PascalCase types/methods/properties, camelCase parameters, I-prefix interfaces, '_' prefix for " +
                 "private instance fields, 's_', 't_' or '_' for private static fields; constants and extern methods are not checked. " +
                 "Returns an envelope with items, totalCount, truncated, limit (default 500), and byRule and bySource summaries.")]
    public static ToolListResult<NamingViolation> Execute(
        MultiSolutionManager manager,
        [Description("Optional project name filter")] string? project = null,
        [Description("Maximum number of items to return (default: 500). Items are sorted by rule, then file.")]
            int? limit = null,
        [Description(SolutionArgument.Description)] string? solution = null)
    {
        var sm = manager.Resolve(solution);
        sm.EnsureLoaded();
        var context = sm.GetAnalysisContext();
        var raw = FindNamingViolationsLogic.Execute(context.Loaded, context.Resolver, project);

        var sorted = Sort(raw);
        var summary = BuildSummary(raw);
        return ToolListResult.Create(sorted, limit ?? DefaultLimit, summary);
    }

    internal static IReadOnlyList<NamingViolation> Sort(IReadOnlyList<NamingViolation> items)
        => items
            .OrderBy(n => n.Rule, StringComparer.Ordinal)
            .ThenBy(n => n.File, StringComparer.Ordinal)
            .ThenBy(n => n.Line)
            .ToList();

    internal static object BuildSummary(IReadOnlyList<NamingViolation> items)
    {
        var byRule = items
            .GroupBy(n => n.Rule, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var bySource = items
            .GroupBy(n => n.Source, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        return new { byRule, bySource };
    }
}
