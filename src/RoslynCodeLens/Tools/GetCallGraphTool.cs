using System.ComponentModel;
using ModelContextProtocol.Server;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Tools;

[McpServerToolType]
public static class GetCallGraphTool
{
    [McpServerTool(Name = "get_call_graph")]
    [Description(
        "Transitive caller and/or callee graph for a method symbol, depth-bounded with cycle " +
        "detection. Output is an adjacency-list dict per direction (callees and/or callers), " +
        "where each visited symbol maps to its outgoing edges. " +
        "Direction: 'callees' (what this method transitively calls), 'callers' (who reaches " +
        "this method), or 'both'. " +
        "External (BCL/NuGet) callees appear as terminal leaves with isExternal=true. " +
        "Callee side follows the member a call binds to: an abstract member or an interface " +
        "member without a body is a leaf, and a virtual member shows only its own body. With " +
        "expandDispatch=true, a member declared in source that is abstract, virtual, an override " +
        "or an interface member gets edgeKind 'Dispatch' edges to its implementations and " +
        "overrides in source, which are walked in turn. Dispatch edges belong to the member: " +
        "they are added when it is the root or is called other than through 'base', and then " +
        "show on every path into it. The targets are those of the member the call binds to, not " +
        "of the receiver's type: a call on a type that overrides the member reaches that override " +
        "and those below it, and a call on a type that only inherits it reaches every override " +
        "of the inherited member. When the member the call binds to belongs to a closed generic " +
        "construction, the implementations of other constructions are skipped, so a call on " +
        "IRepo of int skips an IRepo of string implementation; a construction with a tuple, " +
        "dynamic, nint or nuint type argument is not compared, so its implementations are kept " +
        "and a call on it reaches every construction; an implementation inherited from a base " +
        "class that does not list the interface is kept. Members declared outside the solution " +
        "stay leaves. A dispatch target not yet in the graph sits at the depth of its member; " +
        "every target counts toward maxNodes. " +
        "Callers side resolves dispatch naturally via Roslyn SymbolFinder. " +
        "Hard cap on total visited nodes (default 500) — sets truncated=true if hit; edges to " +
        "truncated targets are still recorded against the source node. " +
        "Use this instead of recursive find_callers / analyze_method calls when you need depth > 1.")]
    public static Task<GetCallGraphResult?> ExecuteAsync(
        MultiSolutionManager manager,
        [Description("Method symbol (e.g. 'Greeter.Greet' or 'MyNamespace.MyClass.MyMethod')")]
        string symbol,
        [Description("'callees' (default), 'callers', or 'both'.")]
        string direction = "callees",
        [Description("Max traversal depth from root. Default 3.")]
        int maxDepth = 3,
        [Description("Hard cap on total visited nodes. Default 500.")]
        int maxNodes = 500,
        [Description(
            "Callees side only. When true, adds 'Dispatch' edges from an abstract, virtual, override or " +
            "interface member declared in source to its implementations and overrides in source. Default false.")]
        bool expandDispatch = false,
        [Description(SolutionArgument.Description)] string? solution = null,
        CancellationToken cancellationToken = default)
    {
        var sm = manager.Resolve(solution);
        sm.EnsureLoaded();
        var context = sm.GetAnalysisContext();
        return GetCallGraphLogic.ExecuteAsync(
            context.Loaded,
            context.Resolver,
            context.Metadata,
            symbol,
            direction,
            maxDepth,
            maxNodes,
            expandDispatch,
            cancellationToken);
    }
}
