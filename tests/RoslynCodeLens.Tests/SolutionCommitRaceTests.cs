using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests;

/// <summary>
/// #764: the post-write commit against a snapshot the file watcher refreshed in the meantime.
/// The files are real, so the disk holds what the watcher read; the manager has no watcher, and
/// the refresh is played by a commit that holds the document's current version.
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
        var originalVersion = await loaded.Solution.GetDocument(id)!.GetTextVersionAsync();

        // The tool writes; then the disk takes the text the watcher read.
        await File.WriteAllTextAsync(path, Written);
        if (refresh != Refresh.ReadBeforeTheWrite)
            await File.WriteAllTextAsync(path, refreshedText);
        var current = await manager.GetLoadedSolution().Solution.GetDocument(id)!.GetTextVersionAsync();
        await manager.CommitDocumentTextsAsync([new WrittenDocument(id, current, SourceText.From(refreshedText))]);

        await manager.CommitDocumentTextsAsync([new WrittenDocument(id, originalVersion, SourceText.From(Written))]);

        var text = await manager.GetLoadedSolution().Solution.GetDocument(id)!.GetTextAsync();
        Assert.Equal(expected, text.ToString());
        Assert.Equal(expected, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task Commit_OfADocumentTheWriteAdded_LeavesItToTheWatcher()
    {
        var path = Path.Combine(_dir, "A.cs");
        await File.WriteAllTextAsync(path, Original);
        var (loaded, _) = RenameTestWorkspace.CreateFromDisk(path);
        var manager = SolutionManager.CreateFromLoaded(loaded);
        var id = loaded.Solution.GetDocumentIdsWithFilePath(path).Single();

        await manager.CommitDocumentTextsAsync([new WrittenDocument(id, OriginalVersion: null, SourceText.From(Written))]);

        Assert.Same(loaded, manager.GetLoadedSolution());
    }

    [Fact]
    public async Task Commit_OfARefreshedDocumentWhoseFileIsGone_IsSkipped()
    {
        var path = Path.Combine(_dir, "A.cs");
        await File.WriteAllTextAsync(path, Original);
        var (loaded, _) = RenameTestWorkspace.CreateFromDisk(path);
        var manager = SolutionManager.CreateFromLoaded(loaded);
        var id = loaded.Solution.GetDocumentIdsWithFilePath(path).Single();
        var originalVersion = await loaded.Solution.GetDocument(id)!.GetTextVersionAsync();
        await RefreshAsync(manager, id, "public class Refreshed { }\n");

        File.Delete(path);
        await manager.CommitDocumentTextsAsync([new WrittenDocument(id, originalVersion, SourceText.From(Written))]);

        var text = await manager.GetLoadedSolution().Solution.GetDocument(id)!.GetTextAsync();
        Assert.Equal("public class Refreshed { }\n", text.ToString());
    }

    [Fact]
    public async Task Commit_OfARefreshedDocumentWithoutAFile_IsSkipped()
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
        var originalVersion = await solution.GetDocument(id)!.GetTextVersionAsync();
        await RefreshAsync(manager, id, "public class Refreshed { }\n");

        await manager.CommitDocumentTextsAsync([new WrittenDocument(id, originalVersion, SourceText.From(Written))]);

        var text = await manager.GetLoadedSolution().Solution.GetDocument(id)!.GetTextAsync();
        Assert.Equal("public class Refreshed { }\n", text.ToString());
    }

    /// <summary>Plays the watcher's refresh: commits <paramref name="text"/> under the document's current version.</summary>
    private static async Task RefreshAsync(SolutionManager manager, DocumentId id, string text)
    {
        var current = await manager.GetLoadedSolution().Solution.GetDocument(id)!.GetTextVersionAsync();
        await manager.CommitDocumentTextsAsync([new WrittenDocument(id, current, SourceText.From(text))]);
    }
}
