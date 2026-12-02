namespace RoslynCodeLens.Models;

/// <summary>One place that allocates, or may allocate, on the managed heap.</summary>
/// <param name="Kind">One of <see cref="AllocationKinds"/>.</param>
/// <param name="Type">The allocated or boxed type, the delegate type, or the LINQ method.</param>
/// <param name="CallChain">The methods from the root to <paramref name="ContainingMethod"/>, root first.</param>
/// <param name="InThrowPath">The site runs only when an exception is thrown or being handled.</param>
public record AllocationSite(
    string Kind,
    string Type,
    string FilePath,
    int Line,
    string Snippet,
    string ContainingMethod,
    string Project,
    IReadOnlyList<string> CallChain,
    bool InThrowPath);
