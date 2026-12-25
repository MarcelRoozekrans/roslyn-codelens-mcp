using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tools;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests.Tools;

/// <summary>
/// get_project_health on a multi-targeted project, as in <see cref="GetProjectHealthMultiTargetFixtureTests"/>, on an
/// in-memory solution where each target framework also compiles a file of its own, so that every dimension has findings
/// attributed to each of the two project names.
/// </summary>
public class GetProjectHealthMultiTargetTests
{
    private const string Net8 = "Core(net8.0)";
    private const string NetStandard = "Core(netstandard2.1)";
    private static readonly string[] CoreProjects = [Net8, NetStandard];

    private const string SharedFile = "/repo/Core/Shared.cs";
    private const string Net8File = "/repo/Core/Net8Only.cs";
    private const string NetStandardFile = "/repo/Core/NetStandardOnly.cs";

    // One finding per dimension the composite counts, except large classes and disposable misuse,
    // in each file: a field without the underscore prefix (naming), a public method nothing calls
    // (unused), a method of cyclomatic complexity 11 (complexity), Type.GetMethod (reflection) and
    // Task.Wait (async).
    private static string Findings(string type) => $$"""
        using System.Threading.Tasks;

        namespace Core;

        public class {{type}}
        {
            private int counter;

            public void NeverCalled() { }

            public int Branchy(int x)
            {
                if (x == 1) return 1;
                if (x == 2) return 2;
                if (x == 3) return 3;
                if (x == 4) return 4;
                if (x == 5) return 5;
                if (x == 6) return 6;
                if (x == 7) return 7;
                if (x == 8) return 8;
                if (x == 9) return 9;
                if (x == 10) return 10;
                return counter;
            }

            public object? Reflect() => typeof({{type}}).GetMethod("Branchy");

            public void Block(Task task) => task.Wait();
        }
        """;

    [Fact]
    public void TargetFrameworksOfOneProjectFile_AreOneRow()
    {
        var (loaded, resolver) = CreateCore();

        var result = GetProjectHealthLogic.Execute(loaded, resolver, project: null, hotspotsPerDimension: 5);

        var entry = Assert.Single(result.Projects);
        Assert.Equal("Core", entry.Project);
        Assert.Equal(["net8.0", "netstandard2.1"], entry.TargetFrameworks!, StringComparer.Ordinal);
    }

    [Fact]
    public void Counts_AreTheFindingsOfEveryTargetFramework()
    {
        var (loaded, resolver) = CreateCore();

        var complexity = GetComplexityMetricsLogic.Execute(loaded, resolver, null, threshold: 10);
        var naming = FindNamingViolationsLogic.Execute(loaded, resolver, null);
        var (unused, _) = FindUnusedSymbolsLogic.Execute(loaded, resolver, null, includeInternal: false);
        var reflection = FindReflectionUsageLogic.Execute(loaded, resolver, symbol: null);
        var async = FindAsyncViolationsLogic.Execute(loaded, resolver).Violations;

        // Each target framework has findings of its own in every seeded dimension, so a row that
        // counted one target framework's findings only would fall short.
        foreach (var name in CoreProjects)
        {
            Assert.Contains(complexity, c => string.Equals(c.Project, name, StringComparison.Ordinal));
            Assert.Contains(naming, n => string.Equals(n.Project, name, StringComparison.Ordinal));
            Assert.Contains(unused, u => string.Equals(u.Project, name, StringComparison.Ordinal));
            Assert.Contains(async, a => string.Equals(a.Project, name, StringComparison.Ordinal));
        }
        Assert.Contains(reflection, r => string.Equals(r.File, Net8File, StringComparison.Ordinal));
        Assert.Contains(reflection, r => string.Equals(r.File, NetStandardFile, StringComparison.Ordinal));

        var entry = Assert.Single(
            GetProjectHealthLogic.Execute(loaded, resolver, project: null, hotspotsPerDimension: 100).Projects);

        Assert.Equal(complexity.Count(c => CoreProjects.Contains(c.Project, StringComparer.Ordinal)), entry.Counts.ComplexityHotspots);
        Assert.Equal(naming.Count(n => CoreProjects.Contains(n.Project, StringComparer.Ordinal)), entry.Counts.NamingViolations);
        Assert.Equal(unused.Count(u => CoreProjects.Contains(u.Project, StringComparer.Ordinal)), entry.Counts.UnusedSymbols);
        Assert.Equal(reflection.Count, entry.Counts.ReflectionUsages);
        Assert.Equal(async.Count(a => CoreProjects.Contains(a.Project, StringComparer.Ordinal)), entry.Counts.AsyncViolations);

        Assert.Equal(entry.Counts.ComplexityHotspots, entry.Hotspots.Complexity.Count);
        Assert.Equal(entry.Counts.NamingViolations, entry.Hotspots.Naming.Count);
        Assert.Equal(entry.Counts.UnusedSymbols, entry.Hotspots.Unused.Count);
        Assert.Equal(entry.Counts.ReflectionUsages, entry.Hotspots.Reflection.Count);
        Assert.Equal(entry.Counts.AsyncViolations, entry.Hotspots.Async.Count);
    }

    [Fact]
    public void Hotspots_AreTrimmedAndSortedAcrossTargetFrameworks()
    {
        // M, of complexity 13, is in the netstandard2.1-only file, and the rows' findings are gathered net8.0 first,
        // so M can only lead the hotspots if they are sorted across both target frameworks. With net8.0's findings
        // missing, the count would be 2, NetStandardWidget.Branchy and M; with netstandard2.1's, M would be absent.
        var (loaded, resolver) = CreateCore(
            netStandardExtra: "public class Deeper { public int M(int x) { if (x == 1) return 1; if (x == 2) return 2; if (x == 3) return 3; if (x == 4) return 4; if (x == 5) return 5; if (x == 6) return 6; if (x == 7) return 7; if (x == 8) return 8; if (x == 9) return 9; if (x == 10) return 10; if (x == 11) return 11; if (x == 12) return 12; return 0; } }");

        var entry = Assert.Single(
            GetProjectHealthLogic.Execute(loaded, resolver, project: null, hotspotsPerDimension: 2).Projects);

        Assert.True(entry.Counts.ComplexityHotspots > 2);
        Assert.Equal(2, entry.Hotspots.Complexity.Count);
        Assert.Equal("M", entry.Hotspots.Complexity[0].MethodName);
        Assert.Equal(NetStandard, entry.Hotspots.Complexity[0].Project);
        Assert.True(entry.Hotspots.Complexity[0].Complexity > entry.Hotspots.Complexity[1].Complexity);
    }

    [Theory]
    [InlineData("Core")]
    [InlineData("core")]
    [InlineData(Net8)]
    [InlineData("core(NETSTANDARD2.1)")]
    public void ProjectFilter_ProjectOrTargetFrameworkName_CountsEveryTargetFramework(string filter)
    {
        var (loaded, resolver) = CreateCore();
        var unfiltered = Assert.Single(
            GetProjectHealthLogic.Execute(loaded, resolver, project: null, hotspotsPerDimension: 5).Projects);

        var entry = Assert.Single(
            GetProjectHealthLogic.Execute(loaded, resolver, project: filter, hotspotsPerDimension: 5).Projects);

        Assert.Equal("Core", entry.Project);
        Assert.Equal(unfiltered.Counts, entry.Counts);
    }

    [Theory]
    [InlineData("Cor")]
    [InlineData("Core(net9.0)")]
    [InlineData("net8.0")]
    public void ProjectFilter_NoProjectOrTargetFrameworkOfThatName_IsInvalidArgument(string filter)
    {
        var (loaded, resolver) = CreateCore();

        var error = Assert.Throws<McpToolException>(
            () => GetProjectHealthLogic.Execute(loaded, resolver, project: filter, hotspotsPerDimension: 5));

        Assert.Equal(ToolErrorCode.InvalidArgument, error.Code);
    }

    [Fact]
    public void ProjectsOfDifferentFiles_StayApart_EvenWithTheSameName()
    {
        // Two project files that each target one framework. Their names look like target framework
        // names but they are different projects, so neither is renamed nor merged.
        var (loaded, resolver) = Create(
            ("Core(net8.0)", "/repo/a/Core.csproj", [(SharedFile, Findings("Widget"))]),
            ("Core(net9.0)", "/repo/b/Core.csproj", [("/repo/b/Other.cs", Findings("Gadget"))]));

        var result = GetProjectHealthLogic.Execute(loaded, resolver, project: null, hotspotsPerDimension: 5);

        Assert.Equal(["Core(net8.0)", "Core(net9.0)"], result.Projects.Select(p => p.Project), StringComparer.Ordinal);
        Assert.All(result.Projects, p => Assert.Null(p.TargetFrameworks));
        Assert.All(result.Projects, p => Assert.NotEqual(0, p.Counts.UnusedSymbols));
    }

    [Fact]
    public void SingleProjectWithParenthesesInItsName_KeepsItsName()
    {
        var (loaded, resolver) = Create(("Tools(legacy)", "/repo/Tools/Tools.csproj", [(SharedFile, Findings("Widget"))]));

        var entry = Assert.Single(
            GetProjectHealthLogic.Execute(loaded, resolver, project: null, hotspotsPerDimension: 5).Projects);

        Assert.Equal("Tools(legacy)", entry.Project);
        Assert.Null(entry.TargetFrameworks);
        Assert.NotEqual(0, entry.Counts.UnusedSymbols);
    }

    [Theory]
    [InlineData("Core", "Core2")]
    [InlineData("Core()", "Core(net8.0)")]
    [InlineData("Core(net8.0)x", "Core(net8.0)")]
    [InlineData("(net8.0)", "(netstandard2.1)")]
    public void ProjectsOfOneFileWithoutATargetFrameworkInTheName_StayApart(string first, string second)
    {
        // Only "<name>(<target framework>)" names a target framework's project: an empty name or target framework,
        // or text after the parentheses, does not.
        var (loaded, resolver) = Create(
            (first, "/repo/Core/Core.csproj", [(SharedFile, Findings("Widget"))]),
            (second, "/repo/Core/Core.csproj", [(SharedFile, Findings("Widget"))]));

        var result = GetProjectHealthLogic.Execute(loaded, resolver, project: null, hotspotsPerDimension: 5);

        Assert.Equal(
            new[] { first, second }.Order(StringComparer.Ordinal),
            result.Projects.Select(p => p.Project),
            StringComparer.Ordinal);
        Assert.All(result.Projects, p => Assert.Null(p.TargetFrameworks));
    }

    [Fact]
    public void ProjectsWithoutAFilePath_StayApart()
    {
        // In-memory projects have no project file to share, so nothing says they are one project.
        var (loaded, resolver) = Create(
            (Net8, null, [(SharedFile, Findings("Widget"))]),
            (NetStandard, null, [(SharedFile, Findings("Widget"))]));

        var result = GetProjectHealthLogic.Execute(loaded, resolver, project: null, hotspotsPerDimension: 5);

        Assert.Equal(CoreProjects, result.Projects.Select(p => p.Project), StringComparer.Ordinal);
        Assert.All(result.Projects, p => Assert.Null(p.TargetFrameworks));
    }

    /// <summary>Core targets net8.0 and netstandard2.1: Shared.cs is in both, and each has one file of its own.</summary>
    private static (LoadedSolution Loaded, SymbolResolver Resolver) CreateCore(string? netStandardExtra = null)
    {
        (string, string)[] netStandardFiles = netStandardExtra is null
            ? [(SharedFile, Findings("Widget")), (NetStandardFile, Findings("NetStandardWidget"))]
            : [(SharedFile, Findings("Widget")), (NetStandardFile, Findings("NetStandardWidget")), ("/repo/Core/Extra.cs", "namespace Core;\n" + netStandardExtra)];
        return Create(
            (Net8, "/repo/Core/Core.csproj", [(SharedFile, Findings("Widget")), (Net8File, Findings("Net8Widget"))]),
            (NetStandard, "/repo/Core/Core.csproj", netStandardFiles));
    }

    /// <summary>
    /// One project per entry, the way MSBuildWorkspace loads a multi-targeted project: the same
    /// project file and assembly name for each target framework, with the framework in the name.
    /// </summary>
    private static (LoadedSolution Loaded, SymbolResolver Resolver) Create(
        params (string Name, string? FilePath, (string Path, string Source)[] Files)[] projects)
    {
        var solution = new AdhocWorkspace().CurrentSolution;
        foreach (var (name, filePath, files) in projects)
        {
            var id = ProjectId.CreateNewId();
            solution = solution.AddProject(ProjectInfo.Create(
                    id, VersionStamp.Create(), name, assemblyName: "Core", LanguageNames.CSharp, filePath: filePath,
                    compilationOptions: new CSharpCompilationOptions(
                        OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable))
                .WithMetadataReferences([TestReferences.CoreLib]));
            foreach (var (path, source) in files)
                solution = solution.AddDocument(DocumentId.CreateNewId(id), Path.GetFileName(path), source, filePath: path);
        }

        var compilations = new ConcurrentDictionary<ProjectId, Compilation>();
        foreach (var project in solution.Projects)
        {
            var compilation = project.GetCompilationAsync().GetAwaiter().GetResult()!;
            // Valid code only: a compile error would make the findings asserted on above unreliable.
            Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
            compilations[project.Id] = compilation;
        }

        var loaded = new LoadedSolution { Solution = solution, Compilations = compilations };
        return (loaded, new SymbolResolver(loaded));
    }
}
