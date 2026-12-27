using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using RoslynCodeLens.Security;

namespace RoslynCodeLens.Tests.Security;

public class AnalyzerAllowlistTests
{
    private static readonly string Nuget = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");

    [Fact]
    public void NugetGlobalPackages_IsAllowed_UnderDefaultPolicy()
    {
        var policy = new AnalyzerAllowlist("nuget-and-solution-bin", AnalyzerAllowlist.DefaultNugetGlobal(), dotnetSdkRoot: null);
        var dll = Path.Combine(Nuget, "stylecop.analyzers", "1.2.0", "analyzers", "dotnet", "cs", "StyleCop.Analyzers.dll");
        Assert.True(policy.IsAllowed(dll, solutionDir: "c:\\repos\\my-app"));
    }

    [Fact]
    public void SolutionBinPath_IsAllowed_UnderDefaultPolicy()
    {
        var policy = new AnalyzerAllowlist("nuget-and-solution-bin", AnalyzerAllowlist.DefaultNugetGlobal(), dotnetSdkRoot: null);
        var dll = Path.Combine("c:\\repos\\my-app", "src", "MyProj", "bin", "Debug", "net8.0", "MyProj.Analyzers.dll");
        Assert.True(policy.IsAllowed(dll, solutionDir: "c:\\repos\\my-app"));
    }

    [Fact]
    public void RandomPath_IsRejected_UnderDefaultPolicy()
    {
        var policy = new AnalyzerAllowlist("nuget-and-solution-bin", AnalyzerAllowlist.DefaultNugetGlobal(), dotnetSdkRoot: null);
        Assert.False(policy.IsAllowed("c:\\evil\\Analyzer.dll", solutionDir: "c:\\repos\\my-app"));
    }

    [Fact]
    public void SolutionLocalToolsPath_IsRejected_UnderDefaultPolicy()
    {
        var policy = new AnalyzerAllowlist("nuget-and-solution-bin", AnalyzerAllowlist.DefaultNugetGlobal(), dotnetSdkRoot: null);
        var dll = Path.Combine("c:\\repos\\my-app", "tools", "EvilAnalyzer.dll");
        Assert.False(policy.IsAllowed(dll, solutionDir: "c:\\repos\\my-app"));
    }

    [Fact]
    public void DotnetSdkPath_IsAllowed_WhenSdkRootKnown()
    {
        var sdkRoot = OperatingSystem.IsWindows() ? "c:\\Program Files\\dotnet" : "/usr/share/dotnet";
        var policy = new AnalyzerAllowlist("nuget-and-solution-bin", AnalyzerAllowlist.DefaultNugetGlobal(), dotnetSdkRoot: sdkRoot);
        var dll = Path.Combine(sdkRoot, "sdk", "10.0.100", "Roslyn", "bincore", "Microsoft.CodeAnalysis.dll");
        Assert.True(policy.IsAllowed(dll, solutionDir: "c:\\repos\\my-app"));
    }

    [Fact]
    public void AllPolicy_AllowsEverything()
    {
        var policy = new AnalyzerAllowlist("all", AnalyzerAllowlist.DefaultNugetGlobal(), dotnetSdkRoot: null);
        Assert.True(policy.IsAllowed("c:\\evil\\Analyzer.dll", solutionDir: "c:\\repos\\my-app"));
    }

    [Fact]
    public void StrictPolicy_RejectsSolutionBin()
    {
        var policy = new AnalyzerAllowlist("strict", AnalyzerAllowlist.DefaultNugetGlobal(), dotnetSdkRoot: null);
        var dll = Path.Combine("c:\\repos\\my-app", "src", "MyProj", "bin", "Debug", "net8.0", "MyProj.Analyzers.dll");
        Assert.False(policy.IsAllowed(dll, solutionDir: "c:\\repos\\my-app"));
    }

    [Theory]
    [InlineData("App.sln", 1)]
    [InlineData(null, 0)]
    public void AllowedReferences_LeavesOutWhatHasNoPath(string? solutionPath, int expected)
    {
        using var workspace = new AdhocWorkspace();
        var dll = Path.Combine(Path.GetTempPath(), "SomeAnalyzer.dll");
        var project = workspace
            .AddSolution(SolutionInfo.Create(SolutionId.CreateNewId(), VersionStamp.Create(),
                solutionPath is null ? null : Path.Combine(Path.GetTempPath(), solutionPath)))
            .AddProject("P", "P", LanguageNames.CSharp)
            .AddAnalyzerReference(new UnresolvedAnalyzerReference(dll))
            .AddAnalyzerReference(new AnalyzerImageReference([]));
        var policy = new AnalyzerAllowlist("all", AnalyzerAllowlist.DefaultNugetGlobal(), dotnetSdkRoot: null);

        Assert.Equal(Enumerable.Repeat(dll, expected), policy.AllowedReferences(project).Select(r => r.FullPath));
    }
}
