using System.ComponentModel;
using ModelContextProtocol.Server;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Tools;

[McpServerToolType]
public static class FindTestsForSymbolTool
{
    [McpServerTool(Name = "find_tests_for_symbol"),
     Description("List test methods that exercise the given production symbol. Recognises xUnit, NUnit, and MSTest. Set transitive=true to follow helper methods up to maxDepth levels (default 3, max 5). " +
              "Calls through an interface member the symbol implements or a base member it overrides count too; such a test has viaDispatch=true, " +
              "because it runs the symbol only when the runtime type is the symbol's type. viaDispatch=false means a call binds to the symbol directly.")]
    public static FindTestsForSymbolResult Execute(
        MultiSolutionManager manager,
        [Description("Symbol name as Type.Method (simple or fully qualified)")] string symbol,
        [Description("Walk through helper methods to find indirect tests. Default false.")] bool transitive = false,
        [Description("Maximum walk depth when transitive=true. Clamped to [1, 5]. Default 3.")] int maxDepth = 3,
        [Description(SolutionArgument.Description)] string? solution = null)
    {
        var sm = manager.Resolve(solution);
        sm.EnsureLoaded();
        var context = sm.GetAnalysisContext();
        return FindTestsForSymbolLogic.Execute(
            context.Loaded,
            context.Resolver,
            symbol,
            transitive,
            maxDepth);
    }
}
