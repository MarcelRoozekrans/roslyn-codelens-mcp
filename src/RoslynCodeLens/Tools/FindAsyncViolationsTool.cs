using System.ComponentModel;
using ModelContextProtocol.Server;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Tools;

[McpServerToolType]
public static class FindAsyncViolationsTool
{
    [McpServerTool(Name = "find_async_violations")]
    [Description(
        "Detect six classes of async/await misuse across all production projects: " +
        "sync-over-async (.Result, .Wait*, GetAwaiter().GetResult()), async void " +
        "outside event handlers, missing await in async methods, and fire-and-forget " +
        "tasks. Returns a summary plus a per-violation list (severity error/warning, " +
        "location, containing method, snippet). Skips test projects and generated " +
        "code. Static analysis only — no fix suggestions. A .Result or GetResult() " +
        "read that runs only after a completion check on the same local, parameter or " +
        "field (IsCompleted, IsCompletedSuccessfully, Status == RanToCompletion) is not " +
        "reported; for a field or a captured variable, only while no other code can run " +
        "between the check and the read.")]
    public static FindAsyncViolationsResult Execute(
        MultiSolutionManager manager,
        [Description(SolutionArgument.Description)] string? solution = null)
    {
        var sm = manager.Resolve(solution);
        sm.EnsureLoaded();
        var context = sm.GetAnalysisContext();
        return FindAsyncViolationsLogic.Execute(
            context.Loaded,
            context.Resolver);
    }
}
