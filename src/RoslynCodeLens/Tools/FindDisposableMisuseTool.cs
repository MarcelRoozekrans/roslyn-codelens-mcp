using System.ComponentModel;
using ModelContextProtocol.Server;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Tools;

[McpServerToolType]
public static class FindDisposableMisuseTool
{
    [McpServerTool(Name = "find_disposable_misuse")]
    [Description(
        "Detect IDisposable / IAsyncDisposable instances at risk of leaking. " +
        "Two patterns: local variables holding a disposable that aren't wrapped " +
        "in using/await using/returned/assigned-to-field-or-out-parameter (warning), " +
        "and bare-expression-statement discards of a disposable creator/factory (error). " +
        "Returns a summary plus a per-violation list (severity error/warning, location, " +
        "containing method, snippet). Skips test projects and generated code. " +
        "Tasks are not reported, generic and derived ones included, since a task needs no disposing. " +
        "A value of a generic type parameter counts as disposable when one of its constraints does, " +
        "and as a task when one of them is a task. " +
        "Scope: methods only (not constructors/accessors/operators); ownership transfer " +
        "via method/constructor argument is not detected. " +
        "Static analysis only — no fix suggestions.")]
    public static FindDisposableMisuseResult Execute(
        MultiSolutionManager manager,
        [Description(SolutionArgument.Description)] string? solution = null)
    {
        var sm = manager.Resolve(solution);
        sm.EnsureLoaded();
        var context = sm.GetAnalysisContext();
        return FindDisposableMisuseLogic.Execute(
            context.Loaded,
            context.Resolver);
    }
}
