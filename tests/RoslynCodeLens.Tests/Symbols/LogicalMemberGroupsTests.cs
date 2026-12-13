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

    // LinkedInstanceIndex answers the lookups of find_unused_symbols, which LinkedInstances answers for change_signature.
    // They must find the same instances, so every type and member of each workspace, and the copies of each in the other
    // target frameworks, is asked of one shared index, whose caches must not change an answer.
    [Fact]
    public void LinkedInstanceIndex_PartsThatConnectOnlyThroughAThirdProject_FindsTheInstancesOfLinkedInstances()
    {
        const string first = "namespace Shared; public partial class Widget { public int Size; public void Grow() { } }";
        const string second = "namespace Shared; public partial class Widget { public int Weight { get; set; } public void Grow(int by) { } }";
        var (_, resolver) = RenameTestWorkspace.Create(
            ("Alpha", [("Shared/Widget.First.cs", first)]),
            ("Beta", [("Shared/Widget.Second.cs", second)]),
            ("Gamma", [("Shared/Widget.First.cs", first), ("Shared/Widget.Second.cs", second)]));

        AssertIndexFindsTheInstancesOfLinkedInstances(resolver, linkedSymbolCount: 3);
    }

    [Fact]
    public void LinkedInstanceIndex_DeclarationsInAnotherNamespaceInOneProject_FindsTheInstancesOfLinkedInstances()
    {
        const string first = "namespace A { public partial class Widget { public int Size; } }";
        const string second = "#if BETA\nnamespace A\n#else\nnamespace B\n#endif\n{ public partial class Widget { public void Grow() { } } }";
        var (_, resolver) = RenameTestWorkspace.WithPreprocessorSymbols(
            RenameTestWorkspace.Create(
                ("Alpha", [("Shared/Widget.First.cs", first), ("Shared/Widget.Second.cs", second)]),
                ("Beta", [("Shared/Widget.First.cs", first), ("Shared/Widget.Second.cs", second)])),
            "Beta", "BETA");

        AssertIndexFindsTheInstancesOfLinkedInstances(resolver, linkedSymbolCount: 3);
    }

    [Fact]
    public void LinkedInstanceIndex_TargetFrameworksOfOneProjectLinkedIntoAnother_FindsTheInstancesOfLinkedInstances()
    {
        const string source = """
            namespace Shared;
            public partial class Widget
            {
                public int Size;
            #if NET10
                public void OnlyNet10() { }
            #endif
                public partial void Hook();
            }
            """;
        const string implementation = "namespace Shared; public partial class Widget { public partial void Hook() { } }";
        // Lib's target frameworks share an assembly name, and App compiles the same files.
        (string, string)[] files = [("Shared/Widget.cs", source), ("Shared/Widget.Hook.cs", implementation)];
        var (_, resolver) = RenameTestWorkspace.CreateCompilations(
            ("Lib(net8.0)", "Lib", [], files),
            ("Lib(net10.0)", "Lib", ["NET10"], files),
            ("App", "App", [], files));

        AssertIndexFindsTheInstancesOfLinkedInstances(resolver, linkedSymbolCount: 3);
    }

    [Fact]
    public void LinkedInstanceIndex_GeneratedDeclarationsWithTheSamePath_FindsTheInstancesOfLinkedInstances()
    {
        var (_, resolver) = RenameTestWorkspace.WithGeneratedTree(
            RenameTestWorkspace.CreateCompilations(
                ("Alpha", "Alpha", [], [("/src/Alpha/Helper.cs", "namespace Gen { public partial class Helper { } }")]),
                ("Beta", "Beta", [], [("/src/Beta/Helper.cs", "namespace Gen { public partial class Helper { } }")])),
            "/src/obj/Gen/Gen.Generator/Helper.g.cs", "namespace Gen { public partial class Helper { public int Generated() => 1; } }");

        AssertIndexFindsTheInstancesOfLinkedInstances(resolver, linkedSymbolCount: 0);
    }

    [Fact]
    public void LinkedInstanceIndex_ManyProjectsLinkingOneFile_FindsTheInstancesOfLinkedInstances()
    {
        const string source = "namespace Shared; public class Widget { public int Size; public void Grow() { } }";
        var (_, resolver) = RenameTestWorkspace.CreateCompilations(Enumerable.Range(0, 30)
            .Select(i => ($"P{i}", $"P{i}", Array.Empty<string>(), new[] { ("Shared/Widget.cs", source) }))
            .ToArray());

        AssertIndexFindsTheInstancesOfLinkedInstances(resolver, linkedSymbolCount: 30);
    }

    // The signature comparer treats two overloads whose parameter types share a full name but come from different assemblies
    // as one method, which C# allows only through extern aliases. The copy of the first overload in the other target
    // framework then matches both overloads when looked up in the other direction, so copies are not transitive: the
    // second overload is no instance of the first, and a copy that is already an instance must not bring it in.
    [Fact]
    public void LinkedInstanceIndex_CopyThatMatchesAnUnrelatedOverloadInTheOtherFramework_FindsTheInstancesOfLinkedInstances()
    {
        var (resolver, libA, libB) = ExternAliasedOverloadsWorkspace();

        // The premise: the copy in Lib(b) matches both overloads of Lib(a), and the second is no instance of the first.
        var comparer = SymbolEqualityComparer.Default;
        var overloads = libA.GetTypeByMetadataName("Host")!.GetMembers("Run");
        Assert.Equal(2, overloads.Length);
        var copy = libB.GetTypeByMetadataName("Host")!.GetMembers("Run").Single();
        Assert.Equal(2, resolver.GetTargetFrameworkCopies(copy).Count);
        Assert.Contains(overloads[0], LogicalMemberGroups.LinkedInstances(copy, resolver), comparer);
        Assert.Contains(overloads[1], LogicalMemberGroups.LinkedInstances(copy, resolver), comparer);
        Assert.Contains(copy, LogicalMemberGroups.LinkedInstances(overloads[0], resolver), comparer);
        Assert.DoesNotContain(overloads[1], LogicalMemberGroups.LinkedInstances(overloads[0], resolver), comparer);

        AssertIndexFindsTheInstancesOfLinkedInstances(resolver, linkedSymbolCount: 1);
    }

    // Lib(a) declares two overloads of Run whose parameter types are N.T of two different assemblies, which only extern
    // aliases allow, the second marked CompilerGenerated. Lib(b), the other target framework, declares only the first.
    private static (SymbolResolver Resolver, Compilation LibA, Compilation LibB) ExternAliasedOverloadsWorkspace()
    {
        const string library = "namespace N { public class T { } }";
        const string both = """
            extern alias r1;
            extern alias r2;
            public class Host
            {
                public void Run(r1::N.T x) { }
                [System.Runtime.CompilerServices.CompilerGenerated]
                public void Run(r2::N.T x) { }
            }
            """;
        const string onlyFirst = """
            extern alias r1;
            public class Host
            {
                public void Run(r1::N.T x) { }
            }
            """;
        var solution = new AdhocWorkspace().CurrentSolution;
        var compilations = new ConcurrentDictionary<ProjectId, Compilation>();
        var ids = new Dictionary<string, ProjectId>();
        foreach (var (name, assembly, source, references) in new (string, string, string, (string Project, string Alias)[])[]
        {
            ("R1", "R1", library, []),
            ("R2", "R2", library, []),
            ("Lib(a)", "Lib", both, [("R1", "r1"), ("R2", "r2")]),
            ("Lib(b)", "Lib", onlyFirst, [("R1", "r1")]),
        })
        {
            var id = ids[name] = ProjectId.CreateNewId();
            solution = solution
                .AddProject(ProjectInfo.Create(
                        id, VersionStamp.Create(), name, assembly, LanguageNames.CSharp,
                        compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
                        projectReferences: references.Select(r => new ProjectReference(ids[r.Project], [r.Alias])))
                    .WithMetadataReferences([MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]))
                .AddDocument(DocumentId.CreateNewId(id), $"{name}.cs", source, filePath: $"/src/{name}.cs");
        }

        foreach (var id in ids.Values)
        {
            var compilation = solution.GetProject(id)!.GetCompilationAsync().GetAwaiter().GetResult()!;
            Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
            compilations[id] = compilation;
        }

        return (new SymbolResolver(new LoadedSolution { Solution = solution, Compilations = compilations }),
            compilations[ids["Lib(a)"]], compilations[ids["Lib(b)"]]);
    }

    // The test would pass on a workspace where nothing is linked, so linkedSymbolCount names how many symbols must have
    // more than one instance.
    private static void AssertIndexFindsTheInstancesOfLinkedInstances(SymbolResolver resolver, int linkedSymbolCount)
    {
        var index = new LogicalMemberGroups.LinkedInstanceIndex(resolver);
        var comparer = SymbolEqualityComparer.Default;
        // Types of the referenced assemblies have no declaration to share, so they would only repeat the case of a symbol
        // without keys, once per member of the framework.
        var asked = resolver.AllTypes
            .SelectMany(Walk)
            .Where(s => s.DeclaringSyntaxReferences.Length > 0 || s.IsImplicitlyDeclared && s.ContainingType?.DeclaringSyntaxReferences.Length > 0)
            .Concat(resolver.AllTypes.Where(t => t.DeclaringSyntaxReferences.Length == 0).Take(3))
            .SelectMany(s => resolver.GetTargetFrameworkCopies(s).Prepend(s))
            .ToList();
        var linked = 0;

        // Two passes over the same index: an answer must not depend on what an earlier question cached.
        for (var pass = 0; pass < 2; pass++)
        {
            foreach (var symbol in asked)
            {
                var expected = LogicalMemberGroups.LinkedInstances(symbol, resolver).ToHashSet(comparer);
                var actual = index.Instances(symbol);

                Assert.True(comparer.Equals(symbol, actual[0]), $"{symbol.ToDisplayString()} does not come first");
                Assert.True(
                    expected.SetEquals(actual) && actual.Count == expected.Count,
                    $"{symbol.ToDisplayString()} in {symbol.ContainingAssembly.Name}: expected {expected.Count} instances, found {actual.Count}");
                if (pass == 0 && actual.Count > 1)
                    linked++;
            }
        }

        Assert.NotEmpty(asked);
        Assert.True(linked >= linkedSymbolCount, $"only {linked} symbols have more than one instance");
    }

    private static IEnumerable<ISymbol> Walk(INamedTypeSymbol type)
        => type.GetMembers().SelectMany(m => m is INamedTypeSymbol nested ? Walk(nested) : [m]).Prepend(type);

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