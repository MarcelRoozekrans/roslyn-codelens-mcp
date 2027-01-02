using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using RoslynCodeLens.Analysis;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tests.Fixtures;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests;

/// <summary>
/// The compilations are keyed by project ids, which are new on every load. A tool that keeps the first match must still
/// name the same project on every load (#893). One load proves nothing, so each test loads several times.
/// </summary>
public class LoadedSolutionOrderTests
{
    private const int Loads = 5;

    private const string Source = """
        namespace Demo;
        public class Shop
        {
            public event System.Action? Opened;
            public object Make() => new object();
            public void Listen() => Opened += () => { };
            public object Open() => Make();
            public object Reopen() => Make();
            public virtual void Close() { }
        }
        }
        """;

    // One file, compiled for eight target frameworks of one project.
    private static readonly (string Path, string Name)[] Frameworks =
        Enumerable.Range(0, 8).Select(i => ("/src/Lib/Lib.csproj", $"Lib(net{i}.0)")).ToArray();

    private static LoadedSolution Load(params (string? Path, string Name)[] projects)
        => Load([], projects);

    /// <param name="dependents">Projects that each reference the first of <paramref name="projects"/> and share one file.</param>
    private static LoadedSolution Load((string Path, string Name)[] dependents, params (string? Path, string Name)[] projects)
    {
        var solution = new AdhocWorkspace().CurrentSolution;
        foreach (var (path, name) in projects)
        {
            var id = ProjectId.CreateNewId();
            solution = solution
                .AddProject(ProjectInfo.Create(
                    id, VersionStamp.Default, name, "Lib", LanguageNames.CSharp, path,
                    compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
                    metadataReferences: [TestReferences.CoreLib]))
                .AddDocument(DocumentId.CreateNewId(id), "Shop.cs", Source, filePath: "/src/Lib/Shop.cs");
        }

        var library = solution.ProjectIds[0];
        foreach (var (path, name) in dependents)
        {
            var id = ProjectId.CreateNewId();
            solution = solution
                .AddProject(ProjectInfo.Create(
                    id, VersionStamp.Default, name, name, LanguageNames.CSharp, path,
                    compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
                    projectReferences: [new ProjectReference(library)],
                    metadataReferences: [TestReferences.CoreLib]))
                .AddDocument(
                    DocumentId.CreateNewId(id), "Kiosk.cs", "public class Kiosk : Demo.Shop { public override void Close() { } }",
                    filePath: "/src/Kiosk.cs");
        }

        var compilations = new ConcurrentDictionary<ProjectId, Compilation>();
        foreach (var project in solution.Projects)
            compilations[project.Id] = project.GetCompilationAsync().GetAwaiter().GetResult()!;

        return new LoadedSolution { Solution = solution, Compilations = compilations };
    }

    private static IEnumerable<LoadedSolution> LoadsInAnyOrder((string Path, string Name)[] projects)
        => Enumerable.Range(0, Loads).Select(i => Load([.. projects.Skip(i), .. projects.Take(i)]));

    private static string[] Names(LoadedSolution loaded)
        => loaded.Compilations.Keys.Select(id => loaded.Solution.GetProject(id)!.Name).ToArray();

    [Fact]
    public void Compilations_AreOrderedByProjectFileThenName()
    {
        (string, string)[] projects = [("/src/B/A.csproj", "A"), ("/src/A/Z.csproj", "Z(net9.0)"), ("/src/A/Z.csproj", "Z(net10.0)")];

        foreach (var loaded in LoadsInAnyOrder(projects))
        {
            Assert.Equal(["Z(net10.0)", "Z(net9.0)", "A"], Names(loaded));
            Assert.Equal(loaded.Compilations.Values, loaded.Compilations.Select(pair => pair.Value));
            Assert.All(loaded.Compilations, pair => Assert.Same(pair.Value, loaded.Compilations[pair.Key]));
        }
    }

    // Without a path and with equal names, the order in the solution decides.
    [Fact]
    public void Compilations_OfProjectsThatLookAlike_FollowTheSolution()
    {
        var loaded = Load(Enumerable.Repeat(((string?)null, "Same"), 8).ToArray());

        Assert.Equal(loaded.Solution.ProjectIds, loaded.Compilations.Keys);
    }

    // A compilation without a project in the solution is not lost.
    [Fact]
    public void Compilations_WithoutAProject_ComeLast()
    {
        var loaded = Load(("/src/A.csproj", "A"));
        var stray = ProjectId.CreateNewId();
        var withStray = new LoadedSolution
        {
            Solution = loaded.Solution,
            Compilations = new ConcurrentDictionary<ProjectId, Compilation>(loaded.Compilations)
            {
                [stray] = loaded.Compilations.Values.First(),
            },
        };

        Assert.Equal([loaded.Solution.ProjectIds[0], stray], withStray.Compilations.Keys);
    }

    [Fact]
    public void FindAllocations_NamesTheSameFrameworkOnEveryLoad()
    {
        foreach (var loaded in LoadsInAnyOrder(Frameworks))
        {
            var options = new FindAllocationsOptions(
                Symbol: null, Scope: "Demo", HotPathAttribute: null, Transitive: false, MaxDepth: 3, IncludeThrowPaths: false, MaxMethods: 500);

            var result = FindAllocationsLogic.Execute(loaded, new SymbolResolver(loaded), options)!;

            Assert.NotEmpty(result.Sites);
            Assert.All(result.Sites, site => Assert.Equal("Lib(net0.0)", site.Project));
        }
    }

    [Fact]
    public void FindEventSubscribers_NamesTheSameFrameworkOnEveryLoad()
    {
        foreach (var loaded in LoadsInAnyOrder(Frameworks))
        {
            var resolver = new SymbolResolver(loaded);

            var result = FindEventSubscribersLogic.Execute(loaded, resolver, new MetadataSymbolResolver(loaded, resolver), "Shop.Opened");

            Assert.Equal("Lib(net0.0)", Assert.Single(result).Project);
        }
    }

    // SymbolFinder searches the projects in an order of its own.
    [Fact]
    public void FindReferencesAndCallers_ListTheSameSitesInTheSameOrderOnEveryLoad()
    {
        foreach (var loaded in LoadsInAnyOrder(Frameworks))
        {
            var resolver = new SymbolResolver(loaded);
            var metadata = new MetadataSymbolResolver(loaded, resolver);

            var references = FindReferencesLogic.Execute(loaded, resolver, metadata, "Shop.Make").References;
            var callers = FindCallersLogic.Execute(loaded, resolver, metadata, "Shop.Make").Callers;

            Assert.Equal([(7, "Lib(net0.0)"), (8, "Lib(net0.0)")], references.Select(r => (r.Line, r.Project)));
            Assert.Equal(
                [("Shop.Open", "Lib(net0.0)"), ("Shop.Reopen", "Lib(net0.0)")], callers.Select(c => (c.Caller, c.Project)));
        }
    }

    private static async Task<KeyValuePair<string, CallGraphNode>> OneNodeBesidesTheRoot(LoadedSolution loaded, string symbol, string direction)
    {
        var resolver = new SymbolResolver(loaded);
        var graph = (await GetCallGraphLogic.ExecuteAsync(
            loaded, resolver, new MetadataSymbolResolver(loaded, resolver),
            symbol, direction, maxDepth: 2, maxNodes: 2, expandDispatch: true))!;
        return Assert.Single(direction == "callers" ? graph.Callers : graph.Callees, n => n.Key != graph.Root);
    }

    [Fact]
    public async Task GetCallGraph_KeepsTheSameCallerOnEveryLoad()
    {
        foreach (var loaded in LoadsInAnyOrder(Frameworks))
        {
            var (name, node) = await OneNodeBesidesTheRoot(loaded, "Shop.Make", "callers");

            Assert.EndsWith("Demo.Shop.Open()", name, StringComparison.Ordinal);
            Assert.Equal("Lib(net0.0)", node.Project);
        }
    }

    // Each dependent compiles its own override from one linked file, so the graph has one node for all of them.
    [Fact]
    public async Task GetCallGraph_NamesTheSameProjectForAnOverrideOnEveryLoad()
    {
        var dependents = Enumerable.Range(0, 8).Select(i => ($"/src/App{i}/App{i}.csproj", $"App{i}")).ToArray();
        for (var i = 0; i < Loads; i++)
        {
            var loaded = Load([.. dependents.Skip(i), .. dependents.Take(i)], ("/src/Lib/Lib.csproj", "Lib"));

            var (name, node) = await OneNodeBesidesTheRoot(loaded, "Shop.Close", "callees");

            Assert.EndsWith("Kiosk.Close()", name, StringComparison.Ordinal);
            Assert.Equal("App0", node.Project);
        }
    }

    // The tools agree on the project of a file that two projects compile.
    [Fact]
    public void LinkedFile_BelongsToTheProjectOfTheFirstCompilation()
    {
        foreach (var loaded in LoadsInAnyOrder([("/src/B/A.csproj", "A"), ("/src/A/Z.csproj", "Z")]))
        {
            var tree = Assert.Single(SolutionScanner.EnumerateTrees(loaded, new SymbolResolver(loaded)));

            Assert.Equal("Z", tree.ProjectName);
        }
    }
}
