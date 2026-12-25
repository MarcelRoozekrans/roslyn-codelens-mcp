using RoslynCodeLens.Analysis;
using RoslynCodeLens.Models;
using Project = Microsoft.CodeAnalysis.Project;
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
        var targets = FindProjects(loaded.Solution, project);

        var direct = new List<ProjectRef>();
        var directNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var projRef in targets.SelectMany(t => t.ProjectReferences))
        {
            var refProject = loaded.Solution.GetProject(projRef.ProjectId);
            if (refProject != null && directNames.Add(refProject.Name))
            {
                direct.Add(new ProjectRef(refProject.Name, refProject.FilePath ?? ""));
            }
        }

        var projectsByName = new Dictionary<string, Project>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in loaded.Solution.Projects)
            projectsByName[p.Name] = p;

        var transitive = new List<ProjectRef>();
        var visited = new HashSet<string>(direct.Select(d => d.Name), StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<ProjectRef>(direct);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            projectsByName.TryGetValue(current.Name, out var currentProject);

            if (currentProject == null)
                continue;

            foreach (var projRef in currentProject.ProjectReferences)
            {
                var refProject = loaded.Solution.GetProject(projRef.ProjectId);
                if (refProject != null && !visited.Contains(refProject.Name))
                {
                    visited.Add(refProject.Name);
                    var pr = new ProjectRef(refProject.Name, refProject.FilePath ?? "");
                    transitive.Add(pr);
                    queue.Enqueue(pr);
                }
            }
        }

        return new ProjectDependencyGraph(direct, transitive);
    }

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
