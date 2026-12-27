using System.ComponentModel;
using ModelContextProtocol.Server;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Tools;

[McpServerToolType]
public static class GetProjectHealthTool
{
    [McpServerTool(Name = "get_project_health", ReadOnly = true)]
    [Description(
        "Aggregate 7 health dimensions per project in one call: complexity hotspots, " +
        "large classes, naming violations, unused symbols, reflection usage, async " +
        "violations, and disposable misuse. Returns counts per dimension plus the top-N " +
        "hotspots inline (default 5) so the caller can prioritise without follow-up calls. " +
        "Use this when answering 'how is this project doing?' / 'where should I focus?' / " +
        "'what's the technical debt picture?'. " +
        "Underlying defaults: complexity threshold 10, large-class limits 20 members / 500 lines, " +
        "unused symbols excludes internals. " +
        "Test projects are skipped. A multi-targeted project is one row, named without its target " +
        "framework and listing them in targetFrameworks; it counts every finding the underlying tools " +
        "attribute to any of its target frameworks, and its hotspots keep the project name those tools " +
        "report, e.g. Core(net8.0). Code compiled for only some of its target frameworks, such as an " +
        "#if block, may not be analyzed yet. " +
        "Project filter is case-insensitive. Sort: projects ASC by " +
        "name; hotspots sorted by severity proxy per dimension (cyclomatic complexity desc, " +
        "line count desc, errors before warnings for async/disposable).")]
    public static GetProjectHealthResult Execute(
        MultiSolutionManager manager,
        [Description("Optional: restrict to a single project by name. For a multi-targeted project, its name or the name of one of its target frameworks, e.g. Core or Core(net8.0), selects the whole project. A value that names no project fails with InvalidArgument and lists the project names; a test project gives no row. Default: whole solution, grouped per project.")]
        string? project = null,
        [Description("How many hotspots to include per dimension. Default: 5. Pass 0 for counts-only output.")]
        int hotspotsPerDimension = 5,
        [Description(SolutionArgument.Description)] string? solution = null)
    {
        var sm = manager.Resolve(solution);
        var context = sm.EnsureLoaded();
        return GetProjectHealthLogic.Execute(
            context.Loaded,
            context.Resolver,
            project,
            hotspotsPerDimension);
    }
}
