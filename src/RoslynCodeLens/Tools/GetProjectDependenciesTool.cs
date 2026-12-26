using System.ComponentModel;
using ModelContextProtocol.Server;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Tools;

[McpServerToolType]
public static class GetProjectDependenciesTool
{
    [McpServerTool(Name = "get_project_dependencies", ReadOnly = true),
     Description("Return the project reference graph (direct and transitive dependencies)")]
    public static ProjectDependencyGraph Execute(
        MultiSolutionManager manager,
        [Description("Project name, one of its target frameworks such as Lib(net8.0), or .csproj file name, ignoring case; or the full path of the .csproj file. The name of a multi-targeted project covers all its target frameworks. A value that names no project fails with InvalidArgument; one that matches several project files fails with AmbiguousMatch and lists their paths.")] string project,
        [Description(SolutionArgument.Description)] string? solution = null)
    {
        var sm = manager.Resolve(solution);
        var loaded = sm.EnsureLoaded().Loaded;
        return GetProjectDependenciesLogic.Execute(loaded, project);
    }
}
