using RoslynCodeLens;
using RoslynCodeLens.BackgroundTasks;
using RoslynCodeLens.Models;
using RoslynCodeLens.Tests.Fixtures;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests;

public class MultiSolutionManagerFilterTests : IClassFixture<FilterableSolutionFixture>
{
    private const int AllProjects = 6;
    private static readonly ProjectFilter App = new(["App.*"], []);
    private static readonly ProjectFilter Unrelated = new([], ["Sample.Unrelated"]);
    private static readonly ProjectFilter Shared = new([], ["Shared.Common"]);

    private readonly string _slnx;

    public MultiSolutionManagerFilterTests(FilterableSolutionFixture fixture) => _slnx = fixture.SolutionPath;

    [Fact]
    public async Task LoadSolutionAsync_RepeatedCallWithDifferentFilter_ReplacesPreviousLoad()
    {
        using var manager = MultiSolutionManager.CreateEmpty();

        await manager.LoadSolutionAsync(_slnx, App);
        var firstActiveCount = ProjectNames(manager).Length;

        await manager.LoadSolutionAsync(_slnx, Unrelated);

        Assert.Equal(5, firstActiveCount);
        Assert.Equal(["Sample.Unrelated"], ProjectNames(manager));
        Assert.Single(manager.ListSolutions());   // replace, not coexist
    }

    // Issue 796: the loaded solution was dropped before its replacement had loaded.
    [Fact]
    public async Task LoadSolutionAsync_FailedReplacement_KeepsTheLoadedSolution()
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        await manager.LoadSolutionAsync(_slnx, Unrelated);
        var loaded = manager.Resolve(null);

        await Assert.ThrowsAsync<McpToolException>(() =>
            manager.LoadSolutionAsync(_slnx, new ProjectFilter([], ["No.Such.Project"])));

        Assert.Same(loaded, manager.Resolve(null));
        await loaded.ForceReloadAsync();   // throws on a disposed manager
        Assert.Equal(["Sample.Unrelated"], ProjectNames(manager));
    }

    [Fact]
    public async Task LoadSolutionAsync_ReplacementThatDoesNotCompile_KeepsTheLoadedSolution()
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        await manager.LoadSolutionAsync(_slnx, Unrelated);
        var loaded = manager.Resolve(null);
        manager.OpenSolution = async (path, filter) =>
        {
            var opened = await SolutionManager.CreateAsync(path, filter);
            await opened.WaitForWarmupAsync();
            opened.FailWarmupForTest(new InvalidOperationException("compilation failed"));
            return opened;
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.LoadSolutionAsync(_slnx, App));

        Assert.Same(loaded, manager.Resolve(null));
        await loaded.ForceReloadAsync();
    }

    [Fact]
    public async Task LoadSolutionAsync_WhileTheReplacementLoads_TheLoadedSolutionAnswers()
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        await manager.LoadSolutionAsync(_slnx, Unrelated);
        string[]? duringLoad = null;
        manager.OpenSolution = (path, filter) =>
        {
            duringLoad = ProjectNames(manager);
            return SolutionManager.CreateAsync(path, filter);
        };

        await manager.LoadSolutionAsync(_slnx, App);

        Assert.Equal(["Sample.Unrelated"], duringLoad);
        Assert.Equal(5, ProjectNames(manager).Length);
    }

    [Fact]
    public async Task LoadSolutionAsync_WholeSolution_WidensAFilteredLoad_AndKeepsAWholeOne()
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        await manager.LoadSolutionAsync(_slnx, Unrelated);

        await manager.LoadSolutionAsync(_slnx, wholeSolution: true);

        var whole = manager.Resolve(null);
        Assert.Equal(AllProjects, ProjectNames(manager).Length);

        await manager.LoadSolutionAsync(_slnx, wholeSolution: true);

        Assert.Same(whole, manager.Resolve(null));
    }

    [Fact]
    public async Task LoadSolutionAsync_WholeSolution_ReplacesAWholeOneThatDidNotCompile()
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        await manager.LoadSolutionAsync(_slnx);
        var failed = manager.Resolve(null);
        await failed.WaitForWarmupAsync();
        failed.FailWarmupForTest(new InvalidOperationException("compilation failed"));

        await manager.LoadSolutionAsync(_slnx, wholeSolution: true);

        Assert.Equal(AllProjects, ProjectNames(manager).Length);
    }

    [Fact]
    public async Task ListSolutions_PathGivenInAnotherCase_StillMarksTheSolutionActive()
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        await manager.LoadSolutionAsync(_slnx, Unrelated);

        await manager.LoadSolutionAsync(_slnx.ToUpperInvariant());

        Assert.True(Assert.Single(manager.ListSolutions()).IsActive);
    }

    [Fact]
    public async Task LoadSolutionAsync_WithoutAFilter_KeepsTheFilteredLoad()
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        await manager.LoadSolutionAsync(_slnx, Unrelated);
        var filtered = manager.Resolve(null);

        await manager.LoadSolutionAsync(_slnx);

        Assert.Same(filtered, manager.Resolve(null));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoadSolutionTool_WholeSolutionWithAFilter_IsRefused(bool background)
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        using var store = new BackgroundTaskStore();

        var error = await Assert.ThrowsAsync<McpToolException>(() => LoadSolutionTool.Execute(
            manager, store, _slnx, include: ["App.*"], background: background, wholeSolution: true));

        Assert.Equal(ToolErrorCode.InvalidArgument, error.Code);
        Assert.Empty(manager.ListSolutions());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentLoads_TheLaterOneReplacesTheEarlier(bool alreadyLoaded)
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        if (alreadyLoaded)
            await manager.LoadSolutionAsync(_slnx, Shared);
        var loads = new HeldLoads(manager);
        var earlier = manager.LoadSolutionAsync(_slnx, App);
        var later = manager.LoadSolutionAsync(_slnx, Unrelated);

        loads.Finish(App);
        await earlier;
        loads.Finish(Unrelated);
        await later;

        Assert.Equal(["Sample.Unrelated"], ProjectNames(manager));
        Assert.Single(manager.ListSolutions());
    }

    // The caller of the earlier load must not take the other caller's projects for its own.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentLoads_TheEarlierOneFinishingLast_FailsAndChangesNothing(bool alreadyLoaded)
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        if (alreadyLoaded)
            await manager.LoadSolutionAsync(_slnx, Shared);
        var loads = new HeldLoads(manager);
        var earlier = manager.LoadSolutionAsync(_slnx, App);
        var later = manager.LoadSolutionAsync(_slnx, Unrelated);

        loads.Finish(Unrelated);
        await later;
        var loaded = manager.Resolve(null);
        loads.Finish(App);
        var error = await Assert.ThrowsAsync<McpToolException>(() => earlier);

        Assert.Contains("later load_solution", error.Message, StringComparison.Ordinal);
        Assert.Same(loaded, manager.Resolve(null));
        Assert.Equal(["Sample.Unrelated"], ProjectNames(manager));
    }

    // Both callers asked for the same projects, so neither has anything to be told.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConcurrentLoads_OfTheSameProjects_BothSucceedOnTheFirstToFinish(bool earlierFinishesFirst)
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        var loads = new HeldLoads(manager);
        var first = new ProjectFilter(["App.*"], ["Sample.Unrelated"]);
        var second = new ProjectFilter(["app.*"], ["Sample.Unrelated", "Sample.Unrelated"]);
        var earlier = manager.LoadSolutionAsync(_slnx, first);
        var later = manager.LoadSolutionAsync(_slnx, second);

        loads.Finish(earlierFinishesFirst ? first : second);
        await (earlierFinishesFirst ? earlier : later);
        var loaded = manager.Resolve(null);
        loads.Finish(earlierFinishesFirst ? second : first);
        await Task.WhenAll(earlier, later);

        Assert.Same(loaded, manager.Resolve(null));
    }

    // The whole solution was asked for last, although nothing had to be loaded for it.
    [Fact]
    public async Task WholeSolution_AlreadyLoadedWhole_WinsFromAnEarlierLoadStillRunning()
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        await manager.LoadSolutionAsync(_slnx);
        var loads = new HeldLoads(manager);
        var earlier = manager.LoadSolutionAsync(_slnx, App);

        await manager.LoadSolutionAsync(_slnx, wholeSolution: true);
        loads.Finish(App);

        await Assert.ThrowsAsync<McpToolException>(() => earlier);
        Assert.Equal(AllProjects, ProjectNames(manager).Length);
    }

    // A solution unloaded meanwhile leaves no later load to give way to.
    [Fact]
    public async Task EarlierLoad_AfterTheLaterOneWasUnloaded_IsInstalled()
    {
        using var manager = MultiSolutionManager.CreateEmpty();
        var loads = new HeldLoads(manager);
        var earlier = manager.LoadSolutionAsync(_slnx, App);
        var later = manager.LoadSolutionAsync(_slnx, Unrelated);
        loads.Finish(Unrelated);
        await later;
        manager.UnloadSolution(_slnx);

        loads.Finish(App);
        await earlier;

        Assert.Equal(5, ProjectNames(manager).Length);
    }

    private static string[] ProjectNames(MultiSolutionManager manager) =>
        manager.Resolve(null).GetLoadedSolution().Solution.Projects.Select(p => p.Name).ToArray();

    /// <summary>Holds each load of a manager until the test lets the one with that filter finish.</summary>
    private sealed class HeldLoads
    {
        private readonly Dictionary<ProjectFilter, TaskCompletionSource> _held = new(ReferenceEqualityComparer.Instance);

        public HeldLoads(MultiSolutionManager manager) => manager.OpenSolution = async (path, filter) =>
        {
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _held.Add(filter!, held);
            await held.Task;
            return await SolutionManager.CreateAsync(path, filter);
        };

        public void Finish(ProjectFilter filter) => _held[filter].SetResult();
    }
}
