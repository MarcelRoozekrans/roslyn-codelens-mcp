namespace RoslynCodeLens.Tests.Fixtures;

public class FixtureRestoreTests
{
    [Fact]
    public void CreateStartInfo_DoesNotPassTheLocatorsSdkPinsToTheChildRestore()
    {
        // TestInitializer registers MSBuildLocator, which pins these variables to the SDK that
        // matches the test host's runtime. A child `dotnet restore` may resolve a different SDK.
        Assert.False(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MSBUILD_EXE_PATH")));

        var psi = FixtureRestore.CreateStartInfo("/tmp/Some.slnx");

        foreach (var name in FixtureRestore.LocatorVariables)
            Assert.False(psi.Environment.ContainsKey(name), $"{name} is passed to the child restore");
    }

    [Fact]
    public void CreateStartInfo_DisablesBuildServers()
    {
        var psi = FixtureRestore.CreateStartInfo("/tmp/Some.slnx");

        Assert.Equal(["restore", "/tmp/Some.slnx", "--disable-build-servers"], psi.ArgumentList);
    }

    [Fact]
    public async Task EnsureAsync_FailedRestore_ReportsTheExitCodeAndOutput()
    {
        var dir = Directory.CreateTempSubdirectory("fixture-restore-");
        try
        {
            var solution = Path.Combine(dir.FullName, "Broken.slnx");
            await File.WriteAllTextAsync(solution, "<Solution><Project Path=\"Missing/Missing.csproj\" /></Solution>");

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => FixtureRestore.EnsureAsync(solution, "broken fixture", () => false));

            Assert.Contains("'dotnet restore' for the broken fixture failed (exit 1)", ex.Message, StringComparison.Ordinal);
            Assert.Contains("Missing.csproj", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ReadWithinAsync_ReturnsTheOutputWhenThePipeCloses()
    {
        var text = await FixtureRestore.ReadWithinAsync(Task.FromResult("restore output"), TimeSpan.FromSeconds(5));

        Assert.Equal("restore output", text);
    }

    [Fact]
    public async Task ReadWithinAsync_DoesNotWaitOnAPipeThatAnotherProcessHoldsOpen()
    {
        var neverCloses = new TaskCompletionSource<string>().Task;

        var text = await FixtureRestore.ReadWithinAsync(neverCloses, TimeSpan.FromMilliseconds(50));

        Assert.Contains("still held open", text, StringComparison.Ordinal);
    }
}
