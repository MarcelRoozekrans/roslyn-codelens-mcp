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
        "sync-over-async (.Result, .Wait*, GetAwaiter().GetResult(), except on the " +
        "completed antecedent a ContinueWith continuation receives), async void " +
        "outside event handlers, missing await in async methods, and fire-and-forget " +
        "tasks. Returns a summary plus a per-violation list (severity error/warning, " +
        "location, containing method, snippet). Skips test projects and generated " +
        "code. Static analysis only — no fix suggestions. A .Result or GetResult() " +
        "read is skipped only when the tool recognizes a completion check on the same " +
        "local, parameter or field (IsCompleted, IsCompletedSuccessfully, Status == " +
        "RanToCompletion) and can show the receiver is not replaced before the read. The " +
        "match is conservative: a guarded read it cannot prove safe is still reported. " +
        "It does not track other threads, unsafe code, reflection, Unsafe or " +
        "MemoryMarshal: a task replaced that way between the check and the read is " +
        "not seen. A completion check never skips .Wait().")]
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
