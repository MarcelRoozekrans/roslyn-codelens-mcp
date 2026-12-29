using System.Text.Json;
using Microsoft.CodeAnalysis;
using RoslynCodeLens.Models;
using RoslynCodeLens.Tests.Fixtures;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests;

/// <summary>
/// An SDK-style project without restore output keeps its framework references but loses its package references, so
/// its load is reported as degraded whatever its reference count (#774).
/// </summary>
public sealed class UnrestoredProjectLoadTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("codelens-774-").FullName;

    private string SolutionPath => Path.Combine(_directory, "Demo.slnx");

    // A manager made with CreateFromLoaded does not own the workspace, so the test class disposes it.
    private Workspace? _unrestoredWorkspace;

    public void Dispose()
    {
        _unrestoredWorkspace?.Dispose();
        Directory.Delete(_directory, recursive: true);
        File.Delete(FixtureRestore.LockPath(SolutionPath));
    }

    [Theory]
    [InlineData("Demo.sln")]
    [InlineData("work/Demo.slnx")]
    public void SolutionProperties_AreThoseMSBuildSets(string relativePath)
    {
        var root = Path.GetPathRoot(_directory)!;
        var path = Path.GetFullPath(Path.Combine(root, relativePath));

        var properties = SolutionLoader.SolutionProperties(path);

        var subdirectory = Path.GetDirectoryName(relativePath)!;
        Assert.Equal(subdirectory.Length == 0 ? root : root + subdirectory + Path.DirectorySeparatorChar, properties["SolutionDir"]);
        Assert.Equal(path, properties["SolutionPath"]);
        Assert.Equal(Path.GetFileName(relativePath), properties["SolutionFileName"]);
        Assert.Equal("Demo", properties["SolutionName"]);
        Assert.Equal(Path.GetExtension(relativePath), properties["SolutionExt"]);
        Assert.Equal(5, properties.Count);
    }

    [Fact]
    public void SolutionProperties_WithoutASolution_AreEmpty() => Assert.Empty(SolutionLoader.SolutionProperties(null));

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task OpenAsync_UnrestoredProject_ReportsItOnce(bool withPackageReference, bool filtered)
    {
        WriteProject(withPackageReference);

        var open = await new SolutionLoader().OpenAsync(
            SolutionPath, filtered ? new ProjectFilter(["Demo"], []) : null);
        using var workspace = open.Workspace;

        Assert.Single(open.Solution.Projects);
        var diagnostic = Assert.Single(open.LoadDiagnostics);
        Assert.Contains(": Demo. ", diagnostic, StringComparison.Ordinal);
        Assert.Contains("1 project(s) not restored", diagnostic, StringComparison.Ordinal);
        Assert.Contains("dotnet restore", diagnostic, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OpenAsync_UnrestoredMultiTargetedProject_IsCountedOnce()
    {
        WriteProject(withPackageReference: true, "<TargetFrameworks>net10.0;netstandard2.0</TargetFrameworks>");

        var open = await new SolutionLoader().OpenAsync(SolutionPath);
        using var workspace = open.Workspace;

        Assert.Equal(2, open.Solution.ProjectIds.Count);
        Assert.StartsWith("1 project(s) not restored", Assert.Single(open.LoadDiagnostics), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("$(SolutionDir)ext/$(MSBuildProjectName)/", "ext/Demo", false)]
    [InlineData("$(SolutionDir)ext/$(MSBuildProjectName)/", "ext/Demo", true)]
    [InlineData("$(MSBuildThisFileDirectory)ext/$(SolutionName)Restore/", "ext/DemoRestore", false)]
    [InlineData("$(MSBuildThisFileDirectory)ext/$(SolutionName)Restore/", "ext/DemoRestore", true)]
    public async Task OpenAsync_RestoreOutputPathBuiltFromTheSolution_ResolvesThePackages(
        string extensionsPath, string assetsDirectory, bool filtered)
    {
        WriteProject(withPackageReference: true);
        File.WriteAllText(Path.Combine(_directory, "Directory.Build.props"), $"""
            <Project>
              <PropertyGroup><MSBuildProjectExtensionsPath>{extensionsPath}</MSBuildProjectExtensionsPath></PropertyGroup>
            </Project>
            """);
        var assets = Path.Combine(_directory, assetsDirectory, "project.assets.json");
        await FixtureRestore.EnsureAsync(SolutionPath, "solution with a moved restore output", () => File.Exists(assets));
        Assert.True(File.Exists(assets));

        var open = await new SolutionLoader().OpenAsync(SolutionPath, filtered ? new ProjectFilter(["Demo"], []) : null);
        using var workspace = open.Workspace;

        Assert.Empty(open.LoadDiagnostics);
        var compilation = await Assert.Single(open.Solution.Projects).GetCompilationAsync();
        Assert.NotNull(compilation!.GetTypeByMetadataName("Newtonsoft.Json.JsonConvert"));
    }

    [Fact]
    public async Task LoadAsync_UnrestoredProject_WarnsInLookupsAndRefusesEdits()
    {
        WriteProject(withPackageReference: true);

        var loaded = await new SolutionLoader().LoadAsync(SolutionPath);
        using var workspace = loaded.Solution.Workspace;

        Assert.Contains("Run 'dotnet restore'", SolutionChangeSafety.DegradedApplyRefusal(loaded, force: false, "rename"), StringComparison.Ordinal);
        Assert.Contains("Run 'dotnet restore'", SolutionChangeSafety.DegradedPreviewWarning(loaded, "rename", "Preview."), StringComparison.Ordinal);
        Assert.DoesNotContain("re-attempt the load", LoadSolutionTool.DegradedNote(loaded.LoadDiagnostics), StringComparison.Ordinal);
    }

    /// <summary>
    /// The base of <c>Resolver</c> comes from the package that is missing, so each answer differs from that of the
    /// restored solution and has to say so (#834).
    /// </summary>
    [Fact]
    public async Task GoToDefinition_UnrestoredProject_SummaryCarriesUnreliable()
    {
        using var manager = await LoadUnrestoredAsync();

        var result = GoToDefinitionTool.Execute(manager, "DefaultContractResolver");

        Assert.Empty(result.Items);
        AssertUnreliable(Json(result).GetProperty("summary"));
    }

    [Fact]
    public async Task SearchSymbols_UnrestoredProject_SummaryCarriesUnreliable()
    {
        using var manager = await LoadUnrestoredAsync();

        var result = SearchSymbolsTool.Execute(manager, "DefaultContractResolver");

        Assert.Empty(result.Items);
        var summary = Json(result).GetProperty("summary");
        AssertUnreliable(summary);
        Assert.Equal(JsonValueKind.Object, summary.GetProperty("byKind").ValueKind);
    }

    [Fact]
    public async Task GetTypeHierarchy_UnrestoredProject_CarriesUnreliable()
    {
        using var manager = await LoadUnrestoredAsync();

        var result = GetTypeHierarchyTool.Execute(manager, "Resolver");

        Assert.Empty(result.Interfaces);
        AssertUnreliable(Json(result));
    }

    [Fact]
    public async Task GetSymbolContext_UnrestoredProject_CarriesUnreliable()
    {
        using var manager = await LoadUnrestoredAsync();

        var result = GetSymbolContextTool.Execute(manager, "Resolver");

        Assert.Empty(result.Interfaces);
        AssertUnreliable(Json(result));
    }

    [Fact]
    public async Task GetTypeOverview_UnrestoredProject_CarriesUnreliableOnce()
    {
        using var manager = await LoadUnrestoredAsync();

        var overview = Json(GetTypeOverviewTool.Execute(manager, "Resolver"));

        AssertUnreliable(overview);
        Assert.False(overview.GetProperty("context").TryGetProperty("unreliable", out _));
        Assert.False(overview.GetProperty("hierarchy").TryGetProperty("unreliable", out _));
    }

    [Theory]
    [InlineData("get_type_hierarchy")]
    [InlineData("get_symbol_context")]
    [InlineData("get_type_overview")]
    public async Task TypeLookup_UnrestoredProject_NotFoundCarriesUnreliable(string tool)
    {
        using var manager = await LoadUnrestoredAsync();

        var error = Assert.Throws<McpToolException>(() => LookUpType(tool, manager, "DefaultContractResolver"));

        Assert.Equal(ToolErrorCode.SymbolNotFound, error.Code);
        var details = Json(error.Details);
        Assert.Equal("DefaultContractResolver", details.GetProperty("symbol").GetString());
        AssertUnreliable(details);
    }

    internal static object LookUpType(string tool, MultiSolutionManager manager, string type) => tool switch
    {
        "get_type_hierarchy" => GetTypeHierarchyTool.Execute(manager, type),
        "get_symbol_context" => GetSymbolContextTool.Execute(manager, type),
        "get_type_overview" => GetTypeOverviewTool.Execute(manager, type),
        _ => throw new ArgumentOutOfRangeException(nameof(tool), tool, "Unknown tool"),
    };

    private static JsonElement Json(object? value) => JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web);

    private static void AssertUnreliable(JsonElement carrier)
    {
        Assert.Equal(JsonValueKind.Object, carrier.ValueKind);
        Assert.True(carrier.TryGetProperty("unreliable", out var unreliable), carrier.GetRawText());
        Assert.False(string.IsNullOrEmpty(unreliable.GetProperty("reason").GetString()));
        Assert.Contains("dotnet restore", Assert.Single(unreliable.GetProperty("loadDiagnostics").EnumerateArray()).GetString(), StringComparison.Ordinal);
    }

    private async Task<MultiSolutionManager> LoadUnrestoredAsync()
    {
        WriteProject(withPackageReference: true);
        File.WriteAllText(
            Path.Combine(_directory, "Demo", "Resolver.cs"),
            "namespace Demo; public class Resolver : Newtonsoft.Json.Serialization.DefaultContractResolver { }");
        var loaded = await new SolutionLoader().LoadAsync(SolutionPath);
        _unrestoredWorkspace = loaded.Solution.Workspace;
        return MultiSolutionManager.CreateForTesting(
            new Dictionary<string, SolutionManager>(StringComparer.Ordinal) { [SolutionPath] = SolutionManager.CreateFromLoaded(loaded) },
            SolutionPath);
    }

    private void WriteProject(
        bool withPackageReference, string targetFramework = "<TargetFramework>net10.0</TargetFramework>")
    {
        var directory = Directory.CreateDirectory(Path.Combine(_directory, "Demo")).FullName;
        var package = withPackageReference
            ? "<ItemGroup><PackageReference Include=\"Newtonsoft.Json\" Version=\"13.0.3\" /></ItemGroup>"
            : "";
        File.WriteAllText(Path.Combine(directory, "Demo.csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>{targetFramework}</PropertyGroup>
              {package}
            </Project>
            """);
        File.WriteAllText(Path.Combine(directory, "J.cs"), "namespace Demo; public class J { }");
        File.WriteAllText(SolutionPath, "<Solution><Project Path=\"Demo/Demo.csproj\" /></Solution>");
    }
}
