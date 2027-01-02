using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tests.Fixtures;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests.Symbols;

/// <summary>
/// Two <c>file</c> types with one name are two types when their files differ (#888). The target frameworks of a project
/// have one type when they compile the same file, or each a file of its own with the same file name, as generated files are.
/// When that leaves a choice, all of them are listed.
/// </summary>
public class FileLocalTypesTests
{
    private const string Marker = "[System.AttributeUsage(System.AttributeTargets.All)] public class XAttribute : System.Attribute { }";

    private static (LoadedSolution Loaded, SymbolResolver Resolver) Project(params (string FilePath, string Source)[] files)
        => RenameTestWorkspace.CreateCompilations(("Demo", "Demo", [], files));

    /// <summary>Demo with one compilation per given framework, each with its own files.</summary>
    private static (LoadedSolution Loaded, SymbolResolver Resolver) Frameworks(
        params (string Framework, (string FilePath, string Source)[] Files)[] frameworks)
        => RenameTestWorkspace.CreateCompilations(
            [.. frameworks.Select(f => ($"Demo({f.Framework})", "Demo", Array.Empty<string>(), f.Files))]);

    private static IEnumerable<string> Files(IEnumerable<INamedTypeSymbol> types)
        => types.Select(t => t.Locations[0].SourceTree!.FilePath).Order(StringComparer.Ordinal);

    private static bool Named(INamedTypeSymbol type, string name) => string.Equals(type.Name, name, StringComparison.Ordinal);

    private static IEnumerable<string> MemberNames(SymbolResolver resolver, INamedTypeSymbol type)
        => resolver.GetMembersOfAllInstances(type).Where(m => !m.IsImplicitlyDeclared).Select(m => m.Name).Order(StringComparer.Ordinal);

    [Fact]
    public void AllTypes_SameNameInTwoFiles_HasBoth()
    {
        var (_, resolver) = Project(
            ("Demo/a.cs", "file class F { public void OnlyA() { } public class N { } }"),
            ("Demo/b.cs", "file class F { public void OnlyB() { } public class N { } }"),
            // The metadata name shows only the file name, next to a hash of the path.
            ("Demo/sub/a.cs", "file class F { }"));

        Assert.Equal(["Demo/a.cs", "Demo/b.cs", "Demo/sub/a.cs"], Files(resolver.AllTypes.Where(t => Named(t, "F"))));
        Assert.Equal(["Demo/a.cs", "Demo/b.cs"], Files(resolver.AllTypes.Where(t => Named(t, "N"))));
        Assert.Equal(3, resolver.FindNamedTypes("F").Count);
    }

    // A source generator can declare the same name in each of its files, and one hash for all of them makes every lookup in
    // the index compare them one by one.
    [Fact]
    public void TypeComparer_SameNameInTwoFiles_HashesDiffer()
    {
        var (_, resolver) = Project(("Demo/a.cs", "file class F { }"), ("Demo/b.cs", "file class F { }"));

        Assert.Equal(2, resolver.AllTypes.Where(t => Named(t, "F")).Select(resolver.TypeComparer.GetHashCode).Distinct().Count());
    }

    [Fact]
    public void AllTypes_FileLocalAndOrdinaryTypeOfOneName_HasBoth()
    {
        var (_, resolver) = Project(("Demo/a.cs", "file class F { }"), ("Demo/b.cs", "class F { }"));

        Assert.Equal(["Demo/a.cs", "Demo/b.cs"], Files(resolver.AllTypes.Where(t => Named(t, "F"))));
    }

    [Fact]
    public void FindAttributeUsages_SameNameInTwoFiles_ReportsBothTypesAndTheirMembers()
    {
        var (loaded, resolver) = Project(
            ("Demo/x.cs", Marker),
            ("Demo/a.cs", "[X] file class F { public void OnlyA() { } }"),
            ("Demo/b.cs", "[X] file class F { [X] public void OnlyB() { } }"));

        var usages = FindAttributeUsagesLogic.Execute(loaded, resolver, new MetadataSymbolResolver(loaded, resolver), "X");

        Assert.Equal(["Demo/a.cs", "Demo/b.cs", "Demo/b.cs"], usages.Select(u => u.File).Order(StringComparer.Ordinal));
    }

    // A use of one of them is not a use of the other.
    [Fact]
    public void FindUnusedSymbols_SameNameInTwoFiles_ReportsTheUnusedOne()
    {
        var (loaded, resolver) = Project(
            ("Demo/a.cs", "file class F { } public class User { public object Make() => new F(); }"),
            ("Demo/b.cs", "file class F { }"));

        var (items, _) = FindUnusedSymbolsLogic.Execute(loaded, resolver, null, includeInternal: true);

        Assert.Equal("Demo/b.cs", Assert.Single(items, i => string.Equals(i.SymbolName, "F", StringComparison.Ordinal)).File);
    }

    [Theory]
    [InlineData("Demo/a.cs", "Demo/a.cs")]
    [InlineData("Demo/obj/net10.0/X.g.cs", "Demo/obj/net48/X.g.cs")]
    public void AllTypes_FrameworksWithOneFileName_AreOneTypeWithTheMembersOfBoth(string net10File, string net48File)
    {
        var (_, resolver) = Frameworks(
            ("net10.0", [(net10File, "file class F { public void Only10() { } public class N { public void In10() { } } }")]),
            ("net48", [(net48File, "file class F { public void Only48() { } public class N { public void In48() { } } }")]));

        var type = Assert.Single(resolver.AllTypes, t => Named(t, "F"));
        Assert.Equal(["N", "Only10", "Only48"], MemberNames(resolver, type).Distinct(StringComparer.Ordinal));
        Assert.Equal(2, resolver.InstancesOfEveryFramework(type).Count);
        Assert.Equal(2, resolver.GetCompilationAssemblies(type).Count);

        var nested = Assert.Single(resolver.AllTypes, t => Named(t, "N"));
        Assert.Equal(["In10", "In48"], MemberNames(resolver, nested));
        Assert.Equal(2, resolver.GetCompilationAssemblies(nested.GetMembers("In10")[0].ContainingType).Count);
    }

    // The tool looks the type up in the caller's compilation, which has it under another metadata name.
    [Theory]
    [InlineData("Demo(net10.0)")]
    [InlineData("Demo(net48)")]
    public void GetInstantiationOptions_GeneratedFilePerFramework_IsAccessibleInBoth(string fromProject)
    {
        var (loaded, resolver) = Frameworks(
            ("net10.0", [("Demo/obj/net10.0/X.g.cs", "file class F { public F() { } }")]),
            ("net48", [("Demo/obj/net48/X.g.cs", "file class F { public F() { } }")]));

        var options = GetInstantiationOptionsLogic.Execute(loaded, resolver, "F", fromProject);

        Assert.True(Assert.Single(options.Constructors).Accessible);
    }

    // The compilations are keyed by ids that are new on every load, so one load proves nothing about their order.
    [Fact]
    public void GetExtensionMethods_SeveralFrameworks_AnswersForTheFirstOnEveryLoad()
    {
        for (var load = 0; load < 10; load++)
        {
            var (loaded, resolver) = Frameworks(
                ("net48", [("Demo/f.cs", "public class F { }"), ("Demo/E.net48.cs", "public static class E { public static void Only48(this F f) { } }")]),
                ("net10.0", [("Demo/f.cs", "public class F { }"), ("Demo/E.net10.cs", "public static class E { public static void Only10(this F f) { } }")]));

            var extensions = GetExtensionMethodsLogic.Execute(
                loaded, resolver, new MetadataSymbolResolver(loaded, resolver), "F", nameFilter: "Only");

            Assert.Equal("Only10", Assert.Single(extensions).Name);
        }
    }

    [Fact]
    public void AllTypes_FrameworksWithDifferentFileNames_HasBoth()
    {
        var (_, resolver) = Frameworks(
            ("net10.0", [("Demo/Impl.net10.cs", "file class F { }")]),
            ("net48", [("Demo/Impl.net48.cs", "file class F { }")]));

        Assert.Equal(["Demo/Impl.net10.cs", "Demo/Impl.net48.cs"], Files(resolver.AllTypes.Where(t => Named(t, "F"))));
    }

    // The metadata name has "a_b" for each of these.
    [Fact]
    public void AllTypes_FileNamesThatLookAlikeInMetadata_HasBoth()
    {
        var (_, resolver) = Frameworks(
            ("net10.0", [("Demo/net10/a-b.cs", "file class F { }")]), ("net48", [("Demo/net48/a_b.cs", "file class F { }")]));

        Assert.Equal(["Demo/net10/a-b.cs", "Demo/net48/a_b.cs"], Files(resolver.AllTypes.Where(t => Named(t, "F"))));
    }

    // The two look-alikes are each shared by name, not by the name that metadata has for both.
    [Fact]
    public void AllTypes_LookAlikeFileNamesInEachFramework_MatchByTheirOwnName()
    {
        var (_, resolver) = Frameworks(
            ("net10.0", [("Demo/net10/a-b.cs", "file class F { }"), ("Demo/net10/a_b.cs", "file class F { }")]),
            ("net48", [("Demo/net48/a-b.cs", "file class F { }"), ("Demo/net48/a_b.cs", "file class F { }")]));

        var types = resolver.AllTypes.Where(t => Named(t, "F")).ToList();
        Assert.Equal(["Demo/net10/a-b.cs", "Demo/net10/a_b.cs"], Files(types));
        Assert.All(types, t => Assert.Single(
            resolver.InstancesOfEveryFramework(t).Select(i => Path.GetFileName(i.Locations[0].SourceTree!.FilePath)).Distinct(StringComparer.Ordinal)));
    }

    // With a third framework it is unclear whether its type goes with the shared one or with the other two.
    [Fact]
    public void AllTypes_FrameworkWithoutTheSharedFile_LeavesThemApart()
    {
        var (_, resolver) = Frameworks(
            ("net10.0", [("Demo/a.cs", "file class F { }"), ("Demo/net10/a.cs", "file class F { }")]),
            ("net48", [("Demo/a.cs", "file class F { }"), ("Demo/net48/a.cs", "file class F { }")]),
            ("net9.0", [("Demo/net9/a.cs", "file class F { }")]));

        Assert.Equal(4, resolver.AllTypes.Count(t => Named(t, "F")));
    }

    [Fact]
    public void GetInstantiationOptions_SameNameInTwoFiles_HasNoFactoryOfTheOther()
    {
        var (loaded, resolver) = Project(
            ("Demo/a.cs", "file class F { public static F MakeA() => new(); public class N { public static N MakeNestedA() => new(); } }"),
            ("Demo/b.cs", "file class F { public static F MakeB() => new(); public class N { public static N MakeNestedB() => new(); } }"));

        Assert.Contains("MakeA", Assert.Single(
            GetInstantiationOptionsLogic.Execute(loaded, resolver, "F", fromProject: null).Factories).Signature, StringComparison.Ordinal);
        Assert.Contains("MakeNestedA", Assert.Single(
            GetInstantiationOptionsLogic.Execute(loaded, resolver, "F.N", fromProject: null).Factories).Signature, StringComparison.Ordinal);
    }

    [Fact]
    public void GetInstantiationOptions_SameNameInTwoFiles_HasNoRegistrationOfTheOther()
    {
        const string Container = """
            namespace Microsoft.Extensions.DependencyInjection;
            public interface IServiceCollection { }
            public static class Services { public static void AddSingleton<T>(this IServiceCollection s) { } }
            """;
        static string Registers(string setup) => $$"""
            using Microsoft.Extensions.DependencyInjection;
            file class F { }
            public static class {{setup}} { public static void Run(IServiceCollection s) => s.AddSingleton<F>(); }
            """;
        IReadOnlyList<DiRegistration> Registrations(string first)
        {
            var (loaded, resolver) = Project(("Demo/a.cs", first), ("Demo/b.cs", Registers("B")), ("Demo/c.cs", Container));
            return GetInstantiationOptionsLogic.Execute(loaded, resolver, "F", fromProject: null).DiRegistrations;
        }

        Assert.Empty(Registrations("file class F { }"));
        Assert.Equal("Demo/a.cs", Assert.Single(Registrations(Registers("A"))).File);
    }

    [Theory]
    [InlineData("F")]
    [InlineData("F.Run")]
    public void RenameSymbol_SameNameInTwoFiles_NamesTheFileOfEachCandidate(string symbol)
    {
        var (_, resolver) = Project(
            ("Demo/a.cs", "file class F { public void Run() { } }"), ("Demo/b.cs", "file class F { public void Run() { } }"));

        var error = Assert.Throws<McpToolException>(() => RenameSymbolLogic.ResolveSingleTarget(resolver, symbol));

        Assert.Contains("(project Demo, file Demo/a.cs)", error.Message, StringComparison.Ordinal);
        Assert.Contains("(project Demo, file Demo/b.cs)", error.Message, StringComparison.Ordinal);
    }

    // The shared file matches itself, which leaves one type per framework.
    [Fact]
    public void AllTypes_SharedFileNextToAFilePerFramework_KeepsThemApart()
    {
        var (_, resolver) = Frameworks(
            ("net10.0", [("Demo/a.cs", "file class F { }"), ("Demo/net10/a.cs", "file class F { public void Only10() { } }")]),
            ("net48", [("Demo/a.cs", "file class F { }"), ("Demo/net48/a.cs", "file class F { public void Only48() { } }")]));

        var types = resolver.AllTypes.Where(t => Named(t, "F")).ToList();
        Assert.Equal(["Demo/a.cs", "Demo/net10/a.cs"], Files(types));
        Assert.All(types, t => Assert.Equal(2, resolver.InstancesOfEveryFramework(t).Count));
        Assert.Equal(["Only10", "Only48"], MemberNames(resolver, types.Single(t => !t.GetMembers("Only10").IsEmpty)));
    }

    // One framework has a file instead of the one that the others share.
    [Fact]
    public void AllTypes_FileOfOneFrameworkInsteadOfTheSharedOne_IsOneType()
    {
        var (_, resolver) = Frameworks(
            ("net10.0", [("Demo/a.cs", "file class F { }")]),
            ("net48", [("Demo/net48/a.cs", "file class F { }")]),
            ("net9.0", [("Demo/a.cs", "file class F { }")]));

        Assert.Equal(3, resolver.InstancesOfEveryFramework(Assert.Single(resolver.AllTypes, t => Named(t, "F"))).Count);
    }

    [Fact]
    public void AllTypes_FrameworkWithTwoCandidates_HasAll()
    {
        var (_, resolver) = Frameworks(
            ("net10.0", [("Demo/net10/one/a.cs", "file class F { }"), ("Demo/net10/two/a.cs", "file class F { }")]),
            ("net48", [("Demo/net48/a.cs", "file class F { }")]));

        Assert.Equal(3, resolver.AllTypes.Count(t => Named(t, "F")));
    }

    [Fact]
    public void AllTypes_SameFileNameInDifferentNamespacesOrArities_AreNotMixedUp()
    {
        var (_, resolver) = Frameworks(
            ("net10.0", [("Demo/net10/a.cs", "file class F { } file class F<T> { } namespace N { file class F { } }")]),
            ("net48", [("Demo/net48/a.cs", "file class F { } file class F<T> { } namespace N { file class F { } }")]));

        var types = resolver.AllTypes.Where(t => Named(t, "F")).ToList();
        Assert.Equal(["F", "F<T>", "N.F"], types.Select(t => t.ToDisplayString()).Order(StringComparer.Ordinal));
        Assert.All(types, t => Assert.All(
            resolver.InstancesOfEveryFramework(t), i => Assert.Equal(t.ToDisplayString(), i.ToDisplayString())));
    }

    // A compiled copy can have been built elsewhere, so with another path. IsFileLocal is false for a compiled type.
    [Theory]
    [InlineData("Demo/a.cs")]
    [InlineData("/_/Demo/a.cs")]
    public void AllTypes_CompiledCopyOfAProject_IsTheProjectsType(string builtFrom)
    {
        var (loaded, _) = RenameTestWorkspace.CreateCompilations(
            ("Demo", "Demo", [], [("Demo/a.cs", "file class F { }")]), ("User", "User", [], [("User/u.cs", "class U { }")]));
        var user = loaded.Solution.Projects.Single(p => string.Equals(p.Name, "User", StringComparison.Ordinal)).Id;
        var withCopy = WithReferences(loaded, (user, Compiled("Demo", builtFrom)));

        var type = Assert.Single(new SymbolResolver(withCopy).AllTypes, t => Named(t, "F"));
        Assert.Equal("Demo/a.cs", type.Locations[0].SourceTree?.FilePath);
    }

    // A package has a build per target framework, whose generated files have other paths.
    [Theory]
    [InlineData("/_/obj/net10.0/X.g.cs", "/_/obj/net48/X.g.cs", 1)]
    [InlineData("/_/A.cs", "/_/B.cs", 2)]
    public void AllTypes_TwoBuildsOfAReferencedAssembly_FollowTheSameRule(string net10File, string net48File, int expected)
    {
        var (loaded, _) = Frameworks(("net10.0", [("Demo/a.cs", "class A { }")]), ("net48", [("Demo/a.cs", "class A { }")]));
        var withPackage = WithReferences(
            loaded, new[] { ("net10.0", net10File), ("net48", net48File) }.Select(build => (
                loaded.Solution.Projects.Single(p => string.Equals(p.Name, $"Demo({build.Item1})", StringComparison.Ordinal)).Id,
                Compiled("Package", build.Item2))).ToArray());

        Assert.Equal(expected, new SymbolResolver(withPackage).AllTypes.Count(t => Named(t, "F")));
    }

    private static LoadedSolution WithReferences(LoadedSolution loaded, params (ProjectId Project, MetadataReference Reference)[] references)
    {
        var compilations = new Dictionary<ProjectId, Compilation>(loaded.Compilations);
        foreach (var (project, reference) in references)
            compilations[project] = compilations[project].AddReferences(reference);
        return new LoadedSolution { Solution = loaded.Solution, Compilations = compilations };
    }

    private static MetadataReference Compiled(string assembly, string filePath)
    {
        var compilation = CSharpCompilation.Create(
            assembly, [CSharpSyntaxTree.ParseText("file class F { }", path: filePath, encoding: System.Text.Encoding.UTF8)],
            [TestReferences.CoreLib], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var image = new MemoryStream();
        Assert.True(compilation.Emit(image).Success);
        return MetadataReference.CreateFromImage(image.ToArray());
    }
}
