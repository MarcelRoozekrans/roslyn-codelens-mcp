using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tools;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests.Tools;

/// <summary>
/// The async and disposable hotspots list the most severe findings first, as find_async_violations and
/// find_disposable_misuse do. Both severity enums declare Error before Warning, so most severe is the
/// lowest value. The lists are cut to hotspotsPerDimension, so the wrong order hides every error.
/// </summary>
[Collection("TestSolution")]
public class GetProjectHealthHotspotOrderTests
{
    private readonly LoadedSolution _loaded;
    private readonly SymbolResolver _resolver;

    public GetProjectHealthHotspotOrderTests(TestSolutionFixture fixture)
    {
        _loaded = fixture.Loaded;
        _resolver = fixture.Resolver;
    }

    private ProjectHealth Health(string project, int hotspots) =>
        Assert.Single(GetProjectHealthLogic.Execute(_loaded, _resolver, project, hotspots).Projects);

    [Fact]
    public void AsyncHotspots_ListErrorsFirstThenFileAndLine()
    {
        var hotspots = Health("AsyncFixture", 1000).Hotspots.Async;

        Assert.Contains(hotspots, a => a.Severity == AsyncViolationSeverity.Error);
        Assert.Contains(hotspots, a => a.Severity == AsyncViolationSeverity.Warning);
        Assert.Equal(
            hotspots.OrderBy(a => (int)a.Severity).ThenBy(a => a.FilePath, StringComparer.Ordinal).ThenBy(a => a.Line),
            hotspots);
    }

    [Fact]
    public void DisposableHotspots_ListErrorsFirstThenFileAndLine()
    {
        var hotspots = Health("DisposableFixture", 1000).Hotspots.Disposable;

        Assert.Contains(hotspots, d => d.Severity == DisposableMisuseSeverity.Error);
        Assert.Contains(hotspots, d => d.Severity == DisposableMisuseSeverity.Warning);
        Assert.Equal(
            hotspots.OrderBy(d => (int)d.Severity).ThenBy(d => d.FilePath, StringComparer.Ordinal).ThenBy(d => d.Line),
            hotspots);
    }

    [Fact]
    public void AsyncHotspots_CutToOne_KeepAnError()
    {
        Assert.Equal(AsyncViolationSeverity.Error, Assert.Single(Health("AsyncFixture", 1).Hotspots.Async).Severity);
    }

    [Fact]
    public void DisposableHotspots_CutToOne_KeepAnError()
    {
        Assert.Equal(DisposableMisuseSeverity.Error, Assert.Single(Health("DisposableFixture", 1).Hotspots.Disposable).Severity);
    }
}
