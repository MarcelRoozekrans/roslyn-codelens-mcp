using Microsoft.CodeAnalysis;
using RoslynCodeLens.Analysis;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Tools;

public static class GetDiagnosticsLogic
{
    public static IReadOnlyList<DiagnosticInfo> Execute(LoadedSolution loaded, SymbolResolver resolver, string? project, string? severity)
    {
        return CollectCompilerDiagnostics(loaded, resolver, project, severity);
    }

    public static async Task<IReadOnlyList<DiagnosticInfo>> ExecuteAsync(
        LoadedSolution loaded,
        SymbolResolver resolver,
        string? project,
        string? severity,
        bool includeAnalyzers,
        Security.TrustStore trustStore,
        Security.AnalyzerAllowlist allowlist,
        CancellationToken ct = default)
    {
        var results = CollectCompilerDiagnostics(loaded, resolver, project, severity);

        if (!includeAnalyzers)
            return results;

        var solutionPath = loaded.Solution.FilePath;
        if (solutionPath is null || !trustStore.IsTrusted(solutionPath))
        {
            throw new McpToolException(
                ToolErrorCode.SolutionNotTrusted,
                $"Solution '{solutionPath ?? "<unknown>"}' is not trusted for analyzer execution. " +
                $"Analyzer DLLs run as in-process code, so the user must explicitly authorize them. " +
                $"Ask the user, then call the 'trust_solution' tool with this path. " +
                $"To get compiler-only diagnostics, retry with includeAnalyzers=false.",
                new { solutionPath });
        }

        var minSeverity = ParseMinSeverity(severity);
        var filter = ProjectSelector.Create(loaded.Solution, project);

        foreach (var (projectId, compilation) in loaded.Compilations)
        {
            ct.ThrowIfCancellationRequested();

            var projectName = resolver.GetProjectName(projectId);

            if (!filter.Matches(projectName))
                continue;

            var roslynProject = loaded.Solution.GetProject(projectId);
            if (roslynProject == null)
                continue;

            var analyzerDiagnostics = await AnalyzerRunner.RunAnalyzersAsync(
                roslynProject, compilation, allowlist, ct).ConfigureAwait(false);

            foreach (var diagnostic in analyzerDiagnostics)
            {
                if (diagnostic.Severity < minSeverity)
                    continue;

                var lineSpan = diagnostic.Location.GetLineSpan();
                var file = lineSpan.Path ?? "";
                var line = lineSpan.StartLinePosition.Line + 1;

                results.Add(new DiagnosticInfo(
                    diagnostic.Id,
                    diagnostic.Severity.ToString(),
                    diagnostic.GetMessage(),
                    file,
                    line,
                    projectName,
                    $"analyzer:{diagnostic.Id}"));
            }
        }

        return results;
    }

    private static DiagnosticSeverity ParseMinSeverity(string? severity)
    {
        return severity?.ToLowerInvariant() switch
        {
            null or "" => DiagnosticSeverity.Warning,
            "error" => DiagnosticSeverity.Error,
            "warning" => DiagnosticSeverity.Warning,
            "info" => DiagnosticSeverity.Info,
            "hidden" => DiagnosticSeverity.Hidden,
            _ => throw new McpToolException(
                ToolErrorCode.InvalidArgument,
                $"Unknown severity '{severity}'. Use 'error', 'warning', 'info' or 'hidden'.",
                new { severity, validSeverities = new[] { "error", "warning", "info", "hidden" } }),
        };
    }

    private static List<DiagnosticInfo> CollectCompilerDiagnostics(
        LoadedSolution loaded,
        SymbolResolver resolver,
        string? project,
        string? severity)
    {
        var filter = ProjectSelector.Create(loaded.Solution, project);
        var minSeverity = ParseMinSeverity(severity);
        var results = new List<DiagnosticInfo>();

        foreach (var (projectId, compilation) in loaded.Compilations)
        {
            var projectName = resolver.GetProjectName(projectId);

            if (!filter.Matches(projectName))
                continue;

            foreach (var diagnostic in compilation.GetDiagnostics())
            {
                // Respect `#pragma warning disable` and SuppressMessage attributes — a suppressed
                // diagnostic is not a real error from the user's perspective.
                if (diagnostic.IsSuppressed)
                    continue;

                if (diagnostic.Severity < minSeverity)
                    continue;

                var lineSpan = diagnostic.Location.GetLineSpan();
                var file = lineSpan.Path ?? "";
                var line = lineSpan.StartLinePosition.Line + 1;

                results.Add(new DiagnosticInfo(
                    diagnostic.Id,
                    diagnostic.Severity.ToString(),
                    diagnostic.GetMessage(),
                    file,
                    line,
                    projectName));
            }
        }

        return results;
    }
}
