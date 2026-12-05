using Microsoft.CodeAnalysis;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tools;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests.Tools;

/// <summary>
/// Issues 675 and 658: a disposable handed on through a call whose result is kept in a local,
/// and which paths of a method count for a hand-off. Each method of <see cref="Source"/> is one
/// case, and every rule has a "still reported" control beside it.
/// </summary>
public class FindDisposableMisusePathTests
{
    private const string Source = """
        using System;
        using System.Collections.Generic;

        namespace Paths;

        public sealed class Widget : IDisposable { public void Dispose() { } }

        public sealed class Pack : IDisposable
        {
            public Pack(Widget w) { W = w; }
            public Widget W { get; }
            public void Dispose() { }
        }

        public sealed class Cases
        {
            private List<Widget> _widgets = new();
            private Pack? _pack;
            private bool _ok;

            // 675: the result of a call that can hold the value, kept in a local and then stored.
            public void CallResultInLocalStored()
            {
                var current = _widgets;
                var widget = new Widget();
                var next = With(current, widget);
                _widgets = next;
            }

            // 675: the same, then returned.
            public List<Widget> CallResultInLocalReturned()
            {
                var widget = new Widget();
                var next = With(_widgets, widget);
                return next;
            }

            // Control: a bool computed from the value cannot hold it.
            public void KeptInBoolLocal()
            {
                var w = new Widget();
                var ok = Validate(w);
                _ok = ok;
            }

            // Control: a using local initialised by the call disposes the pack, not the widget it
            // holds, so storing the pack does not hand the widget on.
            public void CallResultInUsingLocalStored()
            {
                var w = new Widget();
                using var r = Wrap(w);
                _pack = r;
            }

            // Control: the result stays in a local that never leaves the method.
            public void CallResultInLocalNotLeaving()
            {
                var w = new Widget();
                var next = With(_widgets, w);
                next = null;
            }

            private static Pack Wrap(Widget w) => new(w);

            private static List<Widget> With(List<Widget> current, Widget w) => new(current) { w };

            private static bool Validate(Widget w) => true;
        }
        """;

    private static readonly Lazy<(LoadedSolution Loaded, FindDisposableMisuseResult Result)> Analysis = new(() =>
    {
        var loaded = Load(Source);
        return (loaded, FindDisposableMisuseLogic.Execute(loaded, new SymbolResolver(loaded)));
    });

    private static LoadedSolution Load(string source)
        => WithoutTestFrameworks(RenameTestWorkspace.Create(
            RenameTestWorkspaceOptions.FrameworkReferences, ("Paths.cs", source)).Loaded);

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
    [InlineData("CallResultInLocalStored")]
    [InlineData("CallResultInLocalReturned")]
    public void Released_IsNotReported(string method) => Assert.Empty(HitsIn(method));

    [Theory]
    [InlineData("KeptInBoolLocal", "w = new Widget()")]
    [InlineData("CallResultInUsingLocalStored", "w = new Widget()")]
    [InlineData("CallResultInLocalNotLeaving", "w = new Widget()")]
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
