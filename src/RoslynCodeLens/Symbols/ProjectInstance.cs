using Microsoft.CodeAnalysis;

namespace RoslynCodeLens.Symbols;

/// <summary>
/// One target framework of a project, which the workspace has as a project of its own. The instances of a project share
/// its <paramref name="File"/>. The assembly name does not tell, because unrelated projects can have the same one.
/// </summary>
/// <param name="File">The path of the project file, or a value of its own for a project without one.</param>
/// <param name="Name">The name of the instance, which includes the target framework.</param>
internal readonly record struct ProjectInstance(ProjectId Id, string File, string Name)
{
    public static ProjectInstance Of(Project project) => new(project.Id, project.FilePath ?? "\0" + project.Id.Id, project.Name);

    /// <summary>Whether this and <paramref name="other"/> are two target frameworks of one project.</summary>
    public bool IsOtherFrameworkOf(in ProjectInstance other)
        => Id != other.Id && string.Equals(File, other.File, StringComparison.Ordinal);
}
