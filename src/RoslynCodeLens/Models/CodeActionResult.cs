namespace RoslynCodeLens.Models;

/// <summary>
/// Warning is set on a successful result: on a preview when the solution loaded degraded, so the
/// edits may be incomplete, and on an apply when something non-fatal happened after the files were
/// already written, such as a failed in-memory snapshot refresh. It is kept separate from
/// ErrorMessage so that "did this fail?" stays a question about Success alone.
/// </summary>
public record CodeActionResult(
    bool Success,
    string Title,
    IReadOnlyList<TextEdit> Edits,
    string? ErrorMessage = null,
    string? Warning = null);
