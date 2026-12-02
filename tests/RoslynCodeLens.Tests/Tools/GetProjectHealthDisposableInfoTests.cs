using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tools;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests.Tools;

/// <summary>
/// find_disposable_misuse reports a value handed to an owning wrapper as OwnershipTransferred at
/// Info. That is not misuse, so get_project_health must neither count it nor let it, sorting by
/// severity, take a hotspot slot from a real warning.
/// </summary>
[Collection("TestSolution")]
public class GetProjectHealthDisposableInfoTests
{
    private const string Project = "DisposableFixture";

    private readonly LoadedSolution _loaded;
    private readonly SymbolResolver _resolver;

    public GetProjectHealthDisposableInfoTests(TestSolutionFixture fixture)
    {
        _loaded = fixture.Loaded;
        _resolver = fixture.Resolver;
    }

    [Fact]
    public void InfoFindings_AreLeftOutOfTheDisposableCount()
    {
        var direct = DirectFindings();
        Assert.Contains(direct, v => v.Severity == DisposableMisuseSeverity.Info);

        var entry = Assert.Single(
            GetProjectHealthLogic.Execute(_loaded, _resolver, project: Project, hotspotsPerDimension: 5).Projects);

        Assert.Equal(
            direct.Count(v => v.Severity != DisposableMisuseSeverity.Info),
            entry.Counts.DisposableMisuse);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(1000)]
    public void InfoFindings_AreLeftOutOfTheDisposableHotspots(int hotspots)
    {
        Assert.Contains(DirectFindings(), v => v.Severity == DisposableMisuseSeverity.Info);

        var entry = Assert.Single(
            GetProjectHealthLogic.Execute(_loaded, _resolver, project: Project, hotspotsPerDimension: hotspots).Projects);

        Assert.NotEmpty(entry.Hotspots.Disposable);
        Assert.DoesNotContain(entry.Hotspots.Disposable, v => v.Severity == DisposableMisuseSeverity.Info);
        Assert.DoesNotContain(entry.Hotspots.Disposable, v => v.Pattern == DisposableMisusePattern.OwnershipTransferred);
    }

    private List<DisposableMisuseViolation> DirectFindings()
        => FindDisposableMisuseLogic.Execute(_loaded, _resolver).Violations
            .Where(v => string.Equals(v.Project, Project, StringComparison.Ordinal))
            .ToList();
}
