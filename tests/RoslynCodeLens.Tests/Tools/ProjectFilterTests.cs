using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reflection;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using ModelContextProtocol.Server;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tests.Fixtures;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests.Tools;

/// <summary>
/// Every tool with a <c>project</c> filter applies one rule (#748): the project's name or the name of one of its target
/// frameworks, ignoring case, and a filter that names no project is an error, not an empty result.
/// </summary>
/// <remarks>
/// <c>Lib</c> and <c>Suite</c> each target two frameworks. <c>Lib.Extra</c> and <c>Suite.Extra</c> hold the same code, so
/// a filter that matches part of a name returns their findings too.
/// </remarks>
public sealed class ProjectFilterTests : IDisposable
{
    private const string Net8 = "net8.0";
    private const string NetStandard = "netstandard2.1";

    private static readonly Dictionary<string, (string Project, Func<LoadedSolution, SymbolResolver, string?, Task<IEnumerable<string>>> Run)> Filtered =
        new(StringComparer.Ordinal)
        {
            ["find_unused_symbols"] = ("Lib", Sync((l, r, p) =>
                FindUnusedSymbolsLogic.Execute(l, r, p, includeInternal: false).Items.Select(i => i.Project))),
            ["find_large_classes"] = ("Lib", Sync((l, r, p) =>
                FindLargeClassesLogic.Execute(l, r, p, maxMembers: 2, maxLines: 500).Select(i => i.Project))),
            ["find_god_objects"] = ("Lib", Sync((l, r, p) =>
                FindGodObjectsLogic.Execute(l, r, p, 1, 1, 1, 0, 0).Types.Select(i => i.Project))),
            ["find_obsolete_usage"] = ("Lib", Sync((l, r, p) =>
                FindObsoleteUsageLogic.Execute(l, r, p, errorOnly: false).Groups.SelectMany(g => g.Usages).Select(u => u.Project))),
            ["get_source_generators"] = ("Lib", async (l, _, p) =>
                (await GetSourceGeneratorsLogic.ExecuteAsync(l, p)).Select(i => i.Project)),
            ["get_test_summary"] = ("Suite", Sync((l, r, p) =>
                GetTestSummaryLogic.Execute(l, r, p).Projects.Select(i => i.Project))),
            ["get_diagnostics"] = ("Lib", Sync((l, r, p) =>
                GetDiagnosticsLogic.Execute(l, r, p, severity: null).Select(i => i.Project))),
            ["find_naming_violations"] = ("Lib", Sync((l, r, p) =>
                FindNamingViolationsLogic.Execute(l, r, p).Select(i => i.Project))),
            ["get_complexity_metrics"] = ("Lib", Sync((l, r, p) =>
                GetComplexityMetricsLogic.Execute(l, r, p, threshold: 1).Select(i => i.Project))),
            ["get_nuget_dependencies"] = ("Lib", Sync((l, _, p) =>
                GetNugetDependenciesLogic.Execute(l, p)!.Packages.Select(i => i.Project))),
        };

    private readonly string _root = Directory.CreateTempSubdirectory("codelens-748-").FullName;
    private readonly LoadedSolution _loaded;
    private readonly SymbolResolver _resolver;

    public ProjectFilterTests()
    {
        var solution = new AdhocWorkspace().CurrentSolution;
        solution = AddProject(solution, "Lib", $"Lib({Net8})", "Newtonsoft.Json", Widget);
        solution = AddProject(solution, "Lib", $"Lib({NetStandard})", "Newtonsoft.Json", Widget);
        solution = AddProject(solution, "Lib.Extra", "Lib.Extra", "Newtonsoft.Json", Widget);
        solution = AddProject(solution, "Suite", $"Suite({Net8})", "xunit", TestClass);
        solution = AddProject(solution, "Suite", $"Suite({NetStandard})", "xunit", TestClass);
        solution = AddProject(solution, "Suite.Extra", "Suite.Extra", "xunit", TestClass);

        _loaded = new LoadedSolution
        {
            Solution = solution,
            Compilations = new ConcurrentDictionary<ProjectId, Compilation>(solution.Projects.Select(
                p => KeyValuePair.Create(p.Id, p.GetCompilationAsync().GetAwaiter().GetResult()!))),
        };
        Assert.All(_loaded.Compilations.Values, c =>
            Assert.DoesNotContain(c.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error));
        _resolver = new SymbolResolver(_loaded);
    }

    public static TheoryData<string> FilteredTools => new(Filtered.Keys);

    [Fact]
    public void EveryToolWithAProjectArgument_IsCoveredHere()
    {
        var tools = typeof(GetDiagnosticsTool).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static))
            .Where(m => m.GetParameters().Any(p => string.Equals(p.Name, "project", StringComparison.Ordinal)))
            .Select(m => m.GetCustomAttribute<McpServerToolAttribute>()?.Name)
            .OfType<string>();

        Assert.Equal(
            Filtered.Keys.Concat(["get_project_dependencies", "get_project_health"]).Order(StringComparer.Ordinal),
            tools.Order(StringComparer.Ordinal),
            StringComparer.Ordinal);
    }

    [Theory]
    [MemberData(nameof(FilteredTools))]
    public async Task ProjectName_SelectsItsTargetFrameworksAndNoOtherProject(string tool)
    {
        var (project, run) = Filtered[tool];

        // Without a filter the other project has findings, so leaving them out is the filter's work.
        Assert.Contains($"{project}.Extra", await run(_loaded, _resolver, null), StringComparer.Ordinal);

        var projects = (await run(_loaded, _resolver, project)).ToList();

        Assert.NotEmpty(projects);
        Assert.All(projects, p => Assert.Contains(p, new[] { $"{project}({Net8})", $"{project}({NetStandard})" }, StringComparer.Ordinal));
    }

    // Both frameworks: the type index lists a type of a multi-targeted project once, for the first framework, so a
    // filter for the other one used to find nothing.
    [Theory]
    [MemberData(nameof(FilteredTools))]
    public async Task TargetFrameworkName_SelectsThatFrameworkOnly(string tool)
    {
        var (project, run) = Filtered[tool];

        foreach (var framework in new[] { Net8, NetStandard })
        {
            var name = $"{project}({framework})";

            var projects = (await run(_loaded, _resolver, name.ToUpperInvariant())).ToList();

            Assert.NotEmpty(projects);
            Assert.All(projects, p => Assert.Equal(name, p));
        }
    }

    // The two frameworks compile different versions of one type, and each has a type the other lacks.
    [Theory]
    [InlineData("Demo", new[] { "Demo.OnlyNet8", "Demo.OnlyNetStandard", "Demo.Shared" })]
    [InlineData($"Demo({Net8})", new[] { "Demo.OnlyNet8", "Demo.Shared" })]
    [InlineData($"Demo({NetStandard})", new[] { "Demo.OnlyNetStandard", "Demo.Shared" })]
    public void TypesOfTheSelectedFrameworks_AreListedOnce(string filter, string[] expected)
    {
        var (loaded, resolver) = CreateDemo();

        var types = FindLargeClassesLogic.Execute(loaded, resolver, filter, maxMembers: 0, maxLines: 0);

        Assert.Equal(expected, types.Select(t => t.TypeName).Order(StringComparer.Ordinal), StringComparer.Ordinal);
    }

    [Theory]
    [InlineData(Net8, "Demo.Shared.InNet8")]
    [InlineData(NetStandard, "Demo.Shared.InNetStandard")]
    public void TargetFrameworkName_ChecksTheTypeAsThatFrameworkCompilesIt(string framework, string expected)
    {
        var (loaded, resolver) = CreateDemo();

        var (items, _) = FindUnusedSymbolsLogic.Execute(loaded, resolver, $"Demo({framework})", includeInternal: false);

        // Shared itself is used, so its members are checked one by one.
        Assert.Equal([expected], items.Select(i => i.SymbolName).Where(n => n.StartsWith("Demo.Shared", StringComparison.Ordinal)));
    }

    private static (LoadedSolution Loaded, SymbolResolver Resolver) CreateDemo()
        => RenameTestWorkspace.CreateMultiTargeted(
            "Demo", [(Net8, ["NET8_0"]), (NetStandard, ["NETSTANDARD2_1"])],
            ("Demo/Shared.cs", """
                namespace Demo;

                public class Shared
                {
                #if NET8_0
                    public void InNet8() { }
                #else
                    public void InNetStandard() { }
                #endif
                }

                #if NET8_0
                public class OnlyNet8 { public Shared Make() => new(); }
                #else
                public class OnlyNetStandard { public Shared Make() => new(); }
                #endif
                """));

    [Theory]
    [MemberData(nameof(FilteredTools))]
    public async Task NameOfNoProject_IsInvalidArgumentListingTheProjects(string tool)
    {
        var (project, run) = Filtered[tool];

        // Part of a name, a framework the project does not target, and no name at all.
        foreach (var filter in new[] { project[..^1], $"{project}(net9.0)", "" })
        {
            var error = await Assert.ThrowsAsync<McpToolException>(() => run(_loaded, _resolver, filter));

            AssertListsProjects(error);
        }
    }

    [Theory]
    [InlineData("Li")]
    [InlineData("Lib(net9.0)")]
    [InlineData("")]
    public void GetProjectHealth_NameOfNoProject_IsInvalidArgumentListingTheProjects(string filter)
        => AssertListsProjects(Assert.Throws<McpToolException>(
            () => GetProjectHealthLogic.Execute(_loaded, _resolver, filter, hotspotsPerDimension: 5)));

    [Theory]
    [InlineData("Li")]
    [InlineData("Lib(net9.0)")]
    [InlineData("")]
    public void GetProjectDependencies_NameOfNoProject_IsInvalidArgumentListingTheProjects(string filter)
        => AssertListsProjects(Assert.Throws<McpToolException>(() => GetProjectDependenciesLogic.Execute(_loaded, filter)));

    // It used to take the first project whose file path contains the value: one target framework of Lib, or Lib.Extra.
    [Theory]
    [InlineData("lib", new[] { $"Suite({Net8})", $"Suite({NetStandard})" })]
    [InlineData("Lib.csproj", new[] { $"Suite({Net8})", $"Suite({NetStandard})" })]
    [InlineData($"Lib({Net8})", new[] { $"Suite({Net8})" })]
    [InlineData("Lib.Extra", new[] { "Suite.Extra" })]
    public void GetProjectDependencies_ProjectName_GivesTheReferencesOfItsTargetFrameworks(string project, string[] expected)
    {
        var solution = _loaded.Solution;
        foreach (var (from, to) in new[]
        {
            ("Lib.Extra", "Suite.Extra"), ($"Lib({Net8})", $"Suite({Net8})"), ($"Lib({NetStandard})", $"Suite({NetStandard})"),
        })
        {
            solution = solution.AddProjectReference(ProjectNamed(from), new ProjectReference(ProjectNamed(to)));
        }

        var graph = GetProjectDependenciesLogic.Execute(
            new LoadedSolution { Solution = solution, Compilations = _loaded.Compilations }, project);

        Assert.Equal(expected, graph.Direct.Select(d => d.Name), StringComparer.Ordinal);

        ProjectId ProjectNamed(string name) => solution.Projects.Single(p => string.Equals(p.Name, name, StringComparison.Ordinal)).Id;
    }

    // Two project files in different folders can have one name, so a project is followed by its id.
    [Fact]
    public void GetProjectDependencies_ReferencedProjectsWithTheSameName_AreBothFollowed()
    {
        var graph = GetProjectDependenciesLogic.Execute(CreateTwoCommons(), "App");

        Assert.Equal(["/a/Common.csproj", "/b/Common.csproj"], graph.Direct.Select(d => d.Path), StringComparer.Ordinal);
        Assert.Equal(["LeafA", "LeafB"], graph.Transitive.Select(d => d.Name), StringComparer.Ordinal);
    }

    // One graph for both could not say which project a reference belongs to. A path names one of them.
    [Theory]
    [InlineData("Common")]
    [InlineData("common.csproj")]
    public void GetProjectDependencies_NameOfSeveralProjectFiles_IsAmbiguousAndListsTheirPaths(string project)
    {
        var loaded = CreateTwoCommons();

        var error = Assert.Throws<McpToolException>(() => GetProjectDependenciesLogic.Execute(loaded, project));

        Assert.Equal(ToolErrorCode.AmbiguousMatch, error.Code);
        var matches = JsonSerializer.SerializeToElement(error.Details).GetProperty("matches").EnumerateArray().Select(m => m.GetString()!).ToList();
        Assert.Equal(["/a/Common.csproj", "/b/Common.csproj"], matches, StringComparer.Ordinal);
        Assert.Equal(
            ["LeafA", "LeafB"],
            matches.SelectMany(path => GetProjectDependenciesLogic.Execute(loaded, path).Direct).Select(d => d.Name),
            StringComparer.Ordinal);
    }

    /// <summary>App references two projects named Common, in folders a and b, and each references a leaf of its own.</summary>
    private static LoadedSolution CreateTwoCommons()
    {
        var solution = new AdhocWorkspace().CurrentSolution;
        var ids = new Dictionary<string, ProjectId>(StringComparer.Ordinal);
        foreach (var file in new[] { "App/App", "a/Common", "b/Common", "LeafA/LeafA", "LeafB/LeafB" })
        {
            var id = ids[file] = ProjectId.CreateNewId();
            solution = solution.AddProject(ProjectInfo.Create(
                id, VersionStamp.Create(), Path.GetFileName(file), file.Replace('/', '.'), LanguageNames.CSharp, filePath: $"/{file}.csproj"));
        }

        foreach (var (from, to) in new[]
        {
            ("App/App", "a/Common"), ("App/App", "b/Common"), ("a/Common", "LeafA/LeafA"), ("b/Common", "LeafB/LeafB"),
        })
        {
            solution = solution.AddProjectReference(ids[from], new ProjectReference(ids[to]));
        }

        return new LoadedSolution { Solution = solution, Compilations = new ConcurrentDictionary<ProjectId, Compilation>() };
    }

    // The static method is another one than the implementation, though the two have the same signature.
    [Theory]
    [InlineData(null)]
    [InlineData("Demo")]
    [InlineData($"Demo({Net8})")]
    public void FindUnusedSymbols_StaticMethodWithTheSignatureOfAnotherFrameworksImplementation_IsReported(string? filter)
    {
        var (loaded, resolver) = RenameTestWorkspace.CreateMultiTargeted(
            "Demo", [(Net8, ["NET8_0"]), (NetStandard, ["NETSTANDARD2_1"])],
            ("Demo/C.cs", """
                namespace Demo;

                public interface IRun { void Run(); }

                #if NETSTANDARD2_1
                public class C : IRun
                {
                    public void Run() { }
                }
                #else
                public class C
                {
                    public static void Run() { }
                }
                #endif

                public class Entry
                {
                    public void Go(IRun run) { run.Run(); _ = new C(); }
                }
                """));

        var (items, _) = FindUnusedSymbolsLogic.Execute(loaded, resolver, filter, includeInternal: false);

        Assert.Equal(["Demo.C.Run"], items.Select(i => i.SymbolName).Where(n => n.StartsWith("Demo.C", StringComparison.Ordinal)));
    }

    // Only netstandard2.1 calls its Run. The Run of net8.0 is another method, though the two have the same signature.
    [Theory]
    [InlineData(null, "public static void Run() { }", "C.Run();", "public void Run() { }")]
    [InlineData($"Demo({Net8})", "public static void Run() { }", "C.Run();", "public void Run() { }")]
    [InlineData(null, "public void Run() { }", "new C().Run();", "public static void Run() { }")]
    [InlineData($"Demo({Net8})", "public void Run() { }", "new C().Run();", "public static void Run() { }")]
    public void FindUnusedSymbols_MethodWithTheSignatureOfAnotherFrameworksCalledMethod_IsReported(
        string? filter, string called, string call, string uncalled)
    {
        var (loaded, resolver) = RenameTestWorkspace.CreateMultiTargeted(
            "Demo", [(Net8, ["NET8_0"]), (NetStandard, ["NETSTANDARD2_1"])],
            ("Demo/C.cs", $$"""
                namespace Demo;

                public class C
                {
                #if NETSTANDARD2_1
                    {{called}}
                #else
                    {{uncalled}}
                #endif
                }

                public class Entry
                {
                    public void Go()
                    {
                        _ = new C();
                #if NETSTANDARD2_1
                        {{call}}
                #endif
                    }
                }
                """));

        var (items, _) = FindUnusedSymbolsLogic.Execute(loaded, resolver, filter, includeInternal: false);

        Assert.Equal(["Demo.C.Run"], items.Select(i => i.SymbolName).Where(n => n.StartsWith("Demo.C", StringComparison.Ordinal)));
    }

    // One declaration, static in netstandard2.1 only, which is also the only framework that calls it.
    [Theory]
    [InlineData(null, "public\n#if NETSTANDARD2_1\nstatic\n#endif")]
    [InlineData($"Demo({Net8})", "public\n#if NETSTANDARD2_1\nstatic\n#endif")]
    [InlineData(null, "#if NETSTANDARD2_1\npublic static\n#else\npublic\n#endif")]
    [InlineData($"Demo({Net8})", "#if NETSTANDARD2_1\npublic static\n#else\npublic\n#endif")]
    public void FindUnusedSymbols_DeclarationCalledInTheFrameworkWhereItIsStatic_IsUsedInBoth(string? filter, string modifiers)
    {
        var (loaded, resolver) = RenameTestWorkspace.CreateMultiTargeted(
            "Demo", [(Net8, ["NET8_0"]), (NetStandard, ["NETSTANDARD2_1"])],
            ("Demo/C.cs", $$"""
                namespace Demo;

                public class C
                {
                {{modifiers}}
                        void Run() { }
                }

                public class Entry
                {
                    public void Go()
                    {
                        _ = new C();
                #if NETSTANDARD2_1
                        C.Run();
                #endif
                    }
                }
                """));

        var (items, _) = FindUnusedSymbolsLogic.Execute(loaded, resolver, filter, includeInternal: false);

        Assert.DoesNotContain(items, i => i.SymbolName.StartsWith("Demo.C", StringComparison.Ordinal));
    }

    // One declaration that is static in one framework only: deleting it would break the framework that uses it.
    // With every modifier under #if, the declaration starts at another position in each framework.
    [Theory]
    [InlineData(null, "public\n#if NET8_0\nstatic\n#endif")]
    [InlineData($"Demo({Net8})", "public\n#if NET8_0\nstatic\n#endif")]
    [InlineData(null, "#if NET8_0\npublic static\n#else\npublic\n#endif")]
    [InlineData($"Demo({Net8})", "#if NET8_0\npublic static\n#else\npublic\n#endif")]
    public void FindUnusedSymbols_DeclarationThatIsStaticInOneFrameworkOnly_IsUsedInBoth(string? filter, string modifiers)
    {
        var (loaded, resolver) = RenameTestWorkspace.CreateMultiTargeted(
            "Demo", [(Net8, ["NET8_0"]), (NetStandard, ["NETSTANDARD2_1"])],
            ("Demo/C.cs", $$"""
                namespace Demo;

                public interface IRun { void Run(); }

                public class C
                #if NETSTANDARD2_1
                    : IRun
                #endif
                {
                {{modifiers}}
                        void Run() { }
                }

                public class Entry
                {
                    public void Go(IRun run) { run.Run(); _ = new C(); }
                }
                """));

        var (items, _) = FindUnusedSymbolsLogic.Execute(loaded, resolver, filter, includeInternal: false);

        Assert.DoesNotContain(items, i => i.SymbolName.StartsWith("Demo.C", StringComparison.Ordinal));
    }

    // Only netstandard2.1 makes C implement IRun, and the call binds to IRun.Run, so nothing references C.Run itself.
    [Theory]
    [InlineData(null)]
    [InlineData("Demo")]
    [InlineData($"Demo({NetStandard})")]
    public void FindUnusedSymbols_InterfaceAddedByOneFramework_MakesItsImplementationUsed(string? filter)
    {
        var (loaded, resolver) = RenameTestWorkspace.CreateMultiTargeted(
            "Demo", [(Net8, ["NET8_0"]), (NetStandard, ["NETSTANDARD2_1"])],
            ("Demo/C.cs", """
                namespace Demo;

                public interface IRun { void Run(); }

                public class C
                #if NETSTANDARD2_1
                    : IRun
                #endif
                {
                    public void Run() { }
                    public void Dead() { }
                }

                public class Entry
                {
                    public void Go(IRun run) { run.Run(); _ = new C(); }
                }
                """));

        var (items, _) = FindUnusedSymbolsLogic.Execute(loaded, resolver, filter, includeInternal: false);

        Assert.Equal(["Demo.C.Dead"], items.Select(i => i.SymbolName).Where(n => n.StartsWith("Demo.C", StringComparison.Ordinal)));
    }

    private static void AssertListsProjects(McpToolException error)
    {
        Assert.Equal(ToolErrorCode.InvalidArgument, error.Code);
        var available = JsonSerializer.SerializeToElement(error.Details).GetProperty("availableProjects")
            .EnumerateArray().Select(n => n.GetString()!);
        Assert.Equal(
            [
                "Lib", $"Lib({Net8})", $"Lib({NetStandard})", "Lib.Extra",
                "Suite", $"Suite({Net8})", $"Suite({NetStandard})", "Suite.Extra",
            ],
            available,
            StringComparer.Ordinal);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    // A finding for every tool that reads production code.
    private const string Widget = """
        using System;

        namespace Repro;

        public class Widget
        {
            private int count;

            [Obsolete("Use Run.")]
            public void Old() { count++; }

            public void Run() { Old(); }
            public void Stop() { count--; }

            public void Unused()
            {
                var x = 1;
            }
        }
        """;

    private const string TestClass = """
        namespace Xunit
        {
            public sealed class FactAttribute : System.Attribute { }
        }

        namespace Repro.Tests
        {
            public class WidgetTests
            {
                [Xunit.Fact]
                public void Runs() { }
            }
        }
        """;

    /// <summary>One compilation as MSBuildWorkspace loads it: the project file on disk, with a package reference.</summary>
    private Solution AddProject(Solution solution, string project, string name, string package, string source)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_root, project)).FullName;
        var projectFile = Path.Combine(directory, project + ".csproj");
        File.WriteAllText(
            projectFile,
            $"""<Project><ItemGroup><PackageReference Include="{package}" Version="1.0.0" /></ItemGroup></Project>""");

        var id = ProjectId.CreateNewId();
        return solution
            .AddProject(ProjectInfo.Create(
                    id, VersionStamp.Create(), name, project, LanguageNames.CSharp, filePath: projectFile,
                    compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
                .WithMetadataReferences([TestReferences.CoreLib])
                .WithAnalyzerReferences([new GeneratorReference()]))
            .AddDocument(DocumentId.CreateNewId(id), "Code.cs", source, filePath: Path.Combine(directory, "Code.cs"));
    }

    private sealed class GeneratorReference : AnalyzerReference
    {
        public override string? FullPath => null;
        public override object Id => nameof(GeneratorReference);
        public override ImmutableArray<DiagnosticAnalyzer> GetAnalyzers(string language) => [];
        public override ImmutableArray<DiagnosticAnalyzer> GetAnalyzersForAllLanguages() => [];
        public override ImmutableArray<ISourceGenerator> GetGenerators(string language) => [new Generator().AsSourceGenerator()];
    }

    private sealed class Generator : IIncrementalGenerator
    {
        public void Initialize(IncrementalGeneratorInitializationContext context)
            => context.RegisterPostInitializationOutput(c => c.AddSource("Marker.g.cs", "internal static class GeneratedMarker { }"));
    }

    private static Func<LoadedSolution, SymbolResolver, string?, Task<IEnumerable<string>>> Sync(
        Func<LoadedSolution, SymbolResolver, string?, IEnumerable<string>> run)
        => (loaded, resolver, project) => Task.FromResult(run(loaded, resolver, project));
}
