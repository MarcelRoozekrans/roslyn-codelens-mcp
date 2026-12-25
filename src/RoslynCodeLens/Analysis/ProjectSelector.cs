using Microsoft.CodeAnalysis;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Analysis;

/// <summary>
/// The <c>project</c> argument of a tool. It names a project (<c>Lib</c>, every target framework of it) or one target
/// framework of a project (<c>Lib(net8.0)</c>), ignoring case. Part of a name matches nothing. Every tool with the
/// argument uses this rule, so one value selects the same projects in all of them.
/// </summary>
public sealed class ProjectSelector
{
    // Null when the argument was left out: every project passes.
    private readonly HashSet<string>? _names;

    private ProjectSelector(HashSet<string>? names) => _names = names;

    /// <summary>True when the argument was left out, so every project passes.</summary>
    public bool IsEmpty => _names is null;

    /// <summary>
    /// The filter for <paramref name="project"/>, or one that passes everything when it is null. Throws
    /// <see cref="ToolErrorCode.InvalidArgument"/> with the names it could have been when it names no project of
    /// <paramref name="solution"/>: an empty result would look like a project without findings.
    /// </summary>
    public static ProjectSelector Create(Solution solution, string? project)
    {
        if (project is null)
            return new ProjectSelector(null);

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in solution.Projects)
        {
            if (string.Equals(candidate.Name, project, StringComparison.OrdinalIgnoreCase)
                || string.Equals(ProjectNames.WithoutTargetFramework(candidate), project, StringComparison.OrdinalIgnoreCase))
            {
                names.Add(candidate.Name);
            }
        }

        if (names.Count > 0)
            return new ProjectSelector(names);

        throw new McpToolException(
            ToolErrorCode.InvalidArgument,
            $"No project is named '{project}'. Pass a full project name, or one of its target frameworks such as Lib(net8.0).",
            new
            {
                project,
                availableProjects = solution.Projects
                    .SelectMany(p => new[] { p.Name, ProjectNames.WithoutTargetFramework(p) })
                    .Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal)
                    .ToList(),
            });
    }

    /// <summary>Whether the project loaded as <paramref name="projectName"/> passes the filter.</summary>
    public bool Matches(string projectName) => _names is null || _names.Contains(projectName);
}
