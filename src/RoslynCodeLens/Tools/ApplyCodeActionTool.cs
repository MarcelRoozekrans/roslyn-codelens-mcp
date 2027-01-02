using System.ComponentModel;
using ModelContextProtocol.Server;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Tools;

[McpServerToolType]
public static class ApplyCodeActionTool
{
    [McpServerTool(Name = "apply_code_action", ReadOnly = false),
     Description("Apply a code action (refactoring or fix) by its title. " +
                 "Use get_code_actions first to discover available actions. " +
                 "Defaults to preview mode (returns diff without writing files). " +
                 "Set preview=false to apply changes to disk. " +
                 "When the solution loaded degraded, the preview carries a warning and applying is refused unless force=true.")]
    public static async Task<CodeActionResult> Execute(
        MultiSolutionManager manager,
        [Description("Full path to the C# source file")] string filePath,
        [Description("Line number (1-based)")] int line,
        [Description("Column number (1-based)")] int column,
        [Description("Title of the code action to apply (from get_code_actions). For an action in nestedActions pass its own title, or 'group title > title' when several groups have it.")] string actionTitle,
        [Description("End line for text selection (1-based, optional)")] int? endLine = null,
        [Description("End column for text selection (1-based, optional)")] int? endColumn = null,
        [Description("Preview only — return diff without writing to disk (default: true)")] bool preview = true,
        [Description("Apply even when the solution loaded degraded, for example with a project that is not restored (default: false)")] bool force = false,
        [Description(SolutionArgument.Description)] string? solution = null,
        CancellationToken ct = default)
    {
        var sm = manager.Resolve(solution);
        var loaded = sm.EnsureLoaded().Loaded;
        return await ApplyCodeActionLogic.ExecuteAsync(
            loaded, filePath, line, column,
            endLine, endColumn, actionTitle, preview, force,
            // After a successful apply, push the written texts into the in-memory snapshot so
            // follow-up queries see them immediately (no watcher-debounce stale window).
            sm.CommitDocumentTextsAsync, ct).ConfigureAwait(false);
    }
}
