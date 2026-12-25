namespace RoslynCodeLens.Tools;

/// <summary>The description of the <c>project</c> filter, the same in every tool that applies <see cref="Analysis.ProjectSelector"/>.</summary>
internal static class ProjectArgument
{
    internal const string Description =
        "Optional: only this project, by its full name (case-insensitive). The name of a multi-targeted project " +
        "covers all its target frameworks; a name such as Lib(net8.0) selects one. A value that names no project " +
        "fails with InvalidArgument and lists the project names. Default: the whole solution.";

    /// <summary>
    /// For the tools that check code shared by several target frameworks once, as the first of them compiles it (#824).
    /// </summary>
    internal const string CheckedOnceDescription = Description +
        " Code that only some target frameworks compile, such as an #if block, may be missing without a target " +
        "framework name.";
}
