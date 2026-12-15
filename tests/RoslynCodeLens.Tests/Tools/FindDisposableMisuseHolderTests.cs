using Microsoft.CodeAnalysis;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tools;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests.Tools;

/// <summary>
/// Issue 690: a disposable that moves between locals, loop passes and containers, and delegates
/// that run at once. Each method of <see cref="Source"/> is one case, and every rule has a
/// "still reported" control beside it.
/// </summary>
public class FindDisposableMisuseHolderTests
{
    private const string Source = """
        using System;
        using System.Collections.Generic;
        using System.IO;
        using System.Threading.Tasks;

        namespace Holders;

        public sealed class Cases
        {
            private Stream? _stream;

            // A delegate passed straight to Task.Run, List<T>.ForEach, Array.ForEach or a
            // Parallel method runs, so the disposal in it releases the value at that call.
            public void StoredOrDisposedByTaskRun(bool k)
            {
                var s = new MemoryStream();
                if (k) _stream = s; else Task.Run(() => s.Dispose());
            }

            public void StoredOrDisposedByListForEach(bool k, List<int> xs)
            {
                var s = new MemoryStream();
                if (k) _stream = s; else xs.ForEach(_ => s.Dispose());
            }

            public void StoredOrDisposedByArrayForEach(bool k, int[] xs)
            {
                var s = new MemoryStream();
                if (k) _stream = s; else Array.ForEach(xs, _ => s.Dispose());
            }

            public void StoredOrDisposedByParallelInvokeGroup(bool k)
            {
                var s = new MemoryStream();
                if (k) _stream = s; else Parallel.Invoke(s.Dispose);
            }

            // ForEach runs the delegate before it returns, so a later write does not matter.
            public void DisposedByForEachThenCleared(List<int> xs)
            {
                var s = new MemoryStream();
                xs.ForEach(_ => s.Dispose());
                s = null!;
            }

            // Control: Task.Run runs the delegate later, when `s` may already be null.
            public void StoredOrDisposedByTaskRunThenCleared(bool k)
            {
                var s = new MemoryStream();
                if (k) _stream = s; else Task.Run(() => s.Dispose());
                s = null!;
            }

            // Control: a delegate kept in a local is neither run at once nor stored.
            public void StoredOrDisposedByInvokedLocalDelegate(bool k)
            {
                var s = new MemoryStream();
                if (k) _stream = s; else { Action a = () => s.Dispose(); a(); }
            }
        }
        """;

    private static readonly Lazy<(LoadedSolution Loaded, FindDisposableMisuseResult Result)> Analysis = new(() =>
    {
        var loaded = Load(Source);
        return (loaded, FindDisposableMisuseLogic.Execute(loaded, new SymbolResolver(loaded)));
    });

    private static LoadedSolution Load(string source)
        => WithoutTestFrameworks(RenameTestWorkspace.Create(
            RenameTestWorkspaceOptions.FrameworkReferences, ("Holders.cs", source)).Loaded);

    // The framework closure of the test host holds xunit, which would make the project a test
    // project, and the tool skips those. Only the BCL is kept.
    private static LoadedSolution WithoutTestFrameworks(LoadedSolution loaded)
    {
        var project = loaded.Solution.Projects.Single();
        var bcl = project.MetadataReferences.Where(r =>
        {
            var name = Path.GetFileNameWithoutExtension(((PortableExecutableReference)r).FilePath!);
            return name.StartsWith("System", StringComparison.Ordinal)
                || name is "mscorlib" or "netstandard" or "Microsoft.CSharp";
        });
        var solution = project.WithMetadataReferences(bcl).Solution;
        var compilations = new System.Collections.Concurrent.ConcurrentDictionary<ProjectId, Compilation>();
        compilations[project.Id] = solution.GetProject(project.Id)!.GetCompilationAsync().GetAwaiter().GetResult()!;
        return new LoadedSolution { Solution = solution, Compilations = compilations };
    }

    [Fact]
    public void SourceCompiles() => Assert.Empty(Errors(Analysis.Value.Loaded));

    private static List<string> Errors(LoadedSolution loaded)
        => loaded.Compilations.Values
            .SelectMany(c => c.GetDiagnostics())
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.ToString())
            .ToList();

    [Theory]
    [InlineData("StoredOrDisposedByTaskRun")]
    [InlineData("StoredOrDisposedByListForEach")]
    [InlineData("StoredOrDisposedByArrayForEach")]
    [InlineData("StoredOrDisposedByParallelInvokeGroup")]
    [InlineData("DisposedByForEachThenCleared")]
    public void Released_IsNotReported(string method) => Assert.Empty(HitsIn(method));

    [Theory]
    [InlineData("StoredOrDisposedByTaskRunThenCleared", "s = new MemoryStream()")]
    [InlineData("StoredOrDisposedByInvokedLocalDelegate", "s = new MemoryStream()")]
    public void Kept_IsReportedAsNotDisposed(string method, string snippet)
    {
        var hit = Assert.Single(HitsIn(method));
        Assert.Equal(DisposableMisusePattern.DisposableNotDisposed, hit.Pattern);
        Assert.Equal(DisposableMisuseSeverity.Warning, hit.Severity);
        Assert.Equal(snippet, hit.Snippet);
    }

    private static List<DisposableMisuseViolation> HitsIn(string method)
        => Analysis.Value.Result.Violations
            .Where(v => string.Equals(v.ContainingMethod, $"Cases.{method}", StringComparison.Ordinal))
            .ToList();
}
