using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using RoslynCodeLens.Models;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests;

/// <summary>
/// A solution that loaded degraded says so in every lookup and in list_solutions, and a project without restore output
/// is reported as not restored rather than as a dropped reference that a retry may clear (#768).
/// </summary>
public sealed class DegradedLoadNoticeTests : IDisposable
{
    private static readonly string[] LoadDiagnostics = ["Demo: no metadata references resolved"];

    private readonly string _directory = Directory.CreateTempSubdirectory("codelens-degraded-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static JsonElement Summary(object? summary)
        => JsonDocument.Parse(JsonSerializer.Serialize(summary)).RootElement;

    private Solution SolutionWithProjectWithoutReferences()
    {
        var projectDirectory = Directory.CreateDirectory(Path.Combine(_directory, "Demo")).FullName;
        var workspace = new AdhocWorkspace();
        var projectId = ProjectId.CreateNewId();
        var project = ProjectInfo.Create(
                projectId, VersionStamp.Create(), "Demo", "Demo", LanguageNames.CSharp,
                filePath: Path.Combine(projectDirectory, "Demo.csproj"))
            .WithDocuments([
                DocumentInfo.Create(
                    DocumentId.CreateNewId(projectId), "Use.cs",
                    loader: TextLoader.From(TextAndVersion.Create(SourceText.From("class Use { }"), VersionStamp.Create())),
                    filePath: Path.Combine(projectDirectory, "Use.cs")),
            ]);
        return workspace.AddProject(project).Solution;
    }

    [Fact]
    public void DroppedReferences_WithoutRestoreOutput_ReportsNotRestoredAndIsNotRetryable()
    {
        var solution = SolutionWithProjectWithoutReferences();

        var dropped = Assert.Single(SolutionLoader.FindProjectsWithDroppedReferences(solution));

        Assert.True(dropped.NotRestored);
        Assert.Contains("not restored", dropped.Message, StringComparison.Ordinal);
        Assert.Contains("dotnet restore", dropped.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("design-time build dropped", dropped.Message, StringComparison.Ordinal);
        Assert.False(SolutionLoader.IsRetryable(dropped.Message));
    }

    [Fact]
    public void DroppedReferences_WithRestoreOutput_ReportsADroppedReferenceThatARetryMayClear()
    {
        var solution = SolutionWithProjectWithoutReferences();
        var obj = Directory.CreateDirectory(Path.Combine(_directory, "Demo", "obj")).FullName;
        File.WriteAllText(Path.Combine(obj, "project.assets.json"), "{}");

        var dropped = Assert.Single(SolutionLoader.FindProjectsWithDroppedReferences(solution));

        Assert.False(dropped.NotRestored);
        Assert.Contains("design-time build dropped references", dropped.Message, StringComparison.Ordinal);
        Assert.True(SolutionLoader.IsRetryable(dropped.Message));
    }

    [Fact]
    public void FindReferences_DegradedLoad_SummaryCarriesUnreliable()
    {
        var envelope = FindReferencesTool.BuildResult(new FindReferencesResult(true, []), null, 500, LoadDiagnostics);

        var unreliable = Summary(envelope.Summary).GetProperty("unreliable");
        Assert.Equal(LoadDiagnostics[0], unreliable.GetProperty("loadDiagnostics")[0].GetString());
        Assert.False(string.IsNullOrEmpty(unreliable.GetProperty("reason").GetString()));
    }

    [Fact]
    public void FindCallers_DegradedLoad_SummaryCarriesUnreliable()
    {
        var envelope = FindCallersTool.BuildResult(new FindCallersResult(true, []), 500, LoadDiagnostics);

        Assert.True(Summary(envelope.Summary).TryGetProperty("unreliable", out _));
    }

    [Fact]
    public void FindImplementations_DegradedLoad_SummaryCarriesUnreliable()
    {
        var envelope = FindImplementationsTool.BuildResult(new FindImplementationsResult(true, []), 200, LoadDiagnostics);

        Assert.True(Summary(envelope.Summary).TryGetProperty("unreliable", out _));
    }

    [Fact]
    public void Lookups_CleanLoad_SummaryHasNoUnreliable()
    {
        Assert.False(Summary(FindReferencesTool.BuildResult(new FindReferencesResult(true, []), null, 500, []).Summary)
            .TryGetProperty("unreliable", out _));
        Assert.False(Summary(FindCallersTool.BuildResult(new FindCallersResult(true, []), 500, []).Summary)
            .TryGetProperty("unreliable", out _));
        Assert.False(Summary(FindImplementationsTool.BuildResult(new FindImplementationsResult(true, []), 200, []).Summary)
            .TryGetProperty("unreliable", out _));
    }

    [Fact]
    public void ListSolutions_DegradedLoad_ListsTheLoadDiagnostics()
    {
        var loaded = new LoadedSolution
        {
            Solution = new AdhocWorkspace().CurrentSolution,
            Compilations = new(),
            LoadDiagnostics = LoadDiagnostics,
        };
        using var multi = MultiSolutionManager.CreateForTesting(
            new Dictionary<string, SolutionManager>(StringComparer.Ordinal) { ["/x/Demo.slnx"] = SolutionManager.CreateFromLoaded(loaded) },
            "/x/Demo.slnx");

        var info = Assert.Single(multi.ListSolutions());

        Assert.Equal(LoadDiagnostics, info.LoadDiagnostics);
    }

    [Fact]
    public void ListSolutions_CleanLoad_HasNoLoadDiagnostics()
    {
        var loaded = new LoadedSolution { Solution = new AdhocWorkspace().CurrentSolution, Compilations = new() };
        using var multi = MultiSolutionManager.CreateForTesting(
            new Dictionary<string, SolutionManager>(StringComparer.Ordinal) { ["/x/Demo.slnx"] = SolutionManager.CreateFromLoaded(loaded) },
            "/x/Demo.slnx");

        Assert.Null(Assert.Single(multi.ListSolutions()).LoadDiagnostics);
    }
}
