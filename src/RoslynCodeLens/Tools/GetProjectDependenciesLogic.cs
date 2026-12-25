using RoslynCodeLens.Analysis;
using RoslynCodeLens.Models;
using Project = Microsoft.CodeAnalysis.Project;
using ProjectId = Microsoft.CodeAnalysis.ProjectId;
using Solution = Microsoft.CodeAnalysis.Solution;

namespace RoslynCodeLens.Tools;

public static class GetProjectDependenciesLogic
{
    /// <summary>
    /// The projects that <paramref name="project"/> references. A multi-targeted project's target frameworks can
    /// reference different projects; its plain name gives those of all of them.
    /// </summary>
    public static ProjectDependencyGraph Execute(LoadedSolution loaded, string project)
    {
        // Followed by id: two project files in different folders can have the same name.
        var visited = new HashSet<ProjectId>();
        var direct = References(FindProjects(loaded.Solution, project));

        var transitive = new List<Project>();
        for (var next = References(direct); next.Count > 0; next = References(next))
            transitive.AddRange(next);

        return new ProjectDependencyGraph(ToRefs(direct), ToRefs(transitive));

        // The projects these reference that were not returned before.
        List<Project> References(List<Project> projects) => projects
            .SelectMany(p => p.ProjectReferences)
            .Select(r => loaded.Solution.GetProject(r.ProjectId))
            .OfType<Project>()
            .Where(p => visited.Add(p.Id))
            .ToList();
    }

    private static List<ProjectRef> ToRefs(List<Project> projects)
        => projects.ConvertAll(p => new ProjectRef(p.Name, p.FilePath ?? ""));

    /// <summary>
    /// The target frameworks of the one project that <paramref name="project"/> names. This tool also takes a project
    /// file, by full path or file name; anything else follows the rule of every project filter. Two project files can
    /// match one name, and a graph of both would not say which of them has a reference, so that is an error.
    /// </summary>
    private static List<Project> FindProjects(Solution solution, string project)
    {
        var byPath = solution.Projects.Where(p => SolutionLoader.PathComparer.Equals(p.FilePath, project)).ToList();
        if (byPath.Count > 0)
            return byPath;

        var named = solution.Projects
            .Where(p => string.Equals(Path.GetFileName(p.FilePath), project, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (named.Count == 0)
        {
            var filter = ProjectSelector.Create(solution, project);
            named = solution.Projects.Where(p => filter.Matches(p.Name)).ToList();
        }

        var paths = named
            .Select(p => p.FilePath)
            .OfType<string>()
            .Distinct(SolutionLoader.PathComparer)
            .Order(StringComparer.Ordinal)
            .ToList();
        if (paths.Count > 1)
        {
            throw new McpToolException(
                ToolErrorCode.AmbiguousMatch,
                $"'{project}' names {paths.Count} project files. Pass the full path of one of them.",
                new { project, matches = paths });
        }

        return named;
    }
}
