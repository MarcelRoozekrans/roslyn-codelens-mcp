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

    // This tool also takes a project file, by name or full path. Anything else follows the rule of every project filter.
    private static List<Project> FindProjects(Solution solution, string project)
    {
        var byFile = solution.Projects
            .Where(p => p.FilePath is { } path
                && (string.Equals(path, project, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(Path.GetFileName(path), project, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (byFile.Count > 0)
            return byFile;

        var filter = ProjectSelector.Create(solution, project);
        return solution.Projects.Where(p => filter.Matches(p.Name)).ToList();
    }
}
