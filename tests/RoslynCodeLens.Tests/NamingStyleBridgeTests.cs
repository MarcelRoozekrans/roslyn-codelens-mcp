using RoslynCodeLens.Analysis;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Tests;

public class NamingStyleBridgeTests
{
    /// <summary>
    /// Every internal Roslyn member the bridge needs must resolve. A Roslyn upgrade that moves one fails here, not in
    /// a user's find_naming_violations call on a solution with naming rules.
    /// </summary>
    [Fact]
    public void Probe_ResolvesEveryRequiredMember()
    {
        Assert.Empty(NamingStyleBridge.Probe());
    }

    [Fact]
    public void Probe_CoversTheAnalyzerConstructorAndBothNamingStyleMembers()
    {
        var probed = NamingStyleBridge.ProbedMembers();

        Assert.Contains(probed, name => name.Contains("CSharpNamingStyleDiagnosticAnalyzer..ctor()", StringComparison.Ordinal));
        Assert.Contains(probed, name => name.Contains("NamingStyle.FromXElement(XElement)", StringComparison.Ordinal));
        Assert.Contains(probed, name =>
            name.Contains("NamingStyle.MakeCompliant(String)", StringComparison.Ordinal)
            && name.Contains("IEnumerable<String>", StringComparison.Ordinal));
        Assert.All(NamingStyleBridge.Probe(), missing => Assert.Contains(missing, probed));
    }

    [Fact]
    public void Resolve_WithAMissingAssembly_RecordsTheAssemblyAndTheAnalyzerConstructor()
    {
        var missing = NamingStyleBridge.ProbeWith("No.Such.Assembly", "No.Such.Analyzer", "Microsoft.CodeAnalysis.NamingStyles.NamingStyle");

        Assert.Equal(["assembly No.Such.Assembly", "No.Such.Analyzer..ctor()"], missing);
    }

    [Fact]
    public void Resolve_WithMissingTypes_RecordsEveryMemberThatDependsOnThem()
    {
        var missing = NamingStyleBridge.ProbeWith("Microsoft.CodeAnalysis.CSharp.Features", "No.Such.Analyzer", "No.Such.NamingStyle");

        Assert.Equal(
            [
                "No.Such.Analyzer",
                "No.Such.Analyzer..ctor()",
                "No.Such.NamingStyle",
                "No.Such.NamingStyle.FromXElement(XElement) returning NamingStyle",
                "No.Such.NamingStyle.MakeCompliant(String) returning IEnumerable<String>",
            ],
            missing);
    }

    [Fact]
    public void ThrowIfMissing_NamesEveryMissingMember()
    {
        NamingStyleBridge.ThrowIfMissing([]);
        var ex = Assert.Throws<McpToolException>(() => NamingStyleBridge.ThrowIfMissing(["A..ctor()", "B.M()"]));

        Assert.Equal(ToolErrorCode.Internal, ex.Code);
        Assert.Contains("A..ctor(), B.M()", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MakeCompliant_AppliesTheStylesPrefixAndCapitalization()
    {
        const string style = """<NamingStyle ID="1ecc5eb6-b5fc-49a5-a9f1-a980f3e48c92" Name="Begins with I" Prefix="I" Suffix="" WordSeparator="" CapitalizationScheme="PascalCase" />""";

        Assert.Equal("IShape", NamingStyleBridge.MakeCompliant(style, "shape"));
    }
}
