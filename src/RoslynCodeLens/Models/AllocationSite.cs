namespace RoslynCodeLens.Models;

/// <summary>One place that allocates, or may allocate, on the managed heap.</summary>
/// <param name="Kind">One of <see cref="AllocationKinds"/>.</param>
/// <param name="Type">The allocated or boxed type, the delegate type, or the LINQ method.</param>
/// <param name="CallChain">The methods from the root to <paramref name="ContainingMethod"/>, root first.</param>
/// <param name="InThrowPath">
/// The analysis places the site on a throw path: within <c>maxDepth</c>, it runs only on executions that throw or
/// handle an exception. A site it cannot place there is reported as normal, but one the walk reaches normally only
/// beyond <c>maxDepth</c> and on a throw path within it is marked as on a throw path.
/// </param>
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
