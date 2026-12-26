using Microsoft.CodeAnalysis;
using RoslynCodeLens;
using RoslynCodeLens.Models;
using RoslynCodeLens.Tools;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests;

[Collection("TestSolution")]
public class ApplyCodeActionLogicTests
{
    private readonly LoadedSolution _loaded;

    public ApplyCodeActionLogicTests(TestSolutionFixture fixture)
    {
        _loaded = fixture.Loaded;
    }

    [Fact]
    public async Task ExecuteAsync_WithPreview_ReturnsDiffWithoutWriting()
    {
        var project = _loaded.Solution.Projects.First(p => string.Equals(p.Name, "TestLib", StringComparison.Ordinal));
        var greeterPath = project.Documents.First(d => string.Equals(d.Name, "Greeter.cs", StringComparison.Ordinal)).FilePath!;

        // Select the expression body on line 8 to trigger refactorings like "Use block body"
        var actions = await GetCodeActionsLogic.ExecuteAsync(
            _loaded, greeterPath, line: 8, column: 48,
            endLine: 8, endColumn: 66, CancellationToken.None);

        Assert.NotEmpty(actions);

        // Try applying each action until one succeeds (some require workspace services)
        CodeActionResult? result = null;
        foreach (var action in actions)
        {
            result = await ApplyCodeActionLogic.ExecuteAsync(
                _loaded, greeterPath, line: 8, column: 48,
                endLine: 8, endColumn: 66,
                actionTitle: action.Title, preview: true, force: false, commitToMemory: null, ct: CancellationToken.None);

            if (result.Success) break;
        }

        Assert.NotNull(result);
        Assert.True(result.Success, $"No action succeeded. Last error: {result.ErrorMessage}");
        Assert.NotEmpty(result.Title);
    }

    [Fact]
    public async Task ExecuteAsync_WithBadTitle_ReturnsError()
    {
        var project = _loaded.Solution.Projects.First(p => string.Equals(p.Name, "TestLib", StringComparison.Ordinal));
        var greeterPath = project.Documents.First(d => string.Equals(d.Name, "Greeter.cs", StringComparison.Ordinal)).FilePath!;

        var result = await ApplyCodeActionLogic.ExecuteAsync(
            _loaded, greeterPath, line: 8, column: 5,
            endLine: null, endColumn: null,
            actionTitle: "NonExistentAction_12345", preview: true, force: false, commitToMemory: null, ct: CancellationToken.None);

        Assert.False(result.Success);
        Assert.NotNull(result.ErrorMessage);
    }

    [Fact]
    public async Task ExecuteAsync_WithInvalidFile_ReturnsError()
    {
        var result = await ApplyCodeActionLogic.ExecuteAsync(
            _loaded, "nonexistent.cs", line: 1, column: 1,
            endLine: null, endColumn: null,
            actionTitle: "anything", preview: true, force: false, commitToMemory: null, ct: CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("not found", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExecuteAsync_PreCancelledToken_ThrowsOperationCancelled()
    {
        var project = _loaded.Solution.Projects.First(p => string.Equals(p.Name, "TestLib", StringComparison.Ordinal));
        var greeterPath = project.Documents.First(d => string.Equals(d.Name, "Greeter.cs", StringComparison.Ordinal)).FilePath!;

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await ApplyCodeActionLogic.ExecuteAsync(
                _loaded, greeterPath, line: 8, column: 5,
                endLine: null, endColumn: null,
                actionTitle: "anything", preview: true, force: false, commitToMemory: null, ct: cts.Token));
    }

    /// <summary>
    /// Preview must not touch the in-memory snapshot any more than it touches disk — the commit
    /// hook exists to publish writes, and preview performs none.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_Preview_DoesNotCommit()
    {
        var project = _loaded.Solution.Projects.First(p => string.Equals(p.Name, "TestLib", StringComparison.Ordinal));
        var greeterPath = project.Documents.First(d => string.Equals(d.Name, "Greeter.cs", StringComparison.Ordinal)).FilePath!;

        var committed = false;
        var actions = await GetCodeActionsLogic.ExecuteAsync(
            _loaded, greeterPath, line: 8, column: 48,
            endLine: 8, endColumn: 66, CancellationToken.None);

        foreach (var action in actions)
        {
            var result = await ApplyCodeActionLogic.ExecuteAsync(
                _loaded, greeterPath, line: 8, column: 48,
                endLine: 8, endColumn: 66,
                actionTitle: action.Title, preview: true, force: false,
                commitToMemory: (_, _) => { committed = true; return Task.CompletedTask; },
                ct: CancellationToken.None);

            if (result.Success) break;
        }

        Assert.False(committed);
    }

    private const string CalcSource = "namespace Demo;\npublic class Calc\n{\n    public int Value() => 1;\n}\n";

    /// <summary>
    /// Runs a code action on a file on disk, in a solution that loaded with <paramref name="loadDiagnostics"/>,
    /// and returns the result with the text the file holds afterwards.
    /// </summary>
    private static async Task<(CodeActionResult Result, string FileText)> RunOnDiskAsync(
        bool preview, bool force, params string[] loadDiagnostics)
    {
        var dir = Directory.CreateTempSubdirectory("code-action-degraded-").FullName;
        try
        {
            var path = Path.Combine(dir, "Calc.cs");
            await File.WriteAllTextAsync(path, CalcSource);
            var (healthy, _) = RenameTestWorkspace.Create((path, CalcSource));
            var loaded = new LoadedSolution
            {
                Solution = healthy.Solution,
                Compilations = healthy.Compilations,
                LoadDiagnostics = loadDiagnostics,
            };

            var result = await ApplyCodeActionLogic.ExecuteAsync(
                loaded, path, line: 4, column: 16, endLine: null, endColumn: null,
                actionTitle: "Replace 'Value' with property", preview, force,
                commitToMemory: null, CancellationToken.None);

            return (result, await File.ReadAllTextAsync(path));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Degraded_Apply_RefusedWithoutForce()
    {
        var (result, fileText) = await RunOnDiskAsync(preview: false, force: false, "Demo: not restored");

        Assert.False(result.Success);
        Assert.Contains("degraded", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("force=true", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("Demo: not restored", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(CalcSource, fileText);
    }

    [Fact]
    public async Task Degraded_Apply_ForceWrites()
    {
        var (result, fileText) = await RunOnDiskAsync(preview: false, force: true, "Demo: not restored");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains("public int Value => 1;", fileText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Degraded_Preview_CarriesWarning()
    {
        var (result, fileText) = await RunOnDiskAsync(preview: true, force: false, "Demo: not restored");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.NotEmpty(result.Edits);
        Assert.NotNull(result.Warning);
        Assert.Contains("degraded", result.Warning, StringComparison.Ordinal);
        Assert.Contains("Demo: not restored", result.Warning, StringComparison.Ordinal);
        Assert.Equal(CalcSource, fileText);
    }

    [Fact]
    public async Task HealthyLoad_AppliesWithoutForce_AndPreviewHasNoWarning()
    {
        var (preview, _) = await RunOnDiskAsync(preview: true, force: false);
        var (applied, fileText) = await RunOnDiskAsync(preview: false, force: false);

        Assert.True(preview.Success, preview.ErrorMessage);
        Assert.Null(preview.Warning);
        Assert.True(applied.Success, applied.ErrorMessage);
        Assert.Contains("public int Value => 1;", fileText, StringComparison.Ordinal);
    }
}
