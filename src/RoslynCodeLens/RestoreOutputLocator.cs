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
internal sealed class RestoreOutputLocator(string? solutionPath)
{
    private readonly Dictionary<string, bool> _lacksAssetsByPath = new(SolutionLoader.PathComparer);
    private readonly Dictionary<string, string> _solutionProperties = SolutionProperties(solutionPath);
    private object? _evaluationContext;

    /// <summary>
    /// Whether restore writes an assets file for the project and that file does not exist. A project that restores
    /// through <c>packages.config</c> never has one. When MSBuild cannot evaluate the project the answer is true: the
    /// caller found no file in the usual places, and a project that lost its packages must not pass unnoticed.
    /// </summary>
    public bool LacksAssetsFile(string projectPath)
    {
        if (_lacksAssetsByPath.TryGetValue(projectPath, out var known))
            return known;

        bool lacks;
        try
        {
            lacks = EvaluateLacksAssetsFile(projectPath);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"[roslyn-codelens] Could not evaluate the restore output path of {Path.GetFileName(projectPath)}: {ex.GetType().Name}: {ex.Message}");
            lacks = true;
        }

        _lacksAssetsByPath[projectPath] = lacks;
        return lacks;
    }

    // The properties MSBuild sets when it restores or builds a solution; a project can build its paths from them.
    private static Dictionary<string, string> SolutionProperties(string? solutionPath)
    {
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(solutionPath))
            return properties;

        var fullPath = Path.GetFullPath(solutionPath);
        properties["SolutionDir"] = Path.GetDirectoryName(fullPath)! + Path.DirectorySeparatorChar;
        properties["SolutionPath"] = fullPath;
        properties["SolutionFileName"] = Path.GetFileName(fullPath);
        properties["SolutionName"] = Path.GetFileNameWithoutExtension(fullPath);
        properties["SolutionExt"] = Path.GetExtension(fullPath);
        return properties;
    }

    // Not inlined, so a failure to load the MSBuild assemblies surfaces inside the caller's try block.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool EvaluateLacksAssetsFile(string projectPath)
    {
        var context = (EvaluationContext)(_evaluationContext ??= EvaluationContext.Create(EvaluationContext.SharingPolicy.Shared));
        using var projects = new ProjectCollection();
        var instance = ProjectInstance.FromFile(projectPath, new ProjectOptions
        {
            ProjectCollection = projects,
            GlobalProperties = _solutionProperties,
            EvaluationContext = context,
            LoadSettings = ProjectLoadSettings.IgnoreMissingImports | ProjectLoadSettings.IgnoreInvalidImports
                | ProjectLoadSettings.IgnoreEmptyImports,
        });
        if (string.Equals(instance.GetPropertyValue("RestoreProjectStyle"), "PackagesConfig", StringComparison.OrdinalIgnoreCase))
            return false;

        var assetsFile = instance.GetPropertyValue("ProjectAssetsFile");
        return string.IsNullOrEmpty(assetsFile) || !File.Exists(Path.Combine(instance.Directory, assetsFile));
    }
}
