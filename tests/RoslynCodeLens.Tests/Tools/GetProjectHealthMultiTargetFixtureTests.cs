using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tools;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests.Tools;

/// <summary>
/// A multi-targeted project loads as one project per target framework, named "Shared(net9.0)" and
/// "Shared(net10.0)". get_project_health reports it as one row, "Shared", that lists its target
/// frameworks and counts the findings attributed to any of them. Before, it was one row per target
/// framework: every count on whichever one the findings were attributed to, and all zeros on the others.
/// </summary>
[Collection("MultiInstanceSolution")]
public class GetProjectHealthMultiTargetFixtureTests
{
    private static readonly string[] SharedProjects = ["Shared(net10.0)", "Shared(net9.0)"];

    private readonly LoadedSolution _loaded;
    private readonly SymbolResolver _resolver;

    public GetProjectHealthMultiTargetFixtureTests(MultiInstanceSolutionFixture fixture)
    {
        _loaded = fixture.Loaded;
        _resolver = fixture.Resolver;
    }

    [Fact]
    public void MultiTargetedProject_IsOneRowListingItsTargetFrameworks()
    {
        // The fixture really loads Shared once per target framework, under these names.
        Assert.Equal(
            SharedProjects,
            _loaded.Solution.Projects.Select(p => p.Name).Where(n => n.StartsWith("Shared", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal),
            StringComparer.Ordinal);

        var result = GetProjectHealthLogic.Execute(_loaded, _resolver, project: null, hotspotsPerDimension: 5);

        // TestsMulti, also multi-targeted, is a test project and stays out on every target framework.
        Assert.Equal(["AppNet10", "AppNet9", "Shared"], result.Projects.Select(p => p.Project), StringComparer.Ordinal);
        var shared = result.Projects.Single(p => string.Equals(p.Project, "Shared", StringComparison.Ordinal));
        Assert.Equal(["net10.0", "net9.0"], shared.TargetFrameworks!, StringComparer.Ordinal);
        Assert.Null(result.Projects.Single(p => string.Equals(p.Project, "AppNet9", StringComparison.Ordinal)).TargetFrameworks);
    }

    [Fact]
    public void MultiTargetedProject_CountsTheFindingsOfEveryTargetFramework()
    {
        var (unused, _) = FindUnusedSymbolsLogic.Execute(_loaded, _resolver, project: null, includeInternal: false);
        var direct = unused.Count(u => SharedProjects.Contains(u.Project, StringComparer.Ordinal));
        Assert.NotEqual(0, direct);

        var shared = GetProjectHealthLogic.Execute(_loaded, _resolver, project: null, hotspotsPerDimension: 5)
            .Projects.Single(p => string.Equals(p.Project, "Shared", StringComparison.Ordinal));

        Assert.Equal(direct, shared.Counts.UnusedSymbols);
        Assert.Equal(direct, shared.Hotspots.Unused.Count);
    }

    [Theory]
    [InlineData("Shared")]
    [InlineData("shared")]
    [InlineData("Shared(net9.0)")]
    [InlineData("SHARED(NET10.0)")]
    public void ProjectFilter_ProjectOrTargetFrameworkName_ReturnsTheWholeProject(string filter)
    {
        var unfiltered = GetProjectHealthLogic.Execute(_loaded, _resolver, project: null, hotspotsPerDimension: 5)
            .Projects.Single(p => string.Equals(p.Project, "Shared", StringComparison.Ordinal));

        var entry = Assert.Single(
            GetProjectHealthLogic.Execute(_loaded, _resolver, project: filter, hotspotsPerDimension: 5).Projects);

        Assert.Equal("Shared", entry.Project);
        Assert.Equal(["net10.0", "net9.0"], entry.TargetFrameworks!, StringComparer.Ordinal);
        Assert.Equal(unfiltered.Counts, entry.Counts);
        Assert.NotEqual(0, entry.Counts.UnusedSymbols);
    }
}
