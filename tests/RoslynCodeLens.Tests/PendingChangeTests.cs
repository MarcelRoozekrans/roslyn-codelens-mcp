using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests;

/// <summary>
/// A query sent right after a save answers from the saved text, although the file watcher still collects events for
/// its debounce window (#788). The debounce here never elapses, so only the query can pick a change up.
/// </summary>
public sealed class PendingChangeTests : IDisposable
{
    private const string Original = "public class Widget { }";

    private readonly string _dir = Directory.CreateTempSubdirectory("pending-changes-").FullName;
    private readonly string _file;
    private readonly SolutionManager _manager;
    private readonly FileChangeTracker _tracker;
    private readonly List<string> _changedDlls = [];

    public PendingChangeTests()
    {
        _file = Path.Combine(_dir, "Widget.cs");
        File.WriteAllText(_file, Original);
        var (loaded, _) = RenameTestWorkspace.CreateFromDisk(_file);
        _manager = SolutionManager.CreateFromLoaded(loaded);
        _tracker = new FileChangeTracker(
            loaded, Path.Combine(_dir, "Demo.sln"), _ => { }, debounce: TimeSpan.FromHours(1))
        {
            OnDllChanged = _changedDlls.Add,
        };
        _manager.AttachTrackerForTest(_tracker);
    }

    public void Dispose()
    {
        _manager.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private void Save(string text, Encoding? encoding = null)
    {
        File.WriteAllText(_file, text, encoding ?? new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        _tracker.OnFileChangedPath(_file);
    }

    private static Compilation CompilationOf(SolutionAnalysisContext context) =>
        Assert.Single(context.Loaded.Compilations.Values);

    [Fact]
    public void QueryRightAfterASave_SeesTheSavedText()
    {
        Save("public class Gadget { }");

        var context = _manager.EnsureLoaded();

        Assert.NotNull(CompilationOf(context).GetTypeByMetadataName("Gadget"));
        Assert.Null(CompilationOf(context).GetTypeByMetadataName("Widget"));
        Assert.True(context.Resolver.TypesBySimpleName.ContainsKey("Gadget"));
    }

    // One save raises several events, and one can arrive after the query already applied the text.
    [Fact]
    public void LateEventOfAnAppliedSave_DoesNotRecompile()
    {
        Save("public class Gadget { }");
        var first = _manager.EnsureLoaded();

        _tracker.OnFileChangedPath(_file);
        var second = _manager.EnsureLoaded();

        Assert.Same(CompilationOf(first), CompilationOf(second));
        Assert.False(_tracker.HasStaleProjects);
    }

    // The query applies nothing, because the restored text is already compiled in. The tool's commit comes after it.
    [Fact]
    public async Task CommitAfterAQuerySawTheFileRestored_LeavesTheSnapshotMatchingTheDisk()
    {
        const string written = "public class Written { }";
        var solution = _manager.EnsureLoaded().Loaded.Solution;
        var id = Assert.Single(solution.GetDocumentIdsWithFilePath(_file));
        Save(written);
        Save(Original);
        _manager.EnsureLoaded();

        await _manager.CommitDocumentTextsAsync([new WrittenDocument(id, SourceText.From(written))]);

        var compilation = CompilationOf(_manager.EnsureLoaded());
        Assert.NotNull(compilation.GetTypeByMetadataName("Widget"));
        Assert.Null(compilation.GetTypeByMetadataName("Written"));
    }

    // rename_symbol writes a file back in the encoding of the loaded document.
    [Fact]
    public async Task SaveThatChangesOnlyTheByteOrderMark_IsApplied()
    {
        Save(Original, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var document = Assert.Single(Assert.Single(_manager.EnsureLoaded().Loaded.Solution.Projects).Documents);

        Assert.Equal(3, (await document.GetTextAsync()).Encoding!.GetPreamble().Length);
    }

    [Fact]
    public void QueryRightAfterADllChanged_ReportsIt_WithoutARebuild()
    {
        var dll = Path.Combine(_dir, "Package.dll");
        var before = _manager.EnsureLoaded();

        _tracker.OnFileChangedPath(dll);
        var after = _manager.EnsureLoaded();

        Assert.Equal([dll], _changedDlls);
        Assert.Same(before.Loaded, after.Loaded);
    }

    [Fact]
    public void ChangeStillPendingAtDispose_IsNotReported()
    {
        _tracker.OnFileChangedPath(Path.Combine(_dir, "Package.dll"));

        _manager.Dispose();
        _manager.GetLoadedSolution();

        Assert.Empty(_changedDlls);
    }

    // MSBuildWorkspace gives a document a loader for its file. A solution that loads the text only after the save
    // already matches the disk, while queries still answer from what was compiled before it.
    [Fact]
    public void SaveOfADocumentLoadedAfterIt_IsApplied()
    {
        var (compiled, _) = RenameTestWorkspace.CreateFromDisk(_file);
        var documentId = Assert.Single(compiled.Solution.GetDocumentIdsWithFilePath(_file));
        var loaded = new LoadedSolution
        {
            Solution = compiled.Solution.WithDocumentTextLoader(
                documentId, new FileTextLoader(_file, defaultEncoding: null), PreservationMode.PreserveValue),
            Compilations = compiled.Compilations,
        };

        var context = QueryAfterSave(loaded, "public class Gadget { }");

        Assert.NotNull(CompilationOf(context).GetTypeByMetadataName("Gadget"));
    }

    // Every target framework of a project has the same files, and so has a project that links another one's file.
    [Fact]
    public void SaveOfAFileInSeveralProjects_RecompilesEachOfThem()
    {
        var (loaded, _) = RenameTestWorkspace.CreateMultiTargeted(
            "Lib", [("net10.0", []), ("net11.0", [])], (_file, Original));

        var context = QueryAfterSave(loaded, "public class Gadget { }");

        Assert.Equal(2, context.Loaded.Compilations.Count);
        Assert.All(context.Loaded.Compilations.Values, c => Assert.NotNull(c.GetTypeByMetadataName("Gadget")));
    }

    // Widget.cs and widget.cs are two files, here of two projects.
    [CaseSensitivePathsFact]
    public void SaveOfAFile_LeavesTheFileThatDiffersOnlyInCaseAsItIsOnDisk()
    {
        var other = Path.Combine(_dir, "widget.cs");
        File.WriteAllText(other, "public class Other { }");
        var (loaded, _) = RenameTestWorkspace.Create(
            ("Other", [(other, "public class Other { }")]), ("Lib", [(_file, Original)]));
        using var manager = SolutionManager.CreateFromLoaded(loaded);
        var tracker = new FileChangeTracker(
            loaded, Path.Combine(_dir, "Demo.sln"), _ => { }, debounce: TimeSpan.FromHours(1));
        manager.AttachTrackerForTest(tracker);

        SaveFile(_file, "public class Gadget { }");
        Assert.Equal(["Other"], TypesOf("Other"));
        Assert.Equal(["Gadget"], TypesOf("Lib"));

        // Both saves wait for the same query.
        SaveFile(_file, "public class Gizmo { }");
        SaveFile(other, "public class Another { }");
        Assert.Equal(["Another"], TypesOf("Other"));
        Assert.Equal(["Gizmo"], TypesOf("Lib"));

        void SaveFile(string path, string text)
        {
            File.WriteAllText(path, text);
            tracker.OnFileChangedPath(path);
        }

        IEnumerable<string> TypesOf(string name)
        {
            var solution = manager.EnsureLoaded().Loaded;
            var project = Assert.Single(
                solution.Solution.Projects, p => string.Equals(p.Name, name, StringComparison.Ordinal));
            return solution.Compilations[project.Id].Assembly.TypeNames;
        }
    }

    [Fact]
    public void SaveInAProjectWithoutACompilation_CompilesIt()
    {
        var (compiled, _) = RenameTestWorkspace.CreateFromDisk(_file);

        var context = QueryAfterSave(new LoadedSolution { Solution = compiled.Solution, Compilations = new Dictionary<ProjectId, Compilation>() }, Original);

        Assert.NotNull(CompilationOf(context).GetTypeByMetadataName("Widget"));
    }

    [Fact]
    public void SaveWithoutAChange_DoesNotRecompile_WhenTheLoadedTextHasNoEncoding()
    {
        var (loaded, _) = RenameTestWorkspace.Create((_file, Original));

        var context = QueryAfterSave(loaded, Original);

        Assert.Same(Assert.Single(loaded.Compilations.Values), CompilationOf(context));
    }

    private SolutionAnalysisContext QueryAfterSave(LoadedSolution loaded, string text)
    {
        using var manager = SolutionManager.CreateFromLoaded(loaded);
        var tracker = new FileChangeTracker(
            loaded, Path.Combine(_dir, "Demo.sln"), _ => { }, debounce: TimeSpan.FromHours(1));
        manager.AttachTrackerForTest(tracker);
        File.WriteAllText(_file, text);
        tracker.OnFileChangedPath(_file);
        return manager.EnsureLoaded();
    }
}
