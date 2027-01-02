using Microsoft.CodeAnalysis;

namespace RoslynCodeLens.Analysis;

/// <summary>
/// Orders what SymbolFinder returns by project, file and position. SymbolFinder searches the projects side by side and in
/// an order that follows their ids, which are new on every load. A tool that reports a site once keeps the first match,
/// so without an order it names another project per load.
/// </summary>
internal sealed class SourceOrder(LoadedSolution loaded)
{
    // Compares the names only where two items share a place, and not for every site of a symbol.
    private static readonly Comparer<ISymbol> s_byName = Comparer<ISymbol>.Create(static (a, b) =>
        ReferenceEquals(a, b) ? 0 : string.CompareOrdinal(a.ToDisplayString(), b.ToDisplayString()));

    private readonly Dictionary<ProjectId, int> _ranks =
        loaded.Compilations.Keys.Select((id, rank) => (id, rank)).ToDictionary(p => p.id, p => p.rank);

    /// <summary>
    /// The items by the place of their location: the project, in the order of <see cref="LoadedSolution.Compilations"/>,
    /// then the file and the position. Items at the same place are ordered by <paramref name="symbol"/>, which puts a type
    /// before its members. Items without a source location come last.
    /// <paramref name="project"/> gives the project when the caller knows it; otherwise the location's document does.
    /// </summary>
    public IEnumerable<T> Sort<T>(
        IEnumerable<T> items, Func<T, Location?> location, Func<T, ISymbol> symbol, Func<T, ProjectId?>? project = null)
        => items
            .Select(item => (Item: item, Location: location(item), Symbol: symbol(item)))
            .OrderBy(i => RankOf(project != null ? project(i.Item) : ProjectOf(i.Location)))
            .ThenBy(i => i.Location?.SourceTree?.FilePath, StringComparer.Ordinal)
            .ThenBy(i => i.Location?.SourceSpan.Start)
            .ThenBy(i => i.Symbol, s_byName)
            .Select(i => i.Item);

    private ProjectId? ProjectOf(Location? location) => loaded.Solution.GetDocument(location?.SourceTree)?.Project.Id;

    private int RankOf(ProjectId? project)
        => project != null && _ranks.TryGetValue(project, out var rank) ? rank : int.MaxValue;
}
