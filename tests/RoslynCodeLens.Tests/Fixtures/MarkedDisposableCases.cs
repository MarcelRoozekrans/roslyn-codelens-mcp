using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests.Fixtures;

/// <summary>
/// Runs find_disposable_misuse on a source whose public methods of the class <c>Cases</c> are the
/// cases. A line ending in <c>// leak</c> must be reported as not disposed, one ending in
/// <c>// leak twice</c> for two values, and one ending in <c>// handed</c> as transferred; every
/// other line of a case must not be reported.
/// </summary>
internal sealed class MarkedDisposableCases
{
    private readonly Dictionary<string, List<string>> _expected;
    private readonly Lazy<(LoadedSolution Loaded, FindDisposableMisuseResult Result)> _analysis;

    public MarkedDisposableCases(string source)
    {
        _expected = ExpectedByCase(source);
        _analysis = new(() =>
        {
            var loaded = Load(source);
            return (loaded, FindDisposableMisuseLogic.Execute(loaded, new SymbolResolver(loaded)));
        });
    }

    public IEnumerable<string> Names => _expected.Keys;

    public IReadOnlyList<DisposableMisuseViolation> Violations => _analysis.Value.Result.Violations;

    public IEnumerable<string> CompileErrors()
        => _analysis.Value.Loaded.Compilations.Values
            .SelectMany(c => c.GetDiagnostics())
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.ToString());

    public List<string> Expected(string method) => _expected[method];

    public List<string> Actual(string method)
        => Violations
            .Where(v => string.Equals(v.ContainingMethod, $"Cases.{method}", StringComparison.Ordinal))
            .OrderBy(v => v.Line)
            .Select(v => $"{v.Line}: {v.Pattern} {v.Severity}")
            .ToList();

    // The framework closure of the test host holds xunit, which would make the project a test
    // project, and the tool skips those. Only the BCL is kept.
    private static LoadedSolution Load(string source)
    {
        var loaded = RenameTestWorkspace.Create(
            RenameTestWorkspaceOptions.FrameworkReferences, ("Cases.cs", source)).Loaded;
        var project = loaded.Solution.Projects.Single();
        var bcl = project.MetadataReferences.Where(r =>
        {
            var name = Path.GetFileNameWithoutExtension(((PortableExecutableReference)r).FilePath!);
            return name.StartsWith("System", StringComparison.Ordinal) || name is "mscorlib" or "netstandard";
        });
        var solution = project.WithMetadataReferences(bcl).Solution;
        var compilations = new ConcurrentDictionary<ProjectId, Compilation>();
        compilations[project.Id] = solution.GetProject(project.Id)!.GetCompilationAsync().GetAwaiter().GetResult()!;
        return new LoadedSolution { Solution = solution, Compilations = compilations };
    }

    // The marked lines of each public method of `Cases`, in source order.
    private static Dictionary<string, List<string>> ExpectedByCase(string source)
    {
        var cases = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var lines = source.Split('\n');
        List<string>? current = null;
        for (var i = Array.FindIndex(lines, l => l.Contains("class Cases", StringComparison.Ordinal)); i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd();
            if (line.StartsWith("    public ", StringComparison.Ordinal))
                cases.Add(MethodNameIn(line), current = []);
            else if (line.EndsWith("// leak", StringComparison.Ordinal))
                current!.Add($"{i + 1}: DisposableNotDisposed Warning");
            else if (line.EndsWith("// leak twice", StringComparison.Ordinal))
                current!.AddRange(Enumerable.Repeat($"{i + 1}: DisposableNotDisposed Warning", 2));
            else if (line.EndsWith("// handed", StringComparison.Ordinal))
                current!.Add($"{i + 1}: OwnershipTransferred Info");
        }

        return cases;
    }

    // The word before the parameter list; a tuple return type has a parenthesis of its own.
    private static string MethodNameIn(string line)
    {
        var match = Regex.Match(line, @" (\w+)(<[\w, ]+>)?\(", RegexOptions.None, TimeSpan.FromSeconds(1));
        Assert.True(match.Success, $"No method name in: {line}");
        return match.Groups[1].Value;
    }
}
