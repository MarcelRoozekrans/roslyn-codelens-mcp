using RoslynCodeLens.Models;

namespace RoslynCodeLens;

/// <summary>
/// Matches a caller-supplied solution name against the loaded solution keys. One rule for
/// <c>set_active_solution</c>, <c>unload_solution</c> and every tool's <c>solution</c> argument.
/// Tiers, first tier with any match wins: exact full path (fully qualified names only), exact file name, substring.
/// A full path to a .sln or .slnx file means that file, or a folder of that name, compared as the file system does, and
/// never another solution: App.sln is also a part of App.slnx, and on Linux app.sln is another file. The other tiers
/// ignore case.
/// A relative name is never resolved against the server's working directory: with one worktree per agent,
/// <c>App.sln</c> would otherwise silently pick the checkout the server happened to start in. On Windows a
/// drive-relative name such as <c>\repo\App.sln</c> is rooted but depends on the current drive, so it is not
/// fully qualified either.
/// A name that is unique today under substring matching resolves the same way; the earlier
/// tiers only let an exact path or file name win where substring matching is ambiguous.
/// </summary>
internal static class SolutionMatcher
{
    public static string Match(IReadOnlyCollection<string> keys, string name)
    {
        var fullPath = Path.IsPathFullyQualified(name) ? TryGetFullPath(name) : null;
        var matches = fullPath is null
            ? []
            : keys.Where(k => SolutionLoader.PathComparer.Equals(k, fullPath)).ToList();

        if (NamesSolutionFile(fullPath))
        {
            // A folder can have such a name too.
            if (matches.Count == 0)
                matches = keys.Where(k => IsInFolder(k, fullPath!)).ToList();
        }
        else
        {
            if (matches.Count == 0)
                matches = keys.Where(k => string.Equals(Path.GetFileName(k), name, StringComparison.OrdinalIgnoreCase)).ToList();

            if (matches.Count == 0)
                matches = keys.Where(k => k.Contains(fullPath ?? name, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        if (matches.Count == 0)
        {
            // File names only: a caller that names one solution is not told where the others are.
            var available = keys.Select(k => Path.GetFileName(k)).ToArray();
            var hint = NamesSolutionFile(fullPath) ? ". A full path to a solution file only matches that file; list_solutions shows the full paths." : "";
            throw new McpToolException(
                ToolErrorCode.ProjectNotFound,
                $"No solution matching '{name}'. Available: {string.Join(", ", available)}{hint}",
                new { name, available });
        }

        if (matches.Count > 1)
            throw new McpToolException(
                ToolErrorCode.AmbiguousMatch,
                $"Ambiguous match for '{name}'. Matches: {string.Join(", ", matches)}",
                new { name, matches });

        return matches[0];
    }

    private static bool IsInFolder(string path, string folder) =>
        path.Length > folder.Length
        && path[folder.Length] == Path.DirectorySeparatorChar
        && SolutionLoader.PathComparer.Equals(path[..folder.Length], folder);

    private static bool NamesSolutionFile(string? fullPath) =>
        Path.GetExtension(fullPath) is { } extension
        && (extension.Equals(".sln", StringComparison.OrdinalIgnoreCase) || extension.Equals(".slnx", StringComparison.OrdinalIgnoreCase));

    private static string? TryGetFullPath(string name)
    {
        try
        {
            return Path.GetFullPath(name);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
