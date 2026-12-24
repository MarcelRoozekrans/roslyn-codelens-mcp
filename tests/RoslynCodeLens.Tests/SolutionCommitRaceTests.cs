using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests;

/// <summary>
/// #764: the post-write commit against a snapshot the file watcher refreshed in the meantime.
/// The files are real, so the disk holds what the watcher read; the manager has no watcher, and
/// the refresh is played by saving the file and committing the saved text.
/// </summary>
public sealed class SolutionCommitRaceTests : IDisposable
{
    private const string Original = "public class Original { }\n";
    private const string Written = "public class Written { }\n";

    private readonly string _dir = Directory.CreateTempSubdirectory("commit-race-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    public enum Refresh
    {
        /// <summary>The file was saved again after the write; the watcher read the newer text.</summary>
        NewerSaveAfterTheWrite,

        /// <summary>The file was saved back to the text the write started from.</summary>
        RevertAfterTheWrite,

        /// <summary>The watcher read the file before the write, such as an editor's line-ending
        /// conversion the writer accepts, and the disk now holds the written text.</summary>
        ReadBeforeTheWrite,
    }

    [Theory]
    [InlineData(Refresh.NewerSaveAfterTheWrite, "public class Newer { }\n", "public class Newer { }\n")]
    [InlineData(Refresh.RevertAfterTheWrite, Original, Original)]
    [InlineData(Refresh.ReadBeforeTheWrite, "public class Original { }\r\n", Written)]
    public async Task Commit_AfterTheWatcherRefreshedTheDocument_LeavesTheSnapshotMatchingTheDisk(
        Refresh refresh, string refreshedText, string expected)
    {
        var path = Path.Combine(_dir, "A.cs");
        await File.WriteAllTextAsync(path, Original);
        var (loaded, _) = RenameTestWorkspace.CreateFromDisk(path);
        var manager = SolutionManager.CreateFromLoaded(loaded);
        var id = loaded.Solution.GetDocumentIdsWithFilePath(path).Single();

        if (refresh == Refresh.ReadBeforeTheWrite)
        {
            await RefreshAsync(manager, id, path, refreshedText);
            await File.WriteAllTextAsync(path, Written);
        }
        else
        {
            await File.WriteAllTextAsync(path, Written);
            await RefreshAsync(manager, id, path, refreshedText);
        }

        await manager.CommitDocumentTextsAsync([new WrittenDocument(id, SourceText.From(Written))]);

        var text = await manager.GetLoadedSolution().Solution.GetDocument(id)!.GetTextAsync();
        Assert.Equal(expected, text.ToString());
        Assert.Equal(expected, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task Commit_WithoutAnyWatcherEvent_IsSeenByTheNextQuery()
    {
        var path = Path.Combine(_dir, "A.cs");
        await File.WriteAllTextAsync(path, Original);
        var (loaded, _) = RenameTestWorkspace.CreateFromDisk(path);
        var manager = SolutionManager.CreateFromLoaded(loaded);
        var id = loaded.Solution.GetDocumentIdsWithFilePath(path).Single();
        Assert.Empty(manager.EnsureLoaded().Resolver.FindSymbols("Written"));

        await File.WriteAllTextAsync(path, Written);
        await manager.CommitDocumentTextsAsync([new WrittenDocument(id, SourceText.From(Written))]);

        var after = manager.EnsureLoaded();
        Assert.NotEmpty(after.Resolver.FindSymbols("Written"));
        Assert.Equal(Written, (await after.Loaded.Solution.GetDocument(id)!.GetTextAsync()).ToString());
        Assert.NotNull(after.Loaded.Compilations[id.ProjectId].GetTypeByMetadataName("Written"));
    }

    [Fact]
    public async Task Commit_AfterANewerSaveTheWatcherHasNotRead_LeavesTheDocumentToTheWatcher()
    {
        var path = Path.Combine(_dir, "A.cs");
        await File.WriteAllTextAsync(path, Original);
        var (loaded, _) = RenameTestWorkspace.CreateFromDisk(path);
        var manager = SolutionManager.CreateFromLoaded(loaded);
        var id = loaded.Solution.GetDocumentIdsWithFilePath(path).Single();

        await File.WriteAllTextAsync(path, "public class Newer { }\n");
        await manager.CommitDocumentTextsAsync([new WrittenDocument(id, SourceText.From(Written))]);

        Assert.Same(loaded, manager.GetLoadedSolution());
    }

    [Fact]
    public async Task Commit_OfAFileThatCannotBeRead_AppliesTheOthersAndReportsIt()
    {
        var gone = Path.Combine(_dir, "Gone.cs");
        var path = Path.Combine(_dir, "A.cs");
        await File.WriteAllTextAsync(gone, "public class Gone { }\n");
        await File.WriteAllTextAsync(path, Original);
        var (loaded, _) = RenameTestWorkspace.CreateFromDisk(gone, path);
        var manager = SolutionManager.CreateFromLoaded(loaded);
        var goneId = loaded.Solution.GetDocumentIdsWithFilePath(gone).Single();
        var id = loaded.Solution.GetDocumentIdsWithFilePath(path).Single();
        File.Delete(gone);
        await File.WriteAllTextAsync(path, Written);
        var write = new SolutionWriteResult(
            Written: true, StaleFiles: [],
            Documents:
            [
                new WrittenDocument(goneId, SourceText.From("public class Renamed { }\n")),
                new WrittenDocument(id, SourceText.From(Written)),
            ],
            ConflictingFiles: []);

        var warning = await SolutionChangeWriter.CommitAsync(manager.CommitDocumentTextsAsync, write, CancellationToken.None);

        Assert.Contains(gone, warning, StringComparison.Ordinal);
        Assert.DoesNotContain(path, warning, StringComparison.Ordinal);
        var solution = manager.GetLoadedSolution().Solution;
        Assert.Equal("public class Gone { }\n", (await solution.GetDocument(goneId)!.GetTextAsync()).ToString());
        Assert.Equal(Written, (await solution.GetDocument(id)!.GetTextAsync()).ToString());
    }

    [Fact]
    public async Task Commit_OfADocumentWithoutAFile_IsSkipped()
    {
        var path = Path.Combine(_dir, "A.cs");
        await File.WriteAllTextAsync(path, Original);
        var (loaded, _) = RenameTestWorkspace.CreateFromDisk(path);
        var project = loaded.Solution.Projects.Single();
        var id = DocumentId.CreateNewId(project.Id);
        var solution = loaded.Solution.AddDocument(id, "NoFile.cs", SourceText.From(Original));
        var manager = SolutionManager.CreateFromLoaded(new LoadedSolution
        {
            Solution = solution,
            Compilations = loaded.Compilations,
        });

        await manager.CommitDocumentTextsAsync([new WrittenDocument(id, SourceText.From(Written))]);

        var text = await manager.GetLoadedSolution().Solution.GetDocument(id)!.GetTextAsync();
        Assert.Equal(Original, text.ToString());
    }

    /// <summary>Plays the watcher's refresh of a save.</summary>
    private static async Task RefreshAsync(SolutionManager manager, DocumentId id, string path, string text)
    {
        await File.WriteAllTextAsync(path, text);
        await manager.CommitDocumentTextsAsync([new WrittenDocument(id, SourceText.From(text))]);
    }
}
