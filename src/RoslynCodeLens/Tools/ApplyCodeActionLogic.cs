using Microsoft.CodeAnalysis;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Tools;

public static class ApplyCodeActionLogic
{
    public static async Task<CodeActionResult> ExecuteAsync(
        LoadedSolution loaded, string filePath, int line, int column,
        int? endLine, int? endColumn,
        string actionTitle, bool preview, bool force,
        CommitWrittenDocuments? commitToMemory, CancellationToken ct)
    {
        var normalizedPath = Path.GetFullPath(filePath);
        Project? targetProject = null;
        Document? targetDocument = null;

        foreach (var project in loaded.Solution.Projects)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var doc in project.Documents)
            {
                if (doc.FilePath != null &&
                    doc.FilePath.Equals(normalizedPath, StringComparison.OrdinalIgnoreCase))
                {
                    targetProject = project;
                    targetDocument = doc;
                    break;
                }
            }
            if (targetProject != null) break;
        }

        if (targetProject == null || targetDocument == null)
        {
            return new CodeActionResult(
                Success: false,
                Title: actionTitle,
                Edits: [],
                ErrorMessage: $"File not found in solution: {filePath}");
        }

        if (!loaded.Compilations.TryGetValue(targetProject.Id, out var compilation))
        {
            return new CodeActionResult(
                Success: false,
                Title: actionTitle,
                Edits: [],
                ErrorMessage: $"No compilation available for project: {targetProject.Name}");
        }

        // An action computed with missing references can produce an incomplete edit, so writing one is refused
        // unless forced, and a preview says so.
        var degradedRefusal = preview
            ? null
            : SolutionChangeSafety.DegradedApplyRefusal(loaded, force, "code action");
        if (degradedRefusal != null)
            return new CodeActionResult(Success: false, Title: actionTitle, Edits: [], ErrorMessage: degradedRefusal);

        var result = await CodeActionRunner.ApplyActionAsync(
            targetProject, targetDocument, compilation,
            line, column, endLine, endColumn,
            actionTitle, preview, commitToMemory, ct).ConfigureAwait(false);

        return preview && result.Success && loaded.Degraded
            ? result with
            {
                Warning = SolutionChangeSafety.DegradedPreviewWarning(
                    loaded, "code action", "Applying it is refused unless force=true."),
            }
            : result;
    }
}
