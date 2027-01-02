using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using RoslynCodeLens.Models;
using RoslynCodeLens.Tests.Fixtures;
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

    private const string SdkAttribute = "<Project Sdk=\"Microsoft.NET.Sdk\" />";
    private const string SdkElement = "<Project><Sdk Name=\"Microsoft.NET.Sdk\" /></Project>";
    private const string SdkImport = "<Project><Import Project=\"Sdk.props\" Sdk=\"Microsoft.NET.Sdk\" /></Project>";
    private const string SdkImportInLegacyNamespace =
        "<Project xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\"><Import Project=\"Sdk.props\" Sdk=\"Microsoft.NET.Sdk\" /></Project>";
    private const string Legacy = "<Project xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\" />";
    private const string LegacyWithExtraSdk =
        "<Project xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\"><Sdk Name=\"Extra.Sdk\" /></Project>";

    private Solution SolutionWithProject(
        bool withFilePath = true, string? assemblyPath = null, string projectXml = SdkAttribute, bool withReference = false,
        bool withDocument = true)
    {
        var projectDirectory = Directory.CreateDirectory(Path.Combine(_directory, "Demo")).FullName;
        File.WriteAllText(Path.Combine(projectDirectory, "Demo.csproj"), projectXml);
        var workspace = new AdhocWorkspace();
        var projectId = ProjectId.CreateNewId();
        var project = ProjectInfo.Create(
                projectId, VersionStamp.Create(), "Demo", "Demo", LanguageNames.CSharp,
                filePath: withFilePath ? Path.Combine(projectDirectory, "Demo.csproj") : null)
            .WithCompilationOutputInfo(default(CompilationOutputInfo).WithAssemblyPath(assemblyPath))
            .WithMetadataReferences(withReference ? [TestReferences.CoreLib] : [])
            .WithDocuments(!withDocument ? [] : [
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
        var solution = SolutionWithProject();

        var dropped = Assert.Single(SolutionLoader.FindDegradedProjects(solution));

        Assert.True(dropped.NotRestored);
        var message = MessageOf(dropped);
        Assert.Contains("not restored", message, StringComparison.Ordinal);
        Assert.Contains("Demo", message, StringComparison.Ordinal);
        Assert.Contains("dotnet restore", message, StringComparison.Ordinal);
        Assert.Contains("rebuild_solution", message, StringComparison.Ordinal);
        Assert.DoesNotContain("design-time build dropped", message, StringComparison.Ordinal);
        Assert.False(SolutionLoader.IsRetryable(message));
    }

    [Fact]
    public void DroppedReferences_WithRestoreOutput_ReportsADroppedReferenceThatARetryMayClear()
    {
        var solution = SolutionWithProject();
        var obj = Directory.CreateDirectory(Path.Combine(_directory, "Demo", "obj")).FullName;
        File.WriteAllText(Path.Combine(obj, "project.assets.json"), "{}");

        var dropped = Assert.Single(SolutionLoader.FindDegradedProjects(solution));

        Assert.False(dropped.NotRestored);
        Assert.Contains("design-time build dropped references", MessageOf(dropped), StringComparison.Ordinal);
        Assert.True(SolutionLoader.IsRetryable(MessageOf(dropped)));
    }

    [Fact]
    public void DroppedReferences_AssetsAboveTheIntermediateAssembly_CountAsRestored()
    {
        // The artifacts layout puts obj outside the project directory: artifacts/obj/Demo/debug/Demo.dll.
        var intermediate = Directory.CreateDirectory(Path.Combine(_directory, "artifacts", "obj", "Demo", "debug")).FullName;
        File.WriteAllText(Path.Combine(_directory, "artifacts", "obj", "Demo", "project.assets.json"), "{}");
        var solution = SolutionWithProject(assemblyPath: Path.Combine(intermediate, "Demo.dll"));

        Assert.False(Assert.Single(SolutionLoader.FindDegradedProjects(solution)).NotRestored);
    }

    [Fact]
    public void DroppedReferences_ProjectWithoutAFilePath_CountsAsRestored()
    {
        var solution = SolutionWithProject(withFilePath: false);

        Assert.False(Assert.Single(SolutionLoader.FindDegradedProjects(solution)).NotRestored);
    }

    [Theory]
    [InlineData(SdkAttribute)]
    [InlineData(SdkElement)]
    [InlineData(SdkImport)]
    [InlineData(SdkImportInLegacyNamespace)]
    public void FrameworkReferences_WithoutRestoreOutput_SdkStyleProjectIsNotRestored(string projectXml)
    {
        var solution = SolutionWithProject(projectXml: projectXml, withReference: true);

        Assert.True(Assert.Single(SolutionLoader.FindDegradedProjects(solution)).NotRestored);
    }

    [Theory]
    [InlineData(Legacy)]
    [InlineData(LegacyWithExtraSdk)]
    public void FrameworkReferences_WithoutRestoreOutput_LegacyProjectIsExempt(string projectXml)
    {
        var solution = SolutionWithProject(projectXml: projectXml, withReference: true);

        Assert.Empty(SolutionLoader.FindDegradedProjects(solution));
    }

    [Fact]
    public void DroppedReferences_LegacyProject_IsNotReportedAsNotRestored()
    {
        var solution = SolutionWithProject(projectXml: Legacy);

        Assert.False(Assert.Single(SolutionLoader.FindDegradedProjects(solution)).NotRestored);
    }

    [Fact]
    public void FrameworkReferences_WithRestoreOutput_IsClean()
    {
        var solution = SolutionWithProject(withReference: true);
        var obj = Directory.CreateDirectory(Path.Combine(_directory, "Demo", "obj")).FullName;
        File.WriteAllText(Path.Combine(obj, "project.assets.json"), "{}");

        Assert.Empty(SolutionLoader.FindDegradedProjects(solution));
    }

    [Fact]
    public void FrameworkReferences_RestoreOutputInACustomExtensionsPath_IsClean()
    {
        // Restore follows MSBuildProjectExtensionsPath, which no output path of the project points at.
        File.WriteAllText(Path.Combine(_directory, "Directory.Build.props"), """
            <Project>
              <PropertyGroup><MSBuildProjectExtensionsPath>$(MSBuildThisFileDirectory)ext/</MSBuildProjectExtensionsPath></PropertyGroup>
            </Project>
            """);
        var solution = SolutionWithProject(withReference: true, projectXml:
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        Assert.True(Assert.Single(SolutionLoader.FindDegradedProjects(solution)).NotRestored);

        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(_directory, "ext")).FullName, "project.assets.json"), "{}");

        Assert.Empty(SolutionLoader.FindDegradedProjects(solution));
    }

    [Fact]
    public void FrameworkReferences_SdkStyleProjectWithPackagesConfig_IsExempt()
    {
        var solution = SolutionWithProject(withReference: true, projectXml:
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework>" +
            "<RestoreProjectStyle>PackagesConfig</RestoreProjectStyle></PropertyGroup></Project>");

        Assert.Empty(SolutionLoader.FindDegradedProjects(solution));
    }

    [Fact]
    public void FrameworkReferences_LegacyProjectWithAnInactiveSdkImport_IsExempt()
    {
        var solution = SolutionWithProject(withReference: true, projectXml: SdkImportInLegacyNamespace.Replace(
            " />", " Condition=\"false\" />", StringComparison.Ordinal));

        Assert.Empty(SolutionLoader.FindDegradedProjects(solution));
    }

    [Fact]
    public void FrameworkReferences_SdkThatCannotBeResolved_IsNotRestored()
    {
        var solution = SolutionWithProject(withReference: true, projectXml: "<Project Sdk=\"Codelens.No.Such.Sdk\" />");

        Assert.True(Assert.Single(SolutionLoader.FindDegradedProjects(solution)).NotRestored);
    }

    [Fact]
    public void FrameworkReferences_ProjectThatMSBuildCannotEvaluate_IsNotRestored()
    {
        var solution = SolutionWithProject(withReference: true, projectXml:
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup Condition=\"'$(\" /></Project>");

        Assert.True(Assert.Single(SolutionLoader.FindDegradedProjects(solution)).NotRestored);
    }

    [Fact]
    public void Placeholder_WithoutRestoreOutput_IsLeftToTheSkippedProjects()
    {
        Assert.Empty(SolutionLoader.FindDegradedProjects(SolutionWithProject(withDocument: false)));
    }

    private static readonly SolutionLoader.DegradedProject NotRestored = new("A", NotRestored: true);
    private static readonly SolutionLoader.DegradedProject Dropped = new("B", NotRestored: false);

    private static string MessageOf(SolutionLoader.DegradedProject project) => Assert.Single(SolutionLoader.MessagesOf([project]));

    [Theory]
    [InlineData(10, "P10. Run")]
    [InlineData(11, "P10 and 1 more. Run")]
    public void Messages_UnrestoredProjects_ShareOneDiagnosticThatNamesAtMostTen(int count, string expected)
    {
        var unrestored = Enumerable.Range(1, count).Select(i => new SolutionLoader.DegradedProject($"P{i}", NotRestored: true));

        var messages = SolutionLoader.MessagesOf([Dropped, .. unrestored]);

        Assert.Equal(2, messages.Length);
        Assert.StartsWith($"{count} project(s) not restored", messages[0], StringComparison.Ordinal);
        Assert.Contains(expected, messages[0], StringComparison.Ordinal);
        Assert.StartsWith("B: ", messages[1], StringComparison.Ordinal);
    }

    [Fact]
    public void AfterDegradedAttempt_OnlyUnrestoredProjects_StopsWithoutRetrying()
    {
        var (retry, message) = SolutionLoader.AfterDegradedAttempt([NotRestored], 1, attempt: 1, maxAttempts: 3);

        Assert.False(retry);
        Assert.Contains("Not retrying", message, StringComparison.Ordinal);
    }

    [Fact]
    public void AfterDegradedAttempt_DroppedReferencesWithAttemptsLeft_Retries()
    {
        var (retry, message) = SolutionLoader.AfterDegradedAttempt([NotRestored, Dropped], 2, attempt: 1, maxAttempts: 3);

        Assert.True(retry);
        Assert.Contains("retrying (1/2)", message, StringComparison.Ordinal);
    }

    [Fact]
    public void AfterDegradedAttempt_LastAttempt_StopsAndReportsTheBestAttempt()
    {
        var (retry, message) = SolutionLoader.AfterDegradedAttempt([Dropped], 1, attempt: 3, maxAttempts: 3);

        Assert.False(retry);
        Assert.Contains("remained degraded after 3 attempt(s); 1 project(s)", message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadSolutionNote_SuggestsARetryOnlyWhenARetryCanHelp()
    {
        Assert.Equal("", LoadSolutionTool.DegradedNote([]));
        Assert.DoesNotContain("re-attempt the load", LoadSolutionTool.DegradedNote([MessageOf(NotRestored)]), StringComparison.Ordinal);
        Assert.Contains("re-attempt the load", LoadSolutionTool.DegradedNote([MessageOf(NotRestored), MessageOf(Dropped)]), StringComparison.Ordinal);
    }

    [Fact]
    public void LoadSolutionNote_ListsAtMostFiveProjects()
    {
        var note = LoadSolutionTool.DegradedNote(Enumerable.Range(1, 6).Select(i => $"P{i}: x").ToArray());

        Assert.Contains("6 load diagnostic(s)", note, StringComparison.Ordinal);
        Assert.Contains("P5: x …", note, StringComparison.Ordinal);
        Assert.DoesNotContain("P6", note, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadSolutionNote_WithFiveEarlierDiagnostics_StillNamesTheReloadFailure()
    {
        var loaded = new LoadedSolution
        {
            Solution = LoadedSolution.Empty.Solution,
            Compilations = LoadedSolution.Empty.Compilations,
            LoadDiagnostics = Enumerable.Range(1, 5).Select(i => $"P{i}: x").ToArray()
        };

        var failed = loaded.WithReloadFailure("first cause").WithReloadFailure("reload cause");

        Assert.Contains("reload cause", LoadSolutionTool.DegradedNote(failed.LoadDiagnostics), StringComparison.Ordinal);
        Assert.Equal(["reload cause", .. loaded.LoadDiagnostics], failed.LoadDiagnostics);
        Assert.Equal(loaded.LoadDiagnostics, failed.WithReloadFailure(null).LoadDiagnostics);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SymbolLookups_CarryUnreliableOnlyWhenTheLoadIsDegraded(bool degraded)
    {
        var project = new AdhocWorkspace().AddProject("Demo", LanguageNames.CSharp)
            .AddMetadataReference(TestReferences.CoreLib)
            .AddDocument("Use.cs", "class Use { }").Project;
        var loaded = new LoadedSolution
        {
            Solution = project.Solution,
            Compilations = new Dictionary<ProjectId, Compilation> { [project.Id] = (await project.GetCompilationAsync())! },
            LoadDiagnostics = degraded ? LoadDiagnostics : [],
        };
        using var multi = MultiSolutionManager.CreateForTesting(
            new Dictionary<string, SolutionManager>(StringComparer.Ordinal) { ["/x/Demo.slnx"] = SolutionManager.CreateFromLoaded(loaded) },
            "/x/Demo.slnx");

        var definition = GoToDefinitionTool.Execute(multi, "Use");
        Assert.Single(definition.Items);
        Assert.Equal(degraded, definition.Summary is not null);

        var search = SearchSymbolsTool.Execute(multi, "Use");
        Assert.NotEmpty(search.Items);
        Assert.Equal(degraded, Summary(search.Summary).TryGetProperty("unreliable", out _));

        foreach (var tool in new[] { "get_type_hierarchy", "get_symbol_context", "get_type_overview" })
        {
            // A type of the solution and a compiled one take different paths.
            foreach (var type in new[] { "Use", "System.String" })
            {
                var found = UnrestoredProjectLoadTests.LookUpType(tool, multi, type);
                Assert.Equal(degraded, JsonSerializer.SerializeToElement(found, JsonSerializerOptions.Web).TryGetProperty("unreliable", out _));
            }

            var error = Assert.Throws<McpToolException>(() => UnrestoredProjectLoadTests.LookUpType(tool, multi, "NoSuchType"));
            Assert.Equal(degraded, Summary(error.Details).TryGetProperty("unreliable", out _));
        }
    }

    [Fact]
    public void ListSolutions_DegradedLoad_ListsTheLoadDiagnostics()
    {
        var loaded = new LoadedSolution
        {
            Solution = new AdhocWorkspace().CurrentSolution,
            Compilations = new Dictionary<ProjectId, Compilation>(),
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
        var loaded = new LoadedSolution { Solution = new AdhocWorkspace().CurrentSolution, Compilations = new Dictionary<ProjectId, Compilation>() };
        using var multi = MultiSolutionManager.CreateForTesting(
            new Dictionary<string, SolutionManager>(StringComparer.Ordinal) { ["/x/Demo.slnx"] = SolutionManager.CreateFromLoaded(loaded) },
            "/x/Demo.slnx");

        Assert.Null(Assert.Single(multi.ListSolutions()).LoadDiagnostics);
    }
}
