using Microsoft.CodeAnalysis;

namespace RoslynCodeLens.Analysis;

/// <summary>
/// The names MSBuildWorkspace gives projects. A multi-targeted project is loaded once per target framework, each named
/// <c>Project(framework)</c>.
/// </summary>
public static class ProjectNames
{
    /// <summary>
    /// "Core(net8.0)" -> ("Core", "net8.0"), or null for a name without a target framework. Roslyn parses the same form
    /// in ProjectInfo.NameAndFlavor, which is internal. The last "(" starts the target framework, since a target
    /// framework moniker has no parentheses and a project name may: "A(b)(net8.0)" -> ("A(b)", "net8.0").
    /// </summary>
    public static (string Name, string TargetFramework)? SplitTargetFramework(string projectName)
    {
        var open = projectName.LastIndexOf('(');
        if (open <= 0 || open >= projectName.Length - 2 || projectName[^1] != ')')
            return null;
        return (projectName[..open], projectName[(open + 1)..^1]);
    }

    /// <summary>
    /// The name of <paramref name="project"/> without the target framework MSBuildWorkspace added to it, <c>Core</c> for
    /// <c>Core(net8.0)</c>. The framework is dropped only when the project file confirms the split: a project file
    /// literally named <c>A(b).csproj</c>, or a project without a file, keeps its name whole.
    /// </summary>
    public static string WithoutTargetFramework(Project project)
        => SplitTargetFramework(project.Name) is var (name, _)
            && string.Equals(Path.GetFileNameWithoutExtension(project.FilePath), name, StringComparison.Ordinal)
                ? name
                : project.Name;
}
