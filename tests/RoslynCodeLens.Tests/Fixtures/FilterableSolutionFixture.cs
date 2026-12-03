namespace RoslynCodeLens.Tests.Fixtures;

/// <summary>
/// Restores the FilterableSolution fixture before a test class loads it. The tests that use it open
/// the solution themselves, each with its own <see cref="ProjectFilter"/>, so this fixture only
/// provides the path. Without a restore the design-time build finds no reference assemblies, and every
/// compilation fails with CS0400 on <c>System</c> (#672).
/// </summary>
public class FilterableSolutionFixture : IAsyncLifetime
{
    private static readonly string[] ProjectDirs =
    [
        "App.Api",
        "App.Api.Tests",
        "App.Domain",
        "App.Infrastructure",
        "Sample.Unrelated",
        "Shared.Common",
    ];

    public string SolutionPath { get; } = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "Fixtures", "FilterableSolution", "FilterableSolution.slnx"));

    public Task InitializeAsync()
    {
        var solutionDir = Path.GetDirectoryName(SolutionPath)!;
        return FixtureRestore.EnsureAsync(
            SolutionPath,
            "filterable fixture",
            () => ProjectDirs.All(dir => File.Exists(Path.Combine(solutionDir, dir, "obj", "project.assets.json"))));
    }

    public Task DisposeAsync() => Task.CompletedTask;
}
