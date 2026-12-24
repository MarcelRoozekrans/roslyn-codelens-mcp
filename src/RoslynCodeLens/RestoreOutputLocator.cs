using System.Runtime.CompilerServices;
using Microsoft.Build.Definition;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Evaluation.Context;
using Microsoft.Build.Execution;

namespace RoslynCodeLens;

/// <summary>
/// Asks MSBuild where restore writes a project's <c>project.assets.json</c>. A project can move it anywhere, for
/// example with <c>MSBuildProjectExtensionsPath</c>, so its path cannot always be derived from the output paths.
/// Evaluations share one context, and each project file is evaluated once.
/// </summary>
internal sealed class RestoreOutputLocator
{
    private readonly Dictionary<string, bool> _hasAssetsByPath = new(SolutionLoader.PathComparer);
    private object? _evaluationContext;

    /// <summary>Whether the assets file MSBuild names for the project exists; false when it cannot evaluate the project.</summary>
    public bool HasAssetsFile(string projectPath)
    {
        if (_hasAssetsByPath.TryGetValue(projectPath, out var known))
            return known;

        bool exists;
        try
        {
            exists = File.Exists(EvaluateAssetsFile(projectPath));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"[roslyn-codelens] Could not evaluate the restore output path of {Path.GetFileName(projectPath)}: {ex.GetType().Name}: {ex.Message}");
            exists = false;
        }

        _hasAssetsByPath[projectPath] = exists;
        return exists;
    }

    // Not inlined, so a failure to load the MSBuild assemblies surfaces inside the caller's try block.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private string? EvaluateAssetsFile(string projectPath)
    {
        var context = (EvaluationContext)(_evaluationContext ??= EvaluationContext.Create(EvaluationContext.SharingPolicy.Shared));
        using var projects = new ProjectCollection();
        var instance = ProjectInstance.FromFile(projectPath, new ProjectOptions
        {
            ProjectCollection = projects,
            EvaluationContext = context,
            LoadSettings = ProjectLoadSettings.IgnoreMissingImports | ProjectLoadSettings.IgnoreInvalidImports
                | ProjectLoadSettings.IgnoreEmptyImports,
        });
        var assetsFile = instance.GetPropertyValue("ProjectAssetsFile");
        return string.IsNullOrEmpty(assetsFile) ? null : Path.Combine(instance.Directory, assetsFile);
    }
}
