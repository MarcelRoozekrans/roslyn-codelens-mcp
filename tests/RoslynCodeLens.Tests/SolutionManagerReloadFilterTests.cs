using RoslynCodeLens;
using RoslynCodeLens.Tests.Fixtures;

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
        var dir = Directory.CreateTempSubdirectory("codelens-778-").FullName;
        try
        {
            var slnx = Path.Combine(dir, "Two.slnx");
            foreach (var name in new[] { "Kept", "Removed" })
            {
                Directory.CreateDirectory(Path.Combine(dir, name));
                await File.WriteAllTextAsync(Path.Combine(dir, name, $"{name}.csproj"), """
                    <Project Sdk="Microsoft.NET.Sdk">
                      <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                    </Project>
                    """);
            }
            await File.WriteAllTextAsync(slnx, """
                <Solution><Project Path="Kept/Kept.csproj" /><Project Path="Removed/Removed.csproj" /></Solution>
                """);
            using var manager = await SolutionManager.CreateAsync(slnx, new ProjectFilter([], ["Removed"]));
            await manager.WaitForWarmupAsync();
            Assert.Equal(["Removed"], ProjectNames(manager));

            await File.WriteAllTextAsync(slnx, """<Solution><Project Path="Kept/Kept.csproj" /></Solution>""");
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ForceReloadAsync());

            Assert.Contains("filter this solution was loaded with", error.Message, StringComparison.Ordinal);
            Assert.Contains("unload_solution", error.Message, StringComparison.Ordinal);
            Assert.Contains("rootProjects names 1 project(s) that do not exist", error.Message, StringComparison.Ordinal);
            Assert.Equal(["Removed"], ProjectNames(manager));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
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
