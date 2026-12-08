using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using RoslynCodeLens.Analysis;

namespace RoslynCodeLens.Tests.Analysis;

public class MarkupDocumentMapTests
{
    private const string GeneratorDirectory = "/proj/obj/Debug/net10.0/Microsoft.CodeAnalysis.Razor.Compiler/Microsoft.NET.Sdk.Razor.SourceGenerators.RazorSourceGenerator";

    // From the .NET 11 SDK on, the Razor generator writes the partial class header of a component to a separate
    // X_razor.decl.g.cs. That file has no #pragma checksum or #line for its markup, and it is often the first
    // location of the component's type, so a result that points at it has to name the markup too.
    [Fact]
    public void BuildGeneratedToMarkup_MapsTheComponentAndItsDeclarationFile()
    {
        var map = MarkupDocumentMap.BuildGeneratedToMarkup(Load(
            [("NavMenu.razor", ["Components"])],
            ["Components/NavMenu_razor.g.cs", "Components/NavMenu_razor.decl.g.cs"]));

        Assert.Equal("/proj/Components/NavMenu.razor", map[$"{GeneratorDirectory}/Components/NavMenu_razor.g.cs"]);
        Assert.Equal("/proj/Components/NavMenu.razor", map[$"{GeneratorDirectory}/Components/NavMenu_razor.decl.g.cs"]);
    }

    // A hint name is matched as a whole path segment: Menu.razor at the project root must not claim the output of
    // NavMenu.razor, whose generated file name merely ends with the same text.
    [Fact]
    public void BuildGeneratedToMarkup_DoesNotMatchAFileNameThatOnlyEndsWithTheHint()
    {
        var map = MarkupDocumentMap.BuildGeneratedToMarkup(Load(
            [("Menu.razor", [])],
            ["NavMenu_razor.g.cs", "NavMenu_razor.decl.g.cs"]));

        Assert.Empty(map);
    }

    [Theory]
    [InlineData("Counter.razor", new[] { "Components", "Pages" }, "Components/Pages/Counter_razor.g.cs", "Components/Pages/Counter_razor.decl.g.cs")]
    [InlineData("Index.cshtml", new string[0], "Index_cshtml.g.cs", "Index_cshtml.decl.g.cs")]
    public void ExpectedHintNames_AreTheComponentAndItsDeclarationFile(string name, string[] folders, string component, string declaration)
    {
        var solution = new AdhocWorkspace().CurrentSolution;
        var projectId = ProjectId.CreateNewId();
        var documentId = DocumentId.CreateNewId(projectId);
        solution = solution
            .AddProject(projectId, "Markup", "Markup", LanguageNames.CSharp)
            .AddAdditionalDocument(documentId, name, "", folders);

        Assert.Equal([component, declaration], MarkupDocumentMap.ExpectedHintNames(solution.GetAdditionalDocument(documentId)!));
    }

    private static LoadedSolution Load((string Name, string[] Folders)[] markup, string[] generatedHints)
    {
        var projectId = ProjectId.CreateNewId();
        var solution = new AdhocWorkspace().CurrentSolution
            .AddProject(ProjectInfo.Create(
                projectId, VersionStamp.Create(), "RazorLib", "RazorLib", LanguageNames.CSharp,
                compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)));
        foreach (var (name, folders) in markup)
        {
            solution = solution.AddAdditionalDocument(
                DocumentId.CreateNewId(projectId), name, "", folders,
                filePath: string.Join('/', ["/proj", .. folders, name]));
        }

        var compilation = solution.GetProject(projectId)!.GetCompilationAsync().GetAwaiter().GetResult()!
            .AddSyntaxTrees(generatedHints.Select(hint =>
                CSharpSyntaxTree.ParseText("namespace RazorLib;", path: $"{GeneratorDirectory}/{hint}")));
        var compilations = new ConcurrentDictionary<ProjectId, Compilation>();
        compilations[projectId] = compilation;
        return new LoadedSolution { Solution = solution, Compilations = compilations };
    }
}
