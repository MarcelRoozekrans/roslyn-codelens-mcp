using System.ComponentModel;
using ModelContextProtocol.Server;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Tools;

[McpServerToolType]
public static class PeekIlTool
{
    [McpServerTool(Name = "peek_il", ReadOnly = true),
     Description("Return ilasm-style IL for a single method in a referenced closed-source assembly. Input must be a fully-qualified method name with parameter types, or a documentation id.")]
    public static IlPeekResult Execute(
        MultiSolutionManager manager,
        [Description("Fully-qualified method name with parameter types, e.g. 'Newtonsoft.Json.JsonConvert.SerializeObject(object)', or a documentation id. Name an explicit interface implementation after its interface, e.g. 'Ns.Store.Ns.IStore.Save(object)'")] string methodSymbol,
        [Description("The referenced assembly that contains the method, when several do: a name, e.g. 'Newtonsoft.Json', or a name and version, e.g. 'Newtonsoft.Json, Version=13.0.0.0'")] string? assembly = null,
        [Description(SolutionArgument.Description)] string? solution = null)
    {
        var sm = manager.Resolve(solution);
        var context = sm.EnsureLoaded();
        return PeekIlLogic.Execute(
            context.Loaded,
            context.Resolver,
            context.Metadata,
            sm.GetIlDisassembler(),
            methodSymbol,
            assembly);
    }
}
