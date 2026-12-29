using System.ComponentModel;
using ModelContextProtocol.Server;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Tools;

[McpServerToolType]
public static class GetTypeOverviewTool
{
    [McpServerTool(Name = "get_type_overview", ReadOnly = true),
     Description("Get a comprehensive overview of a type in one call: full context (namespace, base class, interfaces, " +
                 "members, DI dependencies), type hierarchy (bases, interfaces, derived types), and diagnostics in the file. " +
                 "More efficient than calling get_symbol_context + get_type_hierarchy + get_diagnostics separately. " +
                 "The result, or the details of a SymbolNotFound error, adds `unreliable` when the solution loaded degraded " +
                 "or its last reload failed, and the answer may be incomplete or out of date.")]
    public static TypeOverview Execute(
        MultiSolutionManager manager,
        [Description("Type name (simple name or fully qualified)")] string typeName,
        [Description(SolutionArgument.Description)] string? solution = null)
    {
        var sm = manager.Resolve(solution);
        var context = sm.EnsureLoaded();
        return GetTypeOverviewLogic.Execute(context.Loaded, context.Resolver, context.Metadata, typeName);
    }
}
