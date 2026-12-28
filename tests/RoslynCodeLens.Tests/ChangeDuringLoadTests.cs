using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests;

/// <summary>
/// A file saved while its solution loads is picked up by the first query (#857). The watcher events are raised by the
/// tests, and the debounce never elapses, so no test depends on when the operating system reports a save.
/// </summary>
public sealed class ChangeDuringLoadTests : IDisposable
{
    private static readonly ProjectFilter OnlyDemo = new([], ["Demo"]);

    private readonly string _dir = Directory.CreateTempSubdirectory("codelens-857-").FullName;
    private readonly string _solution;
    private readonly string _project;
    private readonly string _file;
    private FileChangeTracker? _tracker;
    private int _reloads;

    public ChangeDuringLoadTests()
    {
        _solution = Path.Combine(_dir, "Demo.slnx");
        _project = Path.Combine(_dir, "Demo", "Demo.csproj");
        _file = Path.Combine(_dir, "Demo", "Widget.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(_project)!);
        File.WriteAllText(_solution, """<Solution><Project Path="Demo/Demo.csproj" /></Solution>""");
        WriteProject("Demo");
        File.WriteAllText(_file, "public class Widget { }");
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task SaveDuringTheFirstCompilation_IsSeenByTheFirstQuery()
    {
        using var manager = await LoadAsync(compiled: () => Save(_file, "public class Gadget { }"));

        Assert.Equal(["Gadget"], TypesOf(manager));
        Assert.Equal(0, _reloads);
    }

    // The old solution may have picked the save up already, so missing it here would take an answer back to older text.
    [Fact]
    public async Task SaveWhileAReplacementCompiles_IsSeenByTheFirstQuery()
    {
        using var solutions = MultiSolutionManager.CreateEmpty();
        await solutions.LoadSolutionAsync(_solution, OnlyDemo);
        solutions.OpenSolution = (path, filter) =>
        {
            Assert.Equal(_solution, path);
            return LoadAsync(filter, compiled: () => Save(_file, "public class Gadget { }"));
        };

        var result = await solutions.LoadSolutionAsync(_solution, wholeSolution: true);

        Assert.Equal(["Gadget"], TypesOf(result.Loaded));
        Assert.Equal(["Gadget"], TypesOf(solutions.Resolve(null)));
    }

    [Fact]
    public async Task FileAddedDuringTheFirstCompilation_IsSeenByTheFirstQuery()
    {
        using var manager = await LoadAsync(compiled: () =>
            Save(Path.Combine(_dir, "Demo", "Gadget.cs"), "public class Gadget { }"));

        Assert.Equal(["Gadget", "Widget"], TypesOf(manager));
        Assert.Equal(1, _reloads);
    }

    [Fact]
    public async Task ProjectFileSavedDuringTheFirstCompilation_IsSeenByTheFirstQuery()
    {
        using var manager = await LoadAsync(compiled: () =>
        {
            WriteProject("Renamed");
            _tracker?.OnFileChangedPath(_project);
        });

        Assert.Equal("Renamed", Assert.Single(manager.GetLoadedSolution().Solution.Projects).AssemblyName);
        Assert.Equal(1, _reloads);
    }

    // A file written when the watchers start is in the solution, so no save can fall between reading and watching.
    [Fact]
    public async Task WatchingStartsBeforeTheSolutionIsRead()
    {
        using var manager = await LoadAsync(
            started: () => File.WriteAllText(Path.Combine(_dir, "Demo", "Gadget.cs"), "public class Gadget { }"));

        Assert.Equal(["Gadget", "Widget"], TypesOf(manager));
        Assert.Equal(0, _reloads);
    }

    [Fact]
    public async Task SaveThatTheLoadAlreadyRead_CompilesNothingAgain()
    {
        ConcurrentDictionary<ProjectId, Compilation>? compiled = null;
        using var manager = await LoadAsync(
            compiling: () => Save(_file, "public class Gadget { }"), result: c => compiled = c);

        var loaded = manager.GetLoadedSolution();

        Assert.Equal(["Gadget"], TypesOf(loaded));
        Assert.Same(Assert.Single(compiled!.Values), Assert.Single(loaded.Compilations.Values));
        Assert.Equal(0, _reloads);
    }

    // It cannot answer queries, so it must not hold watch handles that another solution needs, or collect changes.
    [Fact]
    public async Task FailedWarmup_StopsTheWatchers_UntilARebuildStartsNewOnes()
    {
        using var manager = await LoadAsync(compiled: () => throw new InvalidOperationException("compilation failed"));
        await manager.WaitForWarmupAsync();
        var first = _tracker!;

        Assert.True(manager.HasWarmupFailure);
        Assert.False(first.RetryWatching()); // true while it watches, false once disposed

        await manager.ForceReloadAsync();

        Assert.NotSame(first, _tracker);
        Assert.True(_tracker!.RetryWatching());
    }

    // The rebuild reads the project file, so the change must not cause a second reload on the next query.
    [Fact]
    public async Task RebuildAfterAFailedWarmup_CoversAChangeMadeDuringIt()
    {
        using var manager = await LoadAsync(compiled: () =>
        {
            WriteProject("Renamed");
            _tracker?.OnFileChangedPath(_project);
            throw new InvalidOperationException("compilation failed");
        });
        Assert.Throws<InvalidOperationException>(manager.GetLoadedSolution);

        await manager.ForceReloadAsync();

        Assert.Equal("Renamed", Assert.Single(manager.GetLoadedSolution().Solution.Projects).AssemblyName);
        Assert.Equal(1, _reloads);

        Save(_file, "public class Gadget { }");
        Assert.Equal(["Gadget"], TypesOf(manager));
    }

    // What was saved before watching resumed reached no watcher, so the first query reads everything again, once.
    [Fact]
    public async Task WatchingThatResumesDuringTheFirstCompilation_ReadsTheSolutionAgain()
    {
        SolutionManager? opened = null;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = 0;
        using var manager = await LoadAsync(
            started: () =>
            {
                if (++starts == 1)
                    throw new IOException("no inotify instance left");
            },
            hold: release.Task,
            compiled: () =>
            {
                File.WriteAllText(_file, "public class Gadget { }");
                opened!.RetryWatching();
            },
            opened: m => opened = m);
        Assert.NotNull(manager.FileWatchFailure);
        release.SetResult();

        Assert.Equal(["Gadget"], TypesOf(manager));
        Assert.Null(manager.FileWatchFailure);
        _ = manager.GetLoadedSolution();
        Assert.Equal(1, _reloads);
    }

    [Fact]
    public async Task SolutionThatCannotBeOpened_StopsItsWatchers()
    {
        using var manager = await LoadAsync(new ProjectFilter([], ["No.Such.Project"]));

        Assert.True(manager.HasLoadFailure);
        Assert.NotNull(_tracker);
        Assert.False(_tracker.RetryWatching()); // true while it watches, false once disposed
    }

    [Fact]
    public async Task UnloadDuringTheFirstCompilation_StopsTheWatchers()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = await LoadAsync(hold: release.Task);

        manager.Dispose();
        release.SetResult();
        await manager.WaitForWarmupAsync();

        Assert.NotNull(_tracker);
        Assert.False(_tracker.RetryWatching());
    }

    [Fact]
    public void Tracker_HoldsChangesUntilItKnowsTheProjects()
    {
        var (loaded, _) = RenameTestWorkspace.CreateFromDisk(_file);
        var dll = Path.Combine(_dir, "Lib.dll");
        List<string> changedDlls = [];
        using var tracker = NewTracker(_solution, null);
        tracker.OnDllChanged = changedDlls.Add;
        tracker.OnFileChangedPath(_file);
        tracker.OnFileChangedPath(dll);

        tracker.ClassifyPendingChanges();
        Assert.False(tracker.HasStaleProjects);
        Assert.Empty(changedDlls);

        tracker.UpdateMappings(loaded);
        tracker.ClassifyPendingChanges();
        var stale = tracker.DrainStale();
        Assert.Equal([_file], stale.ChangedDocumentPaths);
        Assert.False(stale.RequiresFullReload);
        Assert.Equal([dll], changedDlls);
    }

    private void WriteProject(string assemblyName) => File.WriteAllText(_project, $"""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
            <AssemblyName>{assemblyName}</AssemblyName>
            <ImplicitUsings>disable</ImplicitUsings>
            <GenerateAssemblyInfo>false</GenerateAssemblyInfo>
          </PropertyGroup>
        </Project>
        """);

    private void Save(string path, string text)
    {
        File.WriteAllText(path, text);
        _tracker?.OnFileChangedPath(path); // before the fix nothing watched yet
    }

    private static FileChangeTracker NewTracker(string path, Action? started) =>
        new(path, _ => started?.Invoke(), debounce: TimeSpan.FromHours(1));

    /// <summary>
    /// Loads the solution and runs each callback at its moment: when a watcher starts, before the compilation reads the
    /// files, and after it has.
    /// </summary>
    private async Task<SolutionManager> LoadAsync(
        ProjectFilter? filter = null, Action? started = null, Task? hold = null, Action? compiling = null,
        Action? compiled = null, Action<ConcurrentDictionary<ProjectId, Compilation>>? result = null,
        Action<SolutionManager>? opened = null)
    {
        var manager = await SolutionManager.CreateAsync(
            _solution, filter, path => _tracker = NewTracker(path, started),
            async solution =>
            {
                if (hold != null)
                    await hold;
                compiling?.Invoke();
                var compilations = await new SolutionLoader().CompileAllParallelAsync(solution);
                result?.Invoke(compilations);
                compiled?.Invoke();
                return compilations;
            });
        manager.WorkspaceReopenedForTest = _ => _reloads++;
        opened?.Invoke(manager);
        return manager;
    }

    private static IEnumerable<string> TypesOf(SolutionManager manager) => TypesOf(manager.GetLoadedSolution());

    private static IEnumerable<string> TypesOf(LoadedSolution loaded) =>
        Assert.Single(loaded.Compilations.Values).Assembly.TypeNames.Order(StringComparer.Ordinal);
}
