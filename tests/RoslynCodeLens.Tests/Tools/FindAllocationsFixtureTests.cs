using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tests.Fixtures;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests.Tools;

/// <summary>Issue 618: a file glob is matched against the path relative to the solution folder.</summary>
[Collection("TestSolution")]
public class FindAllocationsFixtureTests(TestSolutionFixture fixture)
{
    private FindAllocationsResult Run(string scope)
        => FindAllocationsLogic.Execute(
            fixture.Loaded, fixture.Resolver, new FindAllocationsOptions(null, scope, null, false, 5, true, 500))!;

    [Fact]
    public void Scope_GlobRelativeToTheSolutionFolder()
    {
        var result = Run("TestLib2/*.cs");
        Assert.NotEmpty(result.Roots);
        Assert.All(result.Sites, s => Assert.Contains("/TestLib2/", s.FilePath.Replace('\\', '/'), StringComparison.Ordinal));
    }

    [Fact]
    public void Scope_GlobThatMatchesNoFile()
        => Assert.Empty(Run("NoSuchProject/*.cs").Roots);
}
