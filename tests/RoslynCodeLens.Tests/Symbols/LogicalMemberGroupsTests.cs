using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests.Symbols;

public class LogicalMemberGroupsTests
{
    [Fact]
    public void GroupLogicalTargets_TypesConnectedOnlyByALaterSymbol_ReturnsOneGroup()
    {
        // Each compilation contributes one type, so Gamma's two linked parts make the three types one target.
        const string first = "namespace Shared; public partial class Widget { }";
        const string second = "namespace Shared; public partial class Widget { public int Size; }";
        var (_, resolver) = RenameTestWorkspace.Create(
            ("Alpha", [("Shared/Widget.First.cs", first)]),
            ("Beta", [("Shared/Widget.Second.cs", second)]),
            ("Gamma", [("Shared/Widget.First.cs", first), ("Shared/Widget.Second.cs", second)]));
        var types = resolver.FindNamedTypes("Shared.Widget")
            .OrderBy(t => t.ContainingAssembly.Name, StringComparer.Ordinal)
            .ToList<ISymbol>();

        var groups = LogicalMemberGroups.GroupLogicalTargets(types, resolver);

        Assert.Equal(["Alpha", "Beta", "Gamma"], Assert.Single(groups).Select(t => t.ContainingAssembly.Name));
    }

    [Fact]
    public void GroupLogicalTargets_TwoTypesOfOneCompilationConnectedByAnother_KeepsEachType()
    {
        // The second linked file compiles into B in Alpha and into A in Beta. Beta's A.Widget shares a part with each of
        // Alpha's types; that does not make Alpha's two types one target.
        const string first = "namespace A { public partial class Widget { } }";
        const string second = "#if BETA\nnamespace A\n#else\nnamespace B\n#endif\n{ public partial class Widget { } }";
        var (_, resolver) = RenameTestWorkspace.WithPreprocessorSymbols(
            RenameTestWorkspace.Create(
                ("Alpha", [("Shared/Widget.First.cs", first), ("Shared/Widget.Second.cs", second)]),
                ("Beta", [("Shared/Widget.First.cs", first), ("Shared/Widget.Second.cs", second)])),
            "Beta", "BETA");
        var types = resolver.FindSymbols("Widget")
            .OrderBy(t => t.ContainingAssembly.Name, StringComparer.Ordinal)
            .ThenBy(t => t.ToDisplayString(), StringComparer.Ordinal)
            .ToList();

        var groups = LogicalMemberGroups.GroupLogicalTargets(types, resolver);

        Assert.Equal(["Alpha A.Widget", "Alpha B.Widget", "Beta A.Widget"],
            groups.Select(g => string.Join(", ", g.Select(t => $"{t.ContainingAssembly.Name} {t.ToDisplayString()}"))));
    }

    [Theory]
    [InlineData("net8.0")]
    [InlineData("net10.0")]
    public void GroupLogicalTargets_TwoTypesOfOneTargetFrameworkConnectedByAnother_KeepsEachType(string splitFramework)
    {
        // The second file compiles into B for splitFramework and into A for the other target framework, whose A.Widget shares
        // a part with each type of splitFramework. The resolver keeps one instance per type and assembly name, so the order of
        // the compilations decides which target framework's A.Widget it finds; neither may make A.Widget and B.Widget one target.
        const string first = "namespace A { public partial class Widget { } }";
        const string second = "#if SPLIT\nnamespace B\n#else\nnamespace A\n#endif\n{ public partial class Widget { } }";
        var (_, resolver) = RenameTestWorkspace.CreateMultiTargeted(
            "Alpha",
            [("net8.0", splitFramework == "net8.0" ? ["SPLIT"] : []), ("net10.0", splitFramework == "net10.0" ? ["SPLIT"] : [])],
            ("Alpha/Widget.First.cs", first), ("Alpha/Widget.Second.cs", second));
        var types = resolver.FindSymbols("Widget").OrderBy(t => t.ToDisplayString(), StringComparer.Ordinal).ToList();

        var groups = LogicalMemberGroups.GroupLogicalTargets(types, resolver);

        Assert.Equal(["A.Widget", "B.Widget"], groups.Select(g => string.Join(", ", g.Select(t => t.ToDisplayString()))));
    }

    [Fact]
    public void GroupLogicalTargets_TypeInADifferentNamespacePerTargetFramework_ReturnsOneGroup()
    {
        // Each target framework compiles the one declaration into its own namespace, so A.Widget and B.Widget are one target.
        const string source = "#if SPLIT\nnamespace B\n#else\nnamespace A\n#endif\n{ public partial class Widget { } }";
        var (_, resolver) = RenameTestWorkspace.CreateMultiTargeted(
            "Alpha", [("net8.0", ["SPLIT"]), ("net10.0", [])], ("Alpha/Widget.cs", source));
        var types = resolver.FindSymbols("Widget").OrderBy(t => t.ToDisplayString(), StringComparer.Ordinal).ToList();

        var groups = LogicalMemberGroups.GroupLogicalTargets(types, resolver);

        Assert.Equal(["A.Widget", "B.Widget"], Assert.Single(groups).Select(t => t.ToDisplayString()));
    }

    [Fact]
    public void DistinctDeclarations_PartsConnectedOnlyByALaterSymbol_ReturnsOneSymbol()
    {
        // Alpha compiles only the first linked part and Beta only the second. Gamma compiles both and is the only symbol
        // that connects them, so all three are one declaration even though Alpha and Beta share no part.
        const string first = "namespace Shared; public partial class Widget { }";
        const string second = "namespace Shared; public partial class Widget { public int Size; }";
        var (_, resolver) = RenameTestWorkspace.Create(
            ("Alpha", [("Shared/Widget.First.cs", first)]),
            ("Beta", [("Shared/Widget.Second.cs", second)]),
            ("Gamma", [("Shared/Widget.First.cs", first), ("Shared/Widget.Second.cs", second)]));
        var types = resolver.FindNamedTypes("Shared.Widget")
            .OrderBy(t => t.ContainingAssembly.Name, StringComparer.Ordinal)
            .ToList<ISymbol>();

        var distinct = LogicalMemberGroups.DistinctDeclarations(types, resolver);

        Assert.Equal(["Alpha", "Beta", "Gamma"], types.Select(t => t.ContainingAssembly.Name));
        Assert.Equal("Alpha", Assert.Single(distinct).ContainingAssembly.Name);
    }

    [Fact]
    public void DistinctDeclarations_TwoSymbolsOfOneCompilationConnectedByAnother_ReturnsBoth()
    {
        // Input is int in Alpha and string in Beta. Beta's single Run(string) has both linked parts, so it shares a declaration
        // with each of Alpha's two overloads; that does not make Alpha's overloads one declaration.
        const string shared = "namespace Demo; public partial class Helper { public partial void Run(Input value); public partial void Run(string value) { } }";
        var (_, resolver) = RenameTestWorkspace.Create(
            ("Alpha", [("Shared.cs", shared), ("Alpha.cs", "global using Input = System.Int32; namespace Demo; "
                + "public partial class Helper { public partial void Run(int value) { } public partial void Run(string value); }")]),
            ("Beta", [("Shared.cs", shared), ("Beta.cs", "global using Input = System.String;")]));
        var members = resolver.FindSymbols("Demo.Helper.Run")
            .OrderBy(m => m.ContainingAssembly.Name, StringComparer.Ordinal)
            .ThenBy(m => m.ToDisplayString(), StringComparer.Ordinal)
            .ToList();

        var distinct = LogicalMemberGroups.DistinctDeclarations(members, resolver);

        Assert.Equal(["Alpha Demo.Helper.Run(int)", "Alpha Demo.Helper.Run(string)", "Beta Demo.Helper.Run(string)"],
            members.Select(m => $"{m.ContainingAssembly.Name} {m.ToDisplayString()}"));
        Assert.Equal(["Alpha Demo.Helper.Run(int)", "Alpha Demo.Helper.Run(string)"],
            distinct.Select(m => $"{m.ContainingAssembly.Name} {m.ToDisplayString()}"));
    }

    /// <summary>
    /// A generated document is no project document: the compilations of a multi-targeted project generate it once each,
    /// but another project can generate the same path and span without sharing the declaration.
    /// </summary>
    /// <param name="secondAssembly">The assembly name of the second compilation.</param>
    /// <param name="expected">The assemblies of the distinct declarations.</param>
    [Theory]
    [InlineData("Alpha", new[] { "Alpha" })]
    [InlineData("Beta", new[] { "Alpha", "Beta" })]
    public void DistinctDeclarations_GeneratedMemberInTwoCompilations_IsOneDeclarationPerAssembly(
        string secondAssembly, string[] expected)
    {
        var (resolver, members) = TwoCompilationsWithGeneratedMember("Alpha", secondAssembly);

        var distinct = LogicalMemberGroups.DistinctDeclarations(members, resolver);

        Assert.Equal(2, members.Count);
        Assert.Equal(expected, distinct.Select(m => m.ContainingAssembly.Name));
    }

    // Two independent projects with the same document, and a generated tree added to each compilation as a source
    // generator would add it: same assembly name for the target frameworks of one project, different names otherwise.
    // Returns the generated member of each compilation, in project order.
    private static (SymbolResolver Resolver, List<ISymbol> Members) TwoCompilationsWithGeneratedMember(
        string firstAssembly, string secondAssembly)
    {
        var solution = new AdhocWorkspace().CurrentSolution;
        var compilations = new ConcurrentDictionary<ProjectId, Compilation>();
        var members = new List<ISymbol>();
        foreach (var (assembly, index) in new[] { firstAssembly, secondAssembly }.Select((a, i) => (a, i)))
        {
            var id = ProjectId.CreateNewId();
            solution = solution
                .AddProject(ProjectInfo.Create(
                        id, VersionStamp.Create(), $"{assembly}{index}", assembly, LanguageNames.CSharp,
                        compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
                    .WithMetadataReferences([MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]))
                .AddDocument(
                    DocumentId.CreateNewId(id), "Helper.cs", "namespace Duplicate; public partial class Helper { }",
                    filePath: $"{assembly}/Helper.cs");
            compilations[id] = solution.GetProject(id)!.GetCompilationAsync().GetAwaiter().GetResult()!
                .AddSyntaxTrees(CSharpSyntaxTree.ParseText(
                    "namespace Duplicate; partial class Helper { public int Generated() => 1; }",
                    path: "Gen/Gen.Generator/Helper.g.cs"));
            members.Add(compilations[id].GetTypeByMetadataName("Duplicate.Helper")!.GetMembers("Generated").Single());
        }

        return (new SymbolResolver(new LoadedSolution { Solution = solution, Compilations = compilations }), members);
    }
}