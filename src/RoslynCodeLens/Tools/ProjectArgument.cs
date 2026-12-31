namespace RoslynCodeLens.Tools;

/// <summary>The description of the <c>project</c> filter, the same in every tool that applies <see cref="Analysis.ProjectSelector"/>.</summary>
internal static class ProjectArgument
{
    internal const string Description =
        "Optional: only this project, by its full name (case-insensitive). The name of a multi-targeted project " +
        "covers all its target frameworks; a name such as Lib(net8.0) selects one. A value that names no project " +
        "fails with InvalidArgument and lists the project names. Default: the whole solution.";

    /// <summary>
    /// For the tools that check the code as every target framework compiles it and report what they share once (#824).
    /// </summary>
    internal const string CheckedOnceDescription = Description +
        " Each target framework's version of the code is checked, #if blocks included, and a finding they share is " +
        "listed once, under one of them.";
}
