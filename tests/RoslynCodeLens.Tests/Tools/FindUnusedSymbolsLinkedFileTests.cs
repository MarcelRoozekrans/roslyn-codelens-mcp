using Microsoft.CodeAnalysis;
using RoslynCodeLens.Models;
using RoslynCodeLens.Tools;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests.Tools;

/// <summary>
/// Issue 724: a file that several projects compile declares its types and members once per compilation. A declaration
/// of it is unused only when none of its instances is referenced.
/// </summary>
public class FindUnusedSymbolsLinkedFileTests
{
    private const string ModelsPath = "/src/App/Models.cs";

    // No member reads a parameter: that would count as a reference to Models from its own body.
    private const string Models = """
        namespace Repro.Shared
        {
            public static class Models
            {
                public static int Make() => 1;
                public static int Make(int seed) => 2;
                public static int Other() => 2;
                public static int Count { get; set; }
                public class Inner { }
            }
        }
        """;

    private const string AppUse = """
        namespace Repro.App
        {
            public static class Entry
            {
                public static object Run() => Repro.Shared.Models.Make() + new Repro.Shared.Models.Inner().GetHashCode();
            }
        }
        """;

    private const string LibUse = """
        namespace Repro.Lib
        {
            public static class LibEntry
            {
                public static int Run() => Repro.Shared.Models.Other() + Repro.Shared.Models.Count;
            }
        }
        """;

    // The line tells Make() from Make(int).
    [Theory]
    [InlineData("Repro.Shared.Models", 3)]
    [InlineData("Repro.Shared.Models.Make", 5)]
    [InlineData("Repro.Shared.Models.Inner", 9)]
    public void DeclarationUsedOnlyByTheProjectThatOwnsTheFile_IsNotReported(string symbol, int line)
    {
        var items = Run(
            ("App", "App", [], [(ModelsPath, Models), ("/src/App/Program.cs", AppUse)]),
            ("Lib", "Lib", [], [(ModelsPath, Models)]));

        Assert.DoesNotContain(items, i => i.SymbolName == symbol && i.Line == line);
    }

    // Lib's copy of Models is judged used through App's, and its members are still walked.
    [Theory]
    [InlineData("Repro.Shared.Models.Make", 6)]
    [InlineData("Repro.Shared.Models.Other", 7)]
    [InlineData("Repro.Shared.Models.Count", 8)]
    public void UnusedMemberOfADeclarationUsedByTheProjectThatOwnsTheFile_IsReportedForEach(string symbol, int line)
    {
        var items = Run(
            ("App", "App", [], [(ModelsPath, Models), ("/src/App/Program.cs", AppUse)]),
            ("Lib", "Lib", [], [(ModelsPath, Models)]));

        Assert.Equal(["App", "Lib"], items
            .Where(i => i.SymbolName == symbol && i.Line == line)
            .Select(i => i.Project)
            .Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("Repro.Shared.Models.Make", 5)]
    [InlineData("Repro.Shared.Models.Other", 7)]
    [InlineData("Repro.Shared.Models.Count", 8)]
    [InlineData("Repro.Shared.Models.Inner", 9)]
    public void MemberUsedOnlyByOneOfTheProjects_IsNotReported(string symbol, int line)
    {
        var items = Run(
            ("App", "App", [], [(ModelsPath, Models), ("/src/App/Program.cs", AppUse)]),
            ("Lib", "Lib", [], [(ModelsPath, Models), ("/src/Lib/LibEntry.cs", LibUse)]));

        Assert.DoesNotContain(items, i => i.SymbolName == symbol && i.Line == line);
    }

    // Make(int) shares the name of the used Make() but is a declaration of its own, unused everywhere.
    [Fact]
    public void DeclarationUnusedInEveryProject_IsReportedForEach()
    {
        var items = Run(
            ("App", "App", [], [(ModelsPath, Models), ("/src/App/Program.cs", AppUse)]),
            ("Lib", "Lib", [], [(ModelsPath, Models), ("/src/Lib/LibEntry.cs", LibUse)]));

        Assert.Equal(["App", "Lib"], items
            .Where(i => i.SymbolName == "Repro.Shared.Models.Make" && i.Line == 6)
            .Select(i => i.Project)
            .Order(StringComparer.Ordinal));
    }

    // #if compiles the file into another namespace in Lib, so the instances don't share a name.
    [Fact]
    public void DeclarationCompiledUnderAnotherNamespace_IsNotReported()
    {
        const string source = """
            #if LIB
            namespace Repro.LibShared
            #else
            namespace Repro.Shared
            #endif
            {
                public static class Models { public static int Make() => 1; public static int Spare() => 2; }
            }
            """;

        var items = Run(
            ("App", "App", [], [(ModelsPath, source), ("/src/App/Program.cs", "namespace Repro.App { public static class Entry { public static int Run() => Repro.Shared.Models.Make(); } }")]),
            ("Lib", "Lib", ["LIB"], [(ModelsPath, source)]));

        Assert.DoesNotContain(items, i => i.SymbolName == "Repro.LibShared.Models");
        Assert.DoesNotContain(items, i => i.SymbolName == "Repro.LibShared.Models.Make");
        Assert.Contains(items, i => i.SymbolName == "Repro.LibShared.Models.Spare" && i.Project == "Lib");
    }

    // App uses Save only through an interface that App's own code adds to Store, so the call binds to the interface.
    [Theory]
    [InlineData("""
        namespace Repro.App
        {
            public interface ISaver { void Save(); }
            public sealed class AppStore : Repro.Shared.Store, ISaver { }
            public static class Entry { public static void Run() { ISaver s = new AppStore(); s.Save(); } }
        }
        """)]
    [InlineData("""
        namespace Repro.Shared { public partial class Store : Repro.App.ISaver { } }
        namespace Repro.App
        {
            public interface ISaver { void Save(); }
            public static class Entry { public static void Run() { ISaver s = new Repro.Shared.Store(); s.Save(); } }
        }
        """)]
    public void MemberThatImplementsAnInterfaceInOneProject_IsNotReportedInTheOther(string appSource)
    {
        const string store = "namespace Repro.Shared { public partial class Store { public void Save() { } public void Spare() { } } }";

        var items = Run(
            ("App", "App", [], [("/src/App/Store.cs", store), ("/src/App/Program.cs", appSource)]),
            ("Lib", "Lib", [], [("/src/App/Store.cs", store), ("/src/Lib/Use.cs", "namespace Repro.Lib { public static class Use { public static object Run() => new Repro.Shared.Store(); } }")]));

        Assert.DoesNotContain(items, i => i.SymbolName == "Repro.Shared.Store.Save");
        Assert.Equal(["App", "Lib"], items
            .Where(i => i.SymbolName == "Repro.Shared.Store.Spare")
            .Select(i => i.Project)
            .Order(StringComparer.Ordinal));
    }

    // App's own part of Store is exported to MEF, which composes it by reflection.
    [Fact]
    public void DeclarationFilteredInOneProject_IsNotReportedInTheOther()
    {
        const string store = "namespace Repro.Shared { public partial class Store { } }";
        const string export = """
            namespace System.ComponentModel.Composition { public sealed class ExportAttribute : System.Attribute { } }
            namespace Repro.Shared { [System.ComponentModel.Composition.Export] public partial class Store { } }
            """;

        var items = Run(
            ("App", "App", [], [("/src/App/Store.cs", store), ("/src/App/Export.cs", export)]),
            ("Lib", "Lib", [], [("/src/App/Store.cs", store), ("/src/Lib/Other.cs", "namespace Repro.Lib { public class Other { } }")]));

        Assert.DoesNotContain(items, i => i.SymbolName == "Repro.Shared.Store");
        Assert.Contains(items, i => i.SymbolName == "Repro.Lib.Other");
    }

    // Two projects can generate a document with the same path and the same text without sharing it: each compiles its
    // own copy, so using one copy doesn't use the other. Each Helper also has a hand-written part of its own.
    [Fact]
    public void GeneratedDeclarationWithTheSamePathInAnotherProject_IsStillReported()
    {
        const string generatedPath = "/src/obj/Gen/Gen.Generator/Helper.g.cs";
        var workspace = RenameTestWorkspace.WithGeneratedTree(
            RenameTestWorkspace.CreateCompilations(
                ("Alpha", "Alpha", [], [
                    ("/src/Alpha/Helper.cs", "namespace Gen { public partial class Helper { } }"),
                    ("/src/Alpha/Use.cs", "namespace Alpha { public static class Use { public static object Run() => new Gen.Helper(); } }")]),
                ("Beta", "Beta", [], [("/src/Beta/Helper.cs", "namespace Gen { public partial class Helper { } }")])),
            generatedPath, "namespace Gen { public partial class Helper { } }");

        var items = Run(workspace);

        Assert.DoesNotContain(items, i => i.SymbolName == "Gen.Helper" && i.Project == "Alpha");
        Assert.Contains(items, i => i.SymbolName == "Gen.Helper" && i.Project == "Beta");
    }

    // Instances are looked up once per name, not once per declaration: with thousands of linked types that each declare an
    // unused Dispose, a lookup that rebuilds the candidates of every declaration takes tens of seconds. The bound is far
    // above the time of a linear lookup, and it also covers binding the references, which is most of the run.
    [Fact]
    public void ManyLinkedDeclarationsWithTheSameMemberName_AreNotJudgedInQuadraticTime()
    {
        const int types = 4000;
        var shared = new System.Text.StringBuilder("namespace Perf {");
        var uses = new System.Text.StringBuilder("namespace Perf.App { public static class Use { public static object[] Run() => new object[] {");
        for (var i = 0; i < types; i++)
        {
            shared.Append($" public class C{i} {{ public void Dispose() {{ }} }}");
            uses.Append($" new Perf.C{i}(),");
        }

        var sharedSource = shared.Append(" }").ToString();
        var useSource = uses.Append(" }; } }").ToString();
        var workspace = RenameTestWorkspace.CreateCompilations(
            ("App", "App", [], [("/src/Shared.cs", sharedSource), ("/src/App/Use.cs", useSource)]),
            ("Lib", "Lib", [], [("/src/Shared.cs", sharedSource)]));

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var items = FindUnusedSymbolsLogic.Execute(workspace.Loaded, workspace.Resolver, null, includeInternal: false).Items;
        stopwatch.Stop();

        // Both instances of the last Dispose are reported, so the run reached the lookup for it.
        Assert.Equal(["App", "Lib"], items
            .Where(i => i.SymbolName == "Perf.C3999.Dispose")
            .Select(i => i.Project)
            .Order(StringComparer.Ordinal));
        Assert.DoesNotContain(items, i => i.SymbolName == "Perf.C3999");
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"took {stopwatch.Elapsed.TotalSeconds:F1} s");
    }

    private static IReadOnlyList<UnusedSymbolInfo> Run(
        params (string Name, string AssemblyName, string[] Symbols, (string FilePath, string Source)[] Files)[] compilations)
        => Run(RenameTestWorkspace.CreateCompilations(compilations));

    private static IReadOnlyList<UnusedSymbolInfo> Run((LoadedSolution Loaded, SymbolResolver Resolver) workspace)
    {
        var errors = workspace.Loaded.Compilations.Values
            .SelectMany(c => c.GetDiagnostics())
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToList();
        Assert.Empty(errors);

        return FindUnusedSymbolsLogic.Execute(workspace.Loaded, workspace.Resolver, null, includeInternal: false).Items;
    }
}
