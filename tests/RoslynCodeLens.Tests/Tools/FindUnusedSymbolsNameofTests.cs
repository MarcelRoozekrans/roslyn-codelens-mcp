using RoslynCodeLens.Tools;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests.Tools;

[Collection("TestSolution")]
public class FindUnusedSymbolsNameofTests(TestSolutionFixture fixture)
{
    [Theory]
    [InlineData("TestLib.NameofSamples.NamedOnlyByNameof")]
    [InlineData("TestLib.NameofSamples.OverloadNamedOnlyByNameof")]
    [InlineData("TestLib.NameofSamples.GenericNamedOnlyByNameof")]
    [InlineData("TestLib.NameofSamples.PropertyNamedOnlyByNameof")]
    public void MemberNamedOnlyByNameof_IsNotReported(string symbolName)
    {
        var (items, _) = FindUnusedSymbolsLogic.Execute(fixture.Loaded, fixture.Resolver, "TestLib", false);

        Assert.DoesNotContain(items, i => string.Equals(i.SymbolName, symbolName, StringComparison.Ordinal));
    }

    [Fact]
    public void MemberNeverNamed_IsStillReported()
    {
        var (items, _) = FindUnusedSymbolsLogic.Execute(fixture.Loaded, fixture.Resolver, "TestLib", false);

        Assert.Contains(items, i => string.Equals(i.SymbolName, "TestLib.NameofSamples.NeverNamed", StringComparison.Ordinal));
    }
}
