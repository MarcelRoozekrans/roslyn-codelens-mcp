using Microsoft.CodeAnalysis;
using RoslynCodeLens.Models;
using RoslynCodeLens.Tests.Fixtures;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests.Tools;

/// <summary>
/// search_symbols collects every match before it sorts and cuts, so <c>limit</c> alone decides what is left out and
/// the envelope counts what was found (#787).
/// </summary>
public class SearchSymbolsLimitTests
{
    private const string SolutionPath = "/repo/Demo.sln";

    private static string Repeat(string format) =>
        string.Join('\n', Enumerable.Range(1, 60).Select(i => string.Format(
            System.Globalization.CultureInfo.InvariantCulture, format, i)));

    private static ToolListResult<SymbolLocation> Search(
        string source, string query, int? limit = null,
        RenameTestWorkspaceOptions options = RenameTestWorkspaceOptions.None)
    {
        var (loaded, _) = RenameTestWorkspace.Create(options, ("Demo.cs", source));
        using var manager = MultiSolutionManager.CreateForTesting(
            new Dictionary<string, SolutionManager>(StringComparer.Ordinal)
            {
                [SolutionPath] = SolutionManager.CreateFromLoaded(loaded),
            },
            SolutionPath);
        return SearchSymbolsTool.Execute(manager, query, limit);
    }

    private static readonly string Widgets =
        "namespace Demo;\n" + Repeat("public class Widget{0:00} {{ }}") + "\npublic class Widget { }";

    [Fact]
    public void MoreThanFiftyTypes_AreAllReturned_ExactMatchFirst()
    {
        var result = Search(Widgets, "Widget");

        Assert.Equal(61, result.Items.Count);
        Assert.Equal(61, result.TotalCount);
        Assert.False(result.Truncated);
        Assert.Equal("Demo.Widget", result.Items[0].FullName);
    }

    [Fact]
    public void Limit_CutsAfterSorting_AndReportsTheFullCount()
    {
        var result = Search(Widgets, "Widget", limit: 10);

        Assert.Equal(10, result.Items.Count);
        Assert.Equal(61, result.TotalCount);
        Assert.True(result.Truncated);
        Assert.Equal("Demo.Widget", result.Items[0].FullName);
        Assert.Contains("\"class\":61", System.Text.Json.JsonSerializer.Serialize(result.Summary), StringComparison.Ordinal);
    }

    [Fact]
    public void MoreThanFiftyTypes_DoNotHideMembers()
    {
        var result = Search(Widgets + "\npublic class Host { public int WidgetCount; }", "Widget");

        Assert.Equal(62, result.TotalCount);
        Assert.Contains(result.Items, s => string.Equals(s.Type, "field", StringComparison.Ordinal));
    }

    [Fact]
    public void MoreThanFiftyMembers_AreAllReturned()
    {
        var result = Search("public class Host {\n" + Repeat("public int Run{0:00};") + "\n}", "Run");

        Assert.Equal(60, result.TotalCount);
    }

    // The display string of a method or generic type carries more than its name: parameters, default values, type arguments.
    [Theory]
    [InlineData("public class Host { public void Run(double max = double.MaxValue) { } }", "Host.Run(")]
    [InlineData("namespace last { public class Run<T> { } }", "last.Run<T>")]
    [InlineData("public interface IRun { void Run(); } public class Host : IRun { void IRun.Run() { } }", "Host.Run()")]
    public void ExactName_RanksBeforePrefix_WhateverTheDisplayString(string declaration, string expected)
    {
        var result = Search(
            declaration + "\npublic class A {\n" + Repeat("public int Run{0:00};") + "\n}", "Run", limit: 5);

        Assert.Contains(result.Items, s => s.FullName.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void MoreThanFiftyMetadataTypes_AreAllCounted_ExactMatchFirst()
    {
        var result = Search("public class Host { }", "Exception", limit: 5);

        Assert.Equal(5, result.Items.Count);
        Assert.True(result.TotalCount > 50, $"totalCount was {result.TotalCount}");
        Assert.True(result.Truncated);
        Assert.Equal("System.Exception", result.Items[0].FullName);
    }

    [Fact]
    public void MoreThanFiftySourceMatches_DoNotHidePackageTypes()
    {
        var result = Search(
            Repeat("public class Assert{0:00} {{ }}"), "Assert", options: RenameTestWorkspaceOptions.FrameworkReferences);

        Assert.Contains(result.Items, s => string.Equals(s.FullName, "Xunit.Assert", StringComparison.Ordinal));
    }

    // A referencing project's compilation also lists the solution's own projects among its referenced assemblies.
    [Fact]
    public void TypeInAReferencedProject_IsListedOnce()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(
            ("Lib", [("Lib.cs", "namespace Lib; public class Widget { }")]),
            ("App", [("App.cs", "namespace App; public class Host { public Lib.Widget? Value; }")]));

        var results = SearchSymbolsLogic.Execute(
            resolver, new RoslynCodeLens.Symbols.MetadataSymbolResolver(loaded, resolver), "Widget");

        var widget = Assert.Single(results, s => string.Equals(s.FullName, "Lib.Widget", StringComparison.Ordinal));
        Assert.Equal("Lib.cs", widget.File);
    }

    // App references a compiled Lib.dll and Zed the Lib project. App's compilation comes first in the index.
    [Theory]
    [InlineData("Widget", "Lib.Widget")]
    [InlineData("Spin", "void Widget.Spin()")]
    public async Task SymbolOfAProjectThatIsAlsoReferencedAsADll_IsListedOnce_FromSource(string query, string fullName)
    {
        const string source = "namespace Lib; public class Widget { public void Spin() { } }";

        var results = await SearchWithProjectAndDll(source, source, query);

        var symbol = Assert.Single(results);
        Assert.Equal(fullName, symbol.FullName);
        Assert.Equal("Lib.cs", symbol.File);
    }

    // A nested type and a type in a namespace can have the same display string.
    [Fact]
    public async Task TypeOfADllThatOnlyLooksLikeTheProjectsType_IsListedToo()
    {
        var results = await SearchWithProjectAndDll(
            "namespace N; public class Outer { public class Widget { } }",
            "namespace N.Outer; public class Widget { }",
            "Widget");

        Assert.Equal(["N.Outer.Widget", "N.Outer.Widget"], results.Select(s => s.FullName));
        Assert.Single(results, s => string.Equals(s.File, "Lib.cs", StringComparison.Ordinal));
        Assert.Single(results, s => string.Equals(s.Origin?.Kind, "metadata", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TypeWithoutAFile_IsStillListedFromTheDll()
    {
        const string source = "namespace Lib; public class Widget { }";

        var results = await SearchWithProjectAndDll(source, source, "Widget", projectFile: "");

        Assert.Contains(results, s => string.Equals(s.FullName, "Lib.Widget", StringComparison.Ordinal));
    }

    // The DLL is an older version. With the same identity as the project, only one of the two would be searched.
    private static async Task<IReadOnlyList<SymbolLocation>> SearchWithProjectAndDll(
        string projectSource, string dllSource, string query, string projectFile = "Lib.cs")
    {
        const string version = "[assembly: System.Reflection.AssemblyVersion(\"0.9.0.0\")] ";
        var (dll, _) = RenameTestWorkspace.Create(("Lib", [("Lib.cs", version + dllSource)]));
        using var image = new MemoryStream();
        Assert.True(Assert.Single(dll.Compilations.Values).Emit(image).Success);

        var (lib, _) = RenameTestWorkspace.Create(("Lib", [(projectFile, projectSource)]));
        var libProject = Assert.Single(lib.Solution.Projects);
        var solution = AddProject(lib.Solution, "App", MetadataReference.CreateFromImage(image.ToArray()), project: null);
        solution = AddProject(solution, "Zed", dll: null, new ProjectReference(libProject.Id));
        var compilations = new Dictionary<ProjectId, Compilation>();
        foreach (var project in solution.Projects)
            compilations[project.Id] = (await project.GetCompilationAsync())!;
        var loaded = new LoadedSolution { Solution = solution, Compilations = compilations };
        var resolver = new RoslynCodeLens.SymbolResolver(loaded);

        return SearchSymbolsLogic.Execute(
            resolver, new RoslynCodeLens.Symbols.MetadataSymbolResolver(loaded, resolver), query);
    }

    private static Solution AddProject(Solution solution, string name, MetadataReference? dll, ProjectReference? project)
    {
        var id = ProjectId.CreateNewId();
        return solution.AddProject(ProjectInfo.Create(id, VersionStamp.Create(), name, name, LanguageNames.CSharp)
            .WithCompilationOptions(new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
            .WithMetadataReferences(dll is null ? [TestReferences.CoreLib] : [TestReferences.CoreLib, dll])
            .WithProjectReferences(project is null ? [] : [project]));
    }
}
