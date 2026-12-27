using System.ComponentModel;
using ModelContextProtocol.Server;

namespace RoslynCodeLens.Tools;

[McpServerToolType]
public static class RebuildSolutionTool
{
    [McpServerTool(Name = "rebuild_solution", ReadOnly = true),
     Description("Force a full reload of the analyzed solution — re-opens the .sln, recompiles all projects, and rebuilds all indexes. A solution loaded with a filter keeps it. Waits for a load_solution of the same solution that is still running. Use after changing Directory.Build.props, adding/removing NuGet packages, editing .editorconfig or an analyzer's AdditionalFiles such as BannedSymbols.txt or PublicAPI.*.txt, which are not watched, or when diagnostics seem stale.")]
    public static async Task<string> Execute(
        MultiSolutionManager manager,
        [Description(SolutionArgument.Description)] string? solution = null)
    {
        var (projectCount, elapsed) = await manager.RebuildAsync(solution).ConfigureAwait(false);
        return $"Rebuild complete. {projectCount} project(s) compiled in {elapsed.TotalSeconds:F1}s.";
    }
}
