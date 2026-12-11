namespace RoslynCodeLens.Models;

/// <summary>The inputs of <c>find_allocations</c>. Give <paramref name="Symbol"/>, or <paramref name="Scope"/> and/or
/// <paramref name="HotPathAttribute"/>.</summary>
public record FindAllocationsOptions(
    string? Symbol,
    string? Scope,
    string? HotPathAttribute,
    bool Transitive,
    int MaxDepth,
    bool IncludeThrowPaths,
    int MaxMethods);
