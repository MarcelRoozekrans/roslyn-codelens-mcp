using System.ComponentModel;
using ModelContextProtocol.Server;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Tools;

[McpServerToolType]
public static class FindAllocationsTool
{
    [McpServerTool(Name = "find_allocations")]
    [Description(
        "Allocation audit for a hot path: lists the source sites that allocate on the managed heap in a method and, " +
        "transitively, in the source methods it calls, by kind: object, array, boxing, closure, string, linq, " +
        "materialize, enumeratorBoxing, asyncStateMachine, iterator and rangeCopy. Sites the compiler lowers without " +
        "an allocation are left out, and sites on a throw path are counted in throwPathSitesOmitted unless " +
        "includeThrowPaths is true. Compiled code (BCL, NuGet) is not entered, and calls go to their declared target, " +
        "not through interface, virtual or delegate dispatch. The rules follow the compiler's lowering, not the JIT: a " +
        "site is where an allocation is decided, not a measured count.")]
    public static FindAllocationsResult? Execute(
        MultiSolutionManager manager,
        [Description("Method or property to audit (e.g. 'LruCache.Get' or 'MyNamespace.LruCache.Get'); every overload " +
                     "and target framework. Omit to use scope and/or hotPathAttribute.")]
        string? symbol = null,
        [Description("Roots by location instead of symbol: a namespace or type pattern ('Demo.Cache' exact, " +
                     "'Demo.Cache.*' with everything under it, '*' everything), or a file glob containing '/' or " +
                     "ending in '.cs' ('src/Cache/**/*.cs'), matched against the path relative to the solution folder.")]
        string? scope = null,
        [Description("Roots are the members marked with this attribute, or a subclass of it ('HotPath', " +
                     "'HotPathAttribute' or 'My.HotPathAttribute'). An attribute on a property marks its accessors. " +
                     "Combines with scope.")]
        string? hotPathAttribute = null,
        [Description("Follow calls into source methods. Default true.")]
        bool transitive = true,
        [Description("Max call depth from a root. Default 5.")]
        int maxDepth = 5,
        [Description("Also report sites on throw paths, marked inThrowPath. Default false.")]
        bool includeThrowPaths = false,
        [Description("Cap on methods analyzed; sets truncated when hit. Default 500.")]
        int maxMethods = 500,
        [Description(SolutionArgument.Description)] string? solution = null,
        CancellationToken cancellationToken = default)
    {
        var sm = manager.Resolve(solution);
        sm.EnsureLoaded();
        var context = sm.GetAnalysisContext();
        return FindAllocationsLogic.Execute(
            context.Loaded,
            context.Resolver,
            new FindAllocationsOptions(symbol, scope, hotPathAttribute, transitive, maxDepth, includeThrowPaths, maxMethods),
            cancellationToken);
    }
}
