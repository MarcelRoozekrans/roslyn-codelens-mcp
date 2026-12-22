namespace RoslynCodeLens.Tests.Fixtures;

/// <summary>
/// A private, restored copy of TestSolution for tests that edit its files.
///
/// The test project runs one host per target framework, side by side, and they share the fixture
/// folders on disk. A test that edits a file there can have its edit overwritten by the other host
/// restoring the same file, before its own rebuild has read it. The copy is made in a new temporary
/// directory, so no other process sees the edits. It lies outside the repository, so
/// the root Directory.Build.props and its analyzers do not apply to it.
/// </summary>
public sealed class EditableTestSolutionFixture : IAsyncLifetime
{
    private static readonly string[] s_buildFolders = ["bin", "obj"];

    private readonly string _directory = Directory.CreateTempSubdirectory("codelens-testsolution-").FullName;

    public string SolutionPath => Path.Combine(_directory, "TestSolution.slnx");

    public string FileIn(string project, string file) => Path.Combine(_directory, project, file);

    public async Task InitializeAsync()
    {
        var source = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "Fixtures", "TestSolution"));

        try
        {
            // Without the build output: its project.assets.json holds the absolute paths of the original.
            CopySources(new DirectoryInfo(source), _directory);

            await FixtureRestore.EnsureAsync(SolutionPath, "editable TestSolution copy", () => false).ConfigureAwait(false);
        }
        catch
        {
            await DisposeAsync().ConfigureAwait(false); // xUnit skips it when InitializeAsync throws
            throw;
        }
    }

    public Task DisposeAsync()
    {
        Directory.Delete(_directory, recursive: true);
        File.Delete(FixtureRestore.LockPath(SolutionPath));
        return Task.CompletedTask;
    }

    private static void CopySources(DirectoryInfo source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in source.EnumerateFiles())
            file.CopyTo(Path.Combine(destination, file.Name));

        foreach (var directory in source.EnumerateDirectories())
        {
            if (!s_buildFolders.Contains(directory.Name, StringComparer.OrdinalIgnoreCase))
                CopySources(directory, Path.Combine(destination, directory.Name));
        }
    }
}
