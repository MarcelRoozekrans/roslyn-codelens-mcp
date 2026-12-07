using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using RoslynCodeLens.Security;

namespace RoslynCodeLens;

public static class AnalyzerRunner
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    public static async Task<ImmutableArray<Diagnostic>> RunAnalyzersAsync(
        Project project,
        Compilation compilation,
        AnalyzerAllowlist allowlist,
        CancellationToken ct)
    {
        var analyzers = GetAnalyzers(project, allowlist);
        if (analyzers.IsEmpty)
            return ImmutableArray<Diagnostic>.Empty;

        var compilationWithAnalyzers = compilation.WithAnalyzers(analyzers, GetAnalyzerOptions(project));

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(DefaultTimeout);

        try
        {
            var results = await compilationWithAnalyzers.GetAnalyzerDiagnosticsAsync(timeoutCts.Token).ConfigureAwait(false);
            return results;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ImmutableArray<Diagnostic>.Empty;
        }
    }

    /// <summary>
    /// The project's options carry its AdditionalFiles, such as BannedSymbols.txt and the PublicAPI files, and its
    /// .editorconfig analyzer options. Analyzers read both, as they do in <c>dotnet build</c>.
    /// </summary>
    /// <remarks>
    /// An additional file can be listed more than once: the PublicApiAnalyzers package adds the PublicAPI files that a
    /// project often lists itself. The compiler passes each path once, keeping the first, and MSBuildWorkspace keeps
    /// every copy. Analyzers that read a copy twice report each entry as a duplicate, so the copies are dropped here as
    /// the compiler drops them in <c>CommonCompiler.ResolveAdditionalFilesFromArguments</c>.
    /// </remarks>
    internal static AnalyzerOptions GetAnalyzerOptions(Project project)
    {
        var options = project.AnalyzerOptions;
        var seen = new HashSet<string>(PathComparer);
        var files = ImmutableArray.CreateBuilder<AdditionalText>(options.AdditionalFiles.Length);
        foreach (var file in options.AdditionalFiles)
        {
            // MSBuildWorkspace gives each additional document its full, normalized path, so two spellings of one
            // file, such as one through "..", compare equal without normalizing them here.
            if (seen.Add(file.Path))
                files.Add(file);
        }

        // Not WithAdditionalFiles: it replaces the project's .editorconfig options with empty ones.
        return files.Count == options.AdditionalFiles.Length
            ? options
            : new AnalyzerOptions(files.ToImmutable(), options.AnalyzerConfigOptionsProvider);
    }

    // The compiler compares paths case-sensitively on Unix and ignores case elsewhere (PathUtilities.PathCharEqual).
    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static ImmutableArray<DiagnosticAnalyzer> GetAnalyzers(Project project, AnalyzerAllowlist allowlist)
    {
        var analyzers = ImmutableArray.CreateBuilder<DiagnosticAnalyzer>();
        var solutionDir = Path.GetDirectoryName(project.Solution.FilePath);
        if (string.IsNullOrEmpty(solutionDir))
            return ImmutableArray<DiagnosticAnalyzer>.Empty;

        foreach (var analyzerRef in project.AnalyzerReferences)
        {
            // FullPath is null for in-memory analyzer references; treat those as not-allowed
            // unless policy is "all" (which the allowlist enforces internally).
            var path = analyzerRef.FullPath;
            if (path is null || !allowlist.IsAllowed(path, solutionDir))
                continue;

            foreach (var analyzer in analyzerRef.GetAnalyzers(project.Language))
                analyzers.Add(analyzer);
        }

        return analyzers.ToImmutable();
    }
}
