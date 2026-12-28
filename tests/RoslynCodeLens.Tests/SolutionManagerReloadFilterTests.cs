using System.Text.Json;
using Microsoft.CodeAnalysis;
using RoslynCodeLens;
using RoslynCodeLens.BackgroundTasks;
using RoslynCodeLens.Models;
using RoslynCodeLens.Tests.Fixtures;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests;

/// <summary>
/// Issue 778: a solution loaded with a <see cref="ProjectFilter"/> keeps it through both ways of reopening the
/// solution, rebuild_solution and the full reload a structural file change asks for.
/// </summary>
public class SolutionManagerReloadFilterTests(FilterableSolutionFixture fixture) : IClassFixture<FilterableSolutionFixture>
{
    private static readonly string[] Unrelated = ["Sample.Unrelated"];

    [Fact]
    public async Task ForceReload_OfAFilteredLoad_KeepsTheFilter()
    {
        using var manager = await LoadUnrelatedAsync();

        var (projectCount, _) = await manager.ForceReloadAsync();

        Assert.Equal(1, projectCount);
        Assert.Equal(Unrelated, ProjectNames(manager));
    }

    [Fact]
    public async Task FullReloadAfterAProjectFileChange_OfAFilteredLoad_KeepsTheFilter()
    {
        using var manager = await LoadUnrelatedAsync();
        var before = manager.GetLoadedSolution().Solution;

        // A changed project file cannot be applied in place, so the next query reopens the solution.
        manager.SimulateFileChangeForTest(Path.Combine(
            Path.GetDirectoryName(fixture.SolutionPath)!, "Sample.Unrelated", "Sample.Unrelated.csproj"));
        var names = ProjectNames(manager);

        Assert.NotEqual(before.Id, manager.GetLoadedSolution().Solution.Id);
        Assert.Equal(Unrelated, names);
    }

    [Fact]
    public async Task ForceReload_WhenTheFilteredProjectLeftTheSolution_NamesTheFilterAndKeepsTheLoadedState()
    {
        using var solution = new TwoProjectSolution();
        using var manager = await SolutionManager.CreateAsync(solution.Path, new ProjectFilter([], ["Removed"]));
        await manager.WaitForWarmupAsync();
        Assert.Equal(["Removed"], ProjectNames(manager));

        solution.WriteSolution("Kept");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ForceReloadAsync());

        Assert.Contains("filter this solution was loaded with", error.Message, StringComparison.Ordinal);
        Assert.Contains("wholeSolution: true", error.Message, StringComparison.Ordinal);
        Assert.Contains("rootProjects names 1 project(s) that do not exist", error.Message, StringComparison.Ordinal);
        Assert.Equal(["Removed"], ProjectNames(manager));
        // Later callers did not see the error, so the state left in place carries it until a reload succeeds.
        Assert.Contains(manager.GetLoadedSolution().LoadDiagnostics,
            d => d.Contains("filter this solution was loaded with", StringComparison.Ordinal));

        solution.WriteSolution("Kept", "Removed");

        Assert.DoesNotContain(manager.GetLoadedSolution().LoadDiagnostics,
            d => d.Contains("last reload", StringComparison.Ordinal));
    }

    // The reload a file change asks for has no caller to throw to, so the state it leaves in place carries the failure.
    [Fact]
    public async Task FailedAutomaticReload_IsALoadDiagnosticOnce_UntilAReloadSucceeds()
    {
        using var solution = new TwoProjectSolution();
        using var manager = await SolutionManager.CreateAsync(solution.Path, new ProjectFilter([], ["Removed"]));
        await manager.WaitForWarmupAsync();
        var atLoad = manager.GetLoadedSolution().LoadDiagnostics;

        solution.WriteSolution("Kept");
        manager.SimulateFileChangeForTest(solution.ProjectFile("Removed"));
        _ = manager.GetLoadedSolution();
        var failed = manager.GetLoadedSolution();

        Assert.Equal(["Removed"], failed.Solution.Projects.Select(p => p.Name));
        Assert.Equal(atLoad.Count + 1, failed.LoadDiagnostics.Count);
        Assert.Contains("last reload", failed.LoadDiagnostics[0], StringComparison.Ordinal);
        Assert.Contains("filter this solution was loaded with", failed.LoadDiagnostics[0], StringComparison.Ordinal);
        Assert.NotNull(SolutionChangeSafety.DegradedApplyRefusal(failed, force: false, "rename"));

        solution.WriteSolution("Kept", "Removed");

        Assert.Equal(atLoad, manager.GetLoadedSolution().LoadDiagnostics);
    }

    // The filter still names the project, but its file is gone, so the reload leaves nothing loaded.
    [Fact]
    public async Task RebuildSolution_AfterAReloadLeftNoProjects_LoadsThemAgain()
    {
        using var solution = new TwoProjectSolution();
        using var manager = MultiSolutionManager.CreateEmpty();
        await manager.LoadSolutionAsync(solution.Path, new ProjectFilter([], ["Removed"]));
        var text = await File.ReadAllTextAsync(solution.ProjectFile("Removed"));
        File.Delete(solution.ProjectFile("Removed"));
        await RebuildSolutionTool.Execute(manager);
        Assert.True(manager.Resolve(null).GetLoadedSolution().IsEmpty);

        await File.WriteAllTextAsync(solution.ProjectFile("Removed"), text);
        var result = await RebuildSolutionTool.Execute(manager);

        Assert.Contains("1 project(s)", result, StringComparison.Ordinal);
        Assert.Equal(["Removed"], ProjectNames(manager.Resolve(null)));
    }

    // Nothing is loaded, so no project can be stale; the failed reload alone has to make the next query try again.
    [Fact]
    public async Task FailedReloadOfAnEmptyWorkspace_IsTriedAgainOnTheNextQuery()
    {
        using var solution = new TwoProjectSolution();
        using var manager = await SolutionManager.CreateAsync(solution.Path, new ProjectFilter([], ["Removed"]));
        await manager.WaitForWarmupAsync();
        var text = await File.ReadAllTextAsync(solution.ProjectFile("Removed"));
        File.Delete(solution.ProjectFile("Removed"));
        await manager.ForceReloadAsync();
        solution.WriteSolution("Kept");
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ForceReloadAsync());
        var refusal = Assert.Throws<InvalidOperationException>(() => manager.EnsureLoaded());
        Assert.Contains("filter this solution was loaded with", refusal.Message, StringComparison.Ordinal);

        await File.WriteAllTextAsync(solution.ProjectFile("Removed"), text);
        solution.WriteSolution("Kept", "Removed");
        manager.EnsureLoaded();

        Assert.Equal(["Removed"], ProjectNames(manager));
    }

    [Fact]
    public async Task RebuildSolution_AfterAFailedWarmup_MakesTheSolutionUsableAndWatched()
    {
        using var solution = new TwoProjectSolution();
        using var manager = await SolutionManager.CreateAsync(solution.Path);
        await manager.WaitForWarmupAsync();
        manager.FailWarmupForTest(new InvalidOperationException("compilation failed"));
        Assert.Throws<InvalidOperationException>(() => manager.EnsureLoaded());

        await manager.ForceReloadAsync();

        manager.EnsureLoaded();
        var before = manager.GetLoadedSolution().Solution;
        Assert.Equal(2, before.ProjectIds.Count);

        // Warm-up tells the tracker which projects there are, so after a failed one the reload has to.
        manager.SimulateFileChangeForTest(solution.ProjectFile("Kept"));

        Assert.NotEqual(before.Id, manager.GetLoadedSolution().Solution.Id);
    }

    // The failed rebuild leaves a full reload pending, and that reload is what recovers from the failed warm-up.
    [Fact]
    public async Task Query_AfterAFailedWarmupAndAFailedRebuild_RecoversOnceTheSolutionLoads()
    {
        using var solution = new TwoProjectSolution();
        using var solutions = MultiSolutionManager.CreateEmpty();
        await solutions.LoadSolutionAsync(solution.Path, new ProjectFilter([], ["Removed"]));
        var manager = solutions.Resolve(null);
        await manager.WaitForWarmupAsync();
        manager.FailWarmupForTest(new InvalidOperationException("compilation failed"));
        solution.WriteSolution("Kept");
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ForceReloadAsync());
        var refusal = Assert.Throws<InvalidOperationException>(manager.GetLoadedSolution);
        Assert.Contains("filter this solution was loaded with", refusal.Message, StringComparison.Ordinal);
        var listed = Assert.Single(solutions.ListSolutions());
        Assert.Equal("error", listed.Status);
        Assert.Contains("filter this solution was loaded with", Assert.Single(listed.LoadDiagnostics!), StringComparison.Ordinal);

        solution.WriteSolution("Kept", "Removed");

        Assert.Equal(["Removed"], ProjectNames(manager));
        manager.EnsureLoaded();
    }

    // Issue 798: a reload that fails late has already opened the solution through MSBuild, so one call pays for it once.
    [Theory]
    [InlineData("find_references")]
    [InlineData("get_project_dependencies")]
    [InlineData("inspect_external_assembly")]
    [InlineData("load_solution")]
    [InlineData("load_solution in the background")]
    public async Task ToolCall_WhileTheReloadKeepsFailing_TriesItOnce_AndTheNextCallTriesAgain(string tool)
    {
        using var solution = new TwoProjectSolution();
        using var solutions = MultiSolutionManager.CreateEmpty();
        using var store = new BackgroundTaskStore();
        await solutions.LoadSolutionAsync(solution.Path);
        var manager = solutions.Resolve(null);
        await manager.WaitForWarmupAsync();
        var attempts = 0;
        manager.WorkspaceReopenedForTest = _ =>
        {
            attempts++;
            throw new InvalidOperationException("compilation failed");
        };
        manager.SimulateFileChangeForTest(solution.ProjectFile("Kept"));

        await CallAsync();
        Assert.Equal(1, attempts);

        await CallAsync();
        Assert.Equal(2, attempts);

        async Task CallAsync()
        {
            switch (tool)
            {
                case "find_references":
                    FindReferencesTool.Execute(solutions, "Missing");
                    break;
                case "get_project_dependencies":
                    GetProjectDependenciesTool.Execute(solutions, "Kept");
                    break;
                case "inspect_external_assembly":
                    InspectExternalAssemblyTool.Execute(solutions, "System.Runtime");
                    break;
                case "load_solution":
                    var note = Assert.IsType<string>(await LoadSolutionTool.Execute(solutions, store, solution.Path));
                    Assert.Contains("Loaded 2 project(s)", note, StringComparison.Ordinal);
                    Assert.Contains("compilation failed", note, StringComparison.Ordinal);
                    break;
                default:
                    var started = Assert.IsType<BackgroundTaskInfo>(
                        await LoadSolutionTool.Execute(solutions, store, solution.Path, background: true));
                    var done = await store.WaitAsync(started.TaskId, TimeSpan.FromSeconds(50), CancellationToken.None);
                    var result = JsonSerializer.Serialize(done!.Result);
                    Assert.Contains("\"loadedProjects\":2", result, StringComparison.Ordinal);
                    Assert.Contains("compilation failed", result, StringComparison.Ordinal);
                    break;
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReloadThatFailsToCompile_DisposesTheNewWorkspaceAndKeepsTheLoadedState(bool explicitReload)
    {
        using var solution = new TwoProjectSolution();
        using var manager = await SolutionManager.CreateAsync(solution.Path);
        await manager.WaitForWarmupAsync();
        var before = manager.GetLoadedSolution().Solution;
        Workspace? reopened = null;
        manager.WorkspaceReopenedForTest = workspace =>
        {
            reopened = workspace;
            Assert.NotEmpty(workspace.CurrentSolution.ProjectIds);
            throw new InvalidOperationException("compilation failed");
        };

        if (explicitReload)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ForceReloadAsync());
        }
        else
        {
            manager.SimulateFileChangeForTest(solution.ProjectFile("Kept"));
        }
        var after = manager.GetLoadedSolution();

        // Disposing a workspace clears its solution.
        Assert.Empty(reopened!.CurrentSolution.ProjectIds);
        Assert.Same(before, after.Solution);
        Assert.Contains("compilation failed", after.ReloadFailure, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReloadOfASolutionUnloadedMeanwhile_DisposesTheNewWorkspace(bool explicitReload)
    {
        using var solution = new TwoProjectSolution();
        using var manager = await SolutionManager.CreateAsync(solution.Path);
        await manager.WaitForWarmupAsync();
        var before = manager.GetLoadedSolution().Solution;
        Workspace? reopened = null;
        manager.WorkspaceReopenedForTest = workspace =>
        {
            reopened = workspace;
            Assert.NotEmpty(workspace.CurrentSolution.ProjectIds);
            manager.Dispose();
        };

        if (explicitReload)
        {
            await Assert.ThrowsAsync<ObjectDisposedException>(() => manager.ForceReloadAsync());
        }
        else
        {
            manager.SimulateFileChangeForTest(solution.ProjectFile("Kept"));
            Assert.Same(before, manager.GetLoadedSolution().Solution);
        }

        Assert.Empty(reopened!.CurrentSolution.ProjectIds);
    }

    /// <summary>A solution of the projects Kept and Removed in a temporary directory.</summary>
    private sealed class TwoProjectSolution : IDisposable
    {
        private readonly string _directory = Directory.CreateTempSubdirectory("codelens-778-").FullName;

        public TwoProjectSolution()
        {
            foreach (var name in new[] { "Kept", "Removed" })
            {
                Directory.CreateDirectory(System.IO.Path.Combine(_directory, name));
                File.WriteAllText(ProjectFile(name), """
                    <Project Sdk="Microsoft.NET.Sdk">
                      <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                    </Project>
                    """);
            }
            WriteSolution("Kept", "Removed");
        }

        public string Path => System.IO.Path.Combine(_directory, "Two.slnx");

        public string ProjectFile(string name) => System.IO.Path.Combine(_directory, name, $"{name}.csproj");

        public void WriteSolution(params string[] projects) => File.WriteAllText(Path,
            $"<Solution>{string.Concat(projects.Select(p => $"<Project Path=\"{p}/{p}.csproj\" />"))}</Solution>");

        public void Dispose() => Directory.Delete(_directory, recursive: true);
    }

    private async Task<SolutionManager> LoadUnrelatedAsync()
    {
        var manager = await SolutionManager.CreateAsync(
            fixture.SolutionPath, new ProjectFilter([], Unrelated));
        await manager.WaitForWarmupAsync();
        Assert.Equal(Unrelated, ProjectNames(manager));
        return manager;
    }

    private static string[] ProjectNames(SolutionManager manager) =>
        manager.GetLoadedSolution().Solution.Projects.Select(p => p.Name).ToArray();
}
