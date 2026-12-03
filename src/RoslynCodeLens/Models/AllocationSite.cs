namespace RoslynCodeLens.Models;

/// <summary>One place that allocates, or may allocate, on the managed heap.</summary>
/// <param name="Kind">One of <see cref="AllocationKinds"/>.</param>
/// <param name="Type">The allocated or boxed type, the delegate type, or the LINQ method.</param>
/// <param name="CallChain">The methods from the root to <paramref name="ContainingMethod"/>, root first.</param>
/// <param name="InThrowPath">
/// The analysis classifies the site as on a throw path, by the rules in the tool description: within
/// <c>maxDepth</c>, the walk reaches it only from a throw, a catch, a call to a [DoesNotReturn] method or a block that
/// ends in a throw. This is a classification, not a runtime guarantee: a [DoesNotReturn] method may end the process
/// without throwing, and a site the walk reaches normally only beyond <c>maxDepth</c> and on a throw path within it
/// is classified as on a throw path. A site the analysis cannot place on a throw path is reported as normal.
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
