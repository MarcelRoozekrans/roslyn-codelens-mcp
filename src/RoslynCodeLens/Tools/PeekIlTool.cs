using System.ComponentModel;
using ModelContextProtocol.Server;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Tools;

[McpServerToolType]
public static class PeekIlTool
{
    [McpServerTool(Name = "peek_il"),
     Description("Return ilasm-style IL for a single method in a referenced closed-source assembly. Input is a method name with parameter types, fully qualified except for explicit interface implementations, or a documentation id.")]
    public static IlPeekResult Execute(
        MultiSolutionManager manager,
        [Description("Fully-qualified method name with parameter types, e.g. 'Newtonsoft.Json.JsonConvert.SerializeObject(object)', or a documentation id. Name an explicit interface implementation after its interface, e.g. 'Ns.Store.Ns.IStore.Save(object)'; the short name resolve_stack_trace prints works too")] string methodSymbol,
        [Description(SolutionArgument.Description)] string? solution = null)
    {
        var sm = manager.Resolve(solution);
        sm.EnsureLoaded();
        var context = sm.GetAnalysisContext();
        return PeekIlLogic.Execute(
            context.Loaded,
            context.Resolver,
            context.Metadata,
            sm.GetIlDisassembler(),
            methodSymbol);
    }
}
