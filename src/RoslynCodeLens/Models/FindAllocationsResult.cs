namespace RoslynCodeLens.Models;

/// <param name="Roots">The methods the walk started from.</param>
/// <param name="MethodsAnalyzed">Roots and callees whose bodies were read.</param>
/// <param name="Truncated">The method cap stopped the walk before <c>maxDepth</c>.</param>
/// <param name="ThrowPathSitesOmitted">Sites left out because they are on a throw path.</param>
/// <param name="Summary">Reported sites per kind.</param>
public record FindAllocationsResult(
    IReadOnlyList<string> Roots,
    int MethodsAnalyzed,
    bool Truncated,
    int ThrowPathSitesOmitted,
    IReadOnlyDictionary<string, int> Summary,
    IReadOnlyList<AllocationSite> Sites);
