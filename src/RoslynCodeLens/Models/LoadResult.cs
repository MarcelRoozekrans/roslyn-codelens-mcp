namespace RoslynCodeLens.Models;

/// <summary>
/// What one load of a solution loaded or activated, read before the next load or rebuild of that solution could start,
/// so a reply built from it describes that call and not a later one.
/// </summary>
/// <param name="Path">The normalised path of the solution.</param>
/// <param name="Loaded">The solution as it was when the call had it.</param>
/// <param name="FileWatchWarning">The warning to show when its files are not all being watched, or <c>null</c>.</param>
public sealed record LoadResult(string Path, LoadedSolution Loaded, string? FileWatchWarning);
