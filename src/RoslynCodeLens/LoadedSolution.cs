using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;

namespace RoslynCodeLens;

public class LoadedSolution
{
    public required Solution Solution { get; init; }
    public required ConcurrentDictionary<ProjectId, Compilation> Compilations { get; init; }
    public IReadOnlyList<SkippedProject> SkippedProjects { get; init; } = Array.Empty<SkippedProject>();
    public bool IsEmpty => Compilations.IsEmpty;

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
