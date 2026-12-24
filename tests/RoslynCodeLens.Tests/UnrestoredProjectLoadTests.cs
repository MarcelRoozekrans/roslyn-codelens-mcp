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

    public void Dispose()
    {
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
