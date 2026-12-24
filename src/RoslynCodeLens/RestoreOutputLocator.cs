using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Build.Definition;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Evaluation.Context;
using Microsoft.Build.Execution;

namespace RoslynCodeLens;

/// <summary>
/// Asks MSBuild whether restore should have written a <c>project.assets.json</c> for a project, and where. A project can
/// move the file anywhere, for example with <c>MSBuildProjectExtensionsPath</c>, so its path cannot always be derived
/// from the output paths. The evaluations of one instance share a context and a time limit, and each project file is
/// evaluated once.
/// </summary>
internal sealed class RestoreOutputLocator
{
    private readonly Dictionary<string, bool> _lacksAssetsByPath = new(SolutionLoader.PathComparer);
    private readonly Dictionary<string, string> _solutionProperties;
    private readonly Func<string, bool> _evaluate;
    private readonly TimeSpan _timeLimit;
    private readonly Stopwatch _evaluating = new();
    private object? _evaluationContext;
    private bool _timedOut;

    public RestoreOutputLocator(string? solutionPath)
        : this(solutionPath, evaluate: null, TimeSpan.FromSeconds(SolutionLoader.GetOpenProjectTimeoutSec()))
    {
    }

    internal RestoreOutputLocator(string? solutionPath, Func<string, bool>? evaluate, TimeSpan timeLimit)
    {
        _solutionProperties = SolutionProperties(solutionPath);
        _evaluate = evaluate ?? EvaluateLacksAssetsFile;
        _timeLimit = timeLimit;
    }

    /// <summary>
    /// Whether restore writes an assets file for the project and that file does not exist. A project that restores
    /// through <c>packages.config</c>, or whose .NET SDK import is inactive, never has one. When MSBuild cannot evaluate
    /// the project within the time limit the answer is true: the caller found no file in the usual places, and a project
    /// that lost its packages must not pass unnoticed.
    /// </summary>
    public bool LacksAssetsFile(string projectPath)
    {
        if (_lacksAssetsByPath.TryGetValue(projectPath, out var known))
            return known;

        bool lacks;
        try
        {
            lacks = EvaluateWithinTimeLimit(projectPath);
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

    // An MSBuild evaluation cannot be cancelled, so one that stalls is abandoned and its thread left behind. The limit
    // covers all projects together: after a timeout the remaining projects are not evaluated, so no evaluation ever runs
    // next to an abandoned one.
    private bool EvaluateWithinTimeLimit(string projectPath)
    {
        var left = _timeLimit - _evaluating.Elapsed;
        if (!_timedOut && left > TimeSpan.Zero)
        {
            _evaluating.Start();
            var evaluation = Task.Run(() => _evaluate(projectPath));
            var finished = Task.WaitAny([evaluation], left) == 0;
            _evaluating.Stop();
            if (finished)
                return evaluation.GetAwaiter().GetResult();
            _timedOut = true;
        }

        throw new TimeoutException($"the evaluations exceeded {_timeLimit.TotalSeconds:0.#} s.");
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
            // An SDK that cannot be resolved must fail: ignored, it would look like an inactive import.
            LoadSettings = ProjectLoadSettings.IgnoreMissingImports | ProjectLoadSettings.IgnoreInvalidImports
                | ProjectLoadSettings.IgnoreEmptyImports | ProjectLoadSettings.FailOnUnresolvedSdk,
        });
        if (!string.Equals(instance.GetPropertyValue("UsingMicrosoftNETSdk"), "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(instance.GetPropertyValue("RestoreProjectStyle"), "PackagesConfig", StringComparison.OrdinalIgnoreCase))
            return false;

        var assetsFile = instance.GetPropertyValue("ProjectAssetsFile");
        return string.IsNullOrEmpty(assetsFile) || !File.Exists(Path.Combine(instance.Directory, assetsFile));
    }
}
