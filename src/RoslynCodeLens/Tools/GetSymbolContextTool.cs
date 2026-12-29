using System.ComponentModel;
using ModelContextProtocol.Server;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Tools;

[McpServerToolType]
public static class GetSymbolContextTool
{
    [McpServerTool(Name = "get_symbol_context", ReadOnly = true),
     Description("One-shot context dump for a type: namespace, base class, interfaces, injected dependencies, public members. " +
                 "The result, or the details of a SymbolNotFound error, adds `unreliable` when the solution loaded degraded " +
                 "or its last reload failed, and the answer may be incomplete or out of date.")]
    public static SymbolContext Execute(
        MultiSolutionManager manager,
        [Description("Type name (simple or fully qualified)")] string symbol,
        [Description(SolutionArgument.Description)] string? solution = null)
    {
        var sm = manager.Resolve(solution);
        var context = sm.EnsureLoaded();
        return GetSymbolContextLogic.Execute(
            context.Loaded,
            context.Resolver,
            context.Metadata,
            symbol);
    }
}
