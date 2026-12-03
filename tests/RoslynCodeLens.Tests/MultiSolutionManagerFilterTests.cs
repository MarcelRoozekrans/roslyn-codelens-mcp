using RoslynCodeLens;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests;

public class MultiSolutionManagerFilterTests : IClassFixture<FilterableSolutionFixture>
{
    private readonly string _slnx;

    public MultiSolutionManagerFilterTests(FilterableSolutionFixture fixture) => _slnx = fixture.SolutionPath;

    [Fact]
    public async Task LoadSolutionAsync_RepeatedCallWithDifferentFilter_ReplacesPreviousLoad()
    {
        using var manager = MultiSolutionManager.CreateEmpty();

        await manager.LoadSolutionAsync(_slnx, new ProjectFilter(new[] { "App.*" }, Array.Empty<string>()));
        var firstActiveCount = manager.Resolve(null).GetLoadedSolution().Solution.Projects.Count();

        await manager.LoadSolutionAsync(_slnx, new ProjectFilter(Array.Empty<string>(), new[] { "Sample.Unrelated" }));
        var secondActiveCount = manager.Resolve(null).GetLoadedSolution().Solution.Projects.Count();

        Assert.Equal(5, firstActiveCount);
        Assert.Equal(1, secondActiveCount);
        Assert.Single(manager.ListSolutions());   // replace, not coexist
    }
}
