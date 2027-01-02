using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;

namespace RoslynCodeLens;

public class LoadedSolution
{
    private readonly Lazy<IReadOnlyDictionary<ProjectId, Compilation>> _compilations = null!;

    public required Solution Solution { get; init; }

    /// <summary>
    /// The compilation of each project, in the order of the project file path, then the project name, which tells the
    /// target frameworks of one project apart. Tools that report a file or member once keep the first match, so this
    /// order decides which project they name. It does not depend on the load: the ids are new GUIDs each time, and
    /// <see cref="Solution.Projects"/> follows the order in which the projects were opened. What SymbolFinder returns has an
    /// order of its own, see <see cref="Analysis.SourceOrder"/>. This is a copy, made on the first read: a later change to
    /// the dictionary that was passed in is not seen.
    /// </summary>
    public required IReadOnlyDictionary<ProjectId, Compilation> Compilations
    {
        get => _compilations.Value;
        // Lazy, because Solution may be set after this.
        init => _compilations = new(() => InStableOrder(Solution, value));
    }

    public IReadOnlyList<SkippedProject> SkippedProjects { get; init; } = Array.Empty<SkippedProject>();
    public bool IsEmpty => Compilations.Count == 0;

    /// <summary>
    /// Reference-resolution failures reported by MSBuildWorkspace while loading (as
    /// opposed to <see cref="SkippedProjects"/>, which are projects never opened).
    /// Non-empty means the load is degraded — some projects opened without all their
    /// references, so results from those projects may be incomplete. Surfaced so
    /// callers can warn instead of silently returning empty/partial results.
    /// A failed reload is one too, see <see cref="WithReloadFailure"/>.
    /// </summary>
    public IReadOnlyList<string> LoadDiagnostics { get; init; } = Array.Empty<string>();
    public bool Degraded => LoadDiagnostics.Count > 0;

    /// <summary>
    /// The first entry of <see cref="LoadDiagnostics"/> when the last reload failed, so this state is behind the
    /// disk; otherwise null. First, because summaries show only the first few entries.
    /// </summary>
    public string? ReloadFailure { get; private init; }

    /// <summary>
    /// This state with <paramref name="failure"/> as its reload failure in place of an earlier one, or without one
    /// when it is null.
    /// </summary>
    public LoadedSolution WithReloadFailure(string? failure)
    {
        if (string.Equals(failure, ReloadFailure, StringComparison.Ordinal))
            return this;

        var fromLoad = ReloadFailure == null ? LoadDiagnostics : LoadDiagnostics.Skip(1).ToArray();
        return new LoadedSolution
        {
            Solution = Solution,
            Compilations = Compilations,
            SkippedProjects = SkippedProjects,
            LoadDiagnostics = failure == null ? fromLoad : [failure, .. fromLoad],
            ReloadFailure = failure
        };
    }

    private static OrderedDictionary<ProjectId, Compilation> InStableOrder(
        Solution solution, IReadOnlyDictionary<ProjectId, Compilation> compilations)
    {
        var ordered = new OrderedDictionary<ProjectId, Compilation>(compilations.Count);
        foreach (var project in solution.Projects
                     .Where(p => compilations.ContainsKey(p.Id))
                     .OrderBy(p => p.FilePath ?? string.Empty, StringComparer.Ordinal)
                     .ThenBy(p => p.Name, StringComparer.Ordinal))
        {
            ordered.Add(project.Id, compilations[project.Id]);
        }

        // A compilation without a project in the solution has nothing to order it by.
        foreach (var (id, compilation) in compilations)
            ordered.TryAdd(id, compilation);
        return ordered;
    }

    public static LoadedSolution Empty { get; } = CreateEmpty();

    private static LoadedSolution CreateEmpty()
    {
        var workspace = new AdhocWorkspace();
        return new LoadedSolution
        {
            Solution = workspace.CurrentSolution,
            Compilations = new ConcurrentDictionary<ProjectId, Compilation>()
        };
    }
}

public sealed record SkippedProject(string Path, string Name, string Kind, string Reason);
