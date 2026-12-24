using Microsoft.CodeAnalysis;
using RoslynCodeLens.Analysis;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tests.Fixtures;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests.Analysis;

/// <summary>
/// A search for a member also covers the other members of its hierarchy, so a later target may reuse it (#789), but only
/// when a search of its own would find nothing more. The same result instance means that no second search ran.
/// </summary>
public class ReferenceSearchesTests
{
    private const string Setting = "public abstract class Setting { public abstract int Values { get; } }";
    private const string SecondInterface = "public interface IOther { int Values { get; } }";
    private const string Plain = "namespace A { public class Flag : Setting { public override int Values => 1; } }";
    private const string WithSecondInterface =
        "namespace B { public class Flag : Setting, IOther { public override int Values => 2; } }";

    // Uses only the second interface, so nothing here refers to a member the plain Flag is related to.
    private const string OtherUser = "public class OtherUser { public int Read(IOther other) => other.Values; }";

    [Theory]
    [InlineData("""
        public abstract class Setting { public abstract int Values { get; } }
        namespace A { public class Flag : Setting { public override int Values => 1; } }
        namespace B { public class Flag : Setting { public override int Values => 2; } }
        """, "Flag.Values")]
    [InlineData("""
        public abstract class Setting { public abstract int Values { get; } }
        public abstract class Middle : Setting { public override int Values => 0; }
        namespace A { public class Flag : Setting { public override int Values => 1; } }
        namespace B { public class Flag : Middle { public override int Values => 2; } }
        """, "Flag.Values")]
    [InlineData("""
        public interface ISetting { int Values { get; } }
        namespace A { public class Flag : ISetting { public int Values => 1; } }
        namespace B { public class Flag : ISetting { public int Values { get; set; } } }
        """, "Flag.Values")]
    [InlineData("""
        namespace A { public class Flag { public override string ToString() => "a"; } }
        namespace B { public class Flag { public override string ToString() => "b"; } }
        """, "Flag.ToString")]
    [InlineData("""
        namespace System.Runtime.CompilerServices { internal static class IsExternalInit { } }
        namespace A { public record Flag(int Size); }
        namespace B { public record Flag(int Size); }
        """, "Flag.ToString")]
    [InlineData("""
        public abstract class Setting { public abstract event System.Action Changed; }
        namespace A { public class Flag : Setting { public override event System.Action Changed; } }
        namespace B { public class Flag : Setting { public override event System.Action Changed; } }
        """, "Flag.Changed")]
    public void Find_TargetsOfOneHierarchy_SearchesOnce(string source, string symbol)
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Sample.cs", source));
        var targets = resolver.FindSymbols(symbol);
        Assert.Equal(2, targets.Count);
        var searches = new ReferenceSearches(loaded.Solution);

        var first = searches.Find(targets[0]);

        Assert.Same(first, searches.Find(targets[1]));
    }

    [Theory]
    [InlineData("public", "public")]
    [InlineData("public", "internal")]
    [InlineData("internal", "internal")]
    public void Find_OverridesInSeveralProjects_SearchesOnce(string baseAccess, string overrideAccess)
    {
        // An internal override limits its own search to friends, which the search of the base covers.
        const string friends = """
            [assembly: System.Runtime.CompilerServices.InternalsVisibleTo("One")]
            [assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Two")]
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(
            ("Core", [("Setting.cs", friends + Setting.Replace("public abstract class", $"{baseAccess} abstract class", StringComparison.Ordinal))]),
            ("One", [("One.cs", $"namespace A {{ {overrideAccess} class Flag : Setting {{ public override int Values => 1; }} }}")]),
            ("Two", [("Two.cs", $"namespace B {{ {overrideAccess} class Flag : Setting {{ public override int Values => 2; }} }}")]));
        var targets = resolver.FindSymbols("Flag.Values");
        Assert.Equal(2, targets.Count);
        var searches = new ReferenceSearches(loaded.Solution);

        var first = searches.Find(targets[0]);

        Assert.Same(first, searches.Find(targets[1]));
    }

    [Fact]
    public void Find_ImplicitConstructorsOfTwoProjectsWithOneAssemblyName_FindsTheReferencesOfBoth()
    {
        // Neither constructor has a declaration, and both have the same assembly identity and documentation id.
        var (loaded, _) = RenameTestWorkspace.CreateCompilations(
            ("One", "Shared", [], [("One.cs", "public class Flag { } class One { object New() => new Flag(); }")]),
            ("Two", "Shared", [], [("Two.cs", "public class Flag { } class Two { object New() => new Flag(); }")]));
        var searches = new ReferenceSearches(loaded.Solution);

        var files = loaded.Compilations.Values
            .Select(c => c.GetTypeByMetadataName("Flag")!.InstanceConstructors.Single())
            .SelectMany(searches.Find)
            .SelectMany(r => r.Locations)
            .Select(l => l.Document.Name)
            .Order(StringComparer.Ordinal);

        Assert.Equal(["One.cs", "Two.cs"], files);
    }

    [Fact]
    public void Find_TargetsOfACompilationOutsideTheSolution_SearchesEach()
    {
        // An extra syntax tree makes a new compilation, whose assembly belongs to no project of the solution. Which projects
        // a search selects is then unknown, so not even the overridden member, a start of the first search, reuses it.
        var (loaded, resolver) = RenameTestWorkspace.WithGeneratedTree(
            RenameTestWorkspace.Create(("Sample.cs", Setting + Plain)), "Extra.g.cs", "class Extra { }");
        var searches = new ReferenceSearches(loaded.Solution);

        var first = searches.Find(Assert.Single(resolver.FindSymbols("Flag.Values")));

        Assert.NotSame(first, searches.Find(Assert.Single(resolver.FindSymbols("Setting.Values"))));
    }

    [Fact]
    public void Find_UnrelatedTargets_SearchesEach()
    {
        const string source = """
            namespace A { public class Flag { public int Values => 1; } }
            namespace B { public class Flag { public int Values => 2; } }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(("Sample.cs", source));
        var targets = resolver.FindSymbols("Flag.Values");
        var searches = new ReferenceSearches(loaded.Solution);

        Assert.NotSame(searches.Find(targets[0]), searches.Find(targets[1]));
    }

    [Fact]
    public void Execute_SecondInterfaceUsedInAProjectThatCannotSeeTheBase_ReportsItsReferences()
    {
        // The search for A.Flag never opens OtherUsers, which does not depend on Core. It does list B.Flag.Values and
        // IOther.Values as definitions, so being listed is not enough to reuse it.
        AssertReportsOtherUser(RenameTestWorkspace.Create(
            ("Contracts", [("IOther.cs", SecondInterface)]),
            ("OtherUsers", [("OtherUser.cs", OtherUser)]),
            ("Core", [("Setting.cs", Setting)]),
            ("App", [("Plain.cs", Plain), ("Second.cs", WithSecondInterface)])));
    }

    [Fact]
    public void Execute_SecondInterfaceUsedInAProjectSearchedBeforeItsImplementation_ReportsItsReferences()
    {
        // The search for A.Flag reaches OtherUsers before App, where it first learns of IOther.
        AssertReportsOtherUser(RenameTestWorkspace.Create(
            ("Core", [("Setting.cs", Setting), ("IOther.cs", SecondInterface)]),
            ("OtherUsers", [("OtherUser.cs", OtherUser)]),
            ("App", [("Plain.cs", Plain), ("Second.cs", WithSecondInterface)])));
    }

    [Fact]
    public void Execute_SecondInterfaceImplementedThroughADerivedType_ReportsItsReferences()
    {
        AssertReportsOtherUser(RenameTestWorkspace.Create(
            ("Core", [("Setting.cs", Setting), ("IOther.cs", SecondInterface)]),
            ("OtherUsers", [("OtherUser.cs", OtherUser)]),
            ("App", [("Plain.cs", Plain), ("Second.cs", """
                namespace B
                {
                    public class Flag : Setting { public override int Values => 2; }
                    public class Derived : Flag, IOther { }
                }
                """)])));
    }

    [Fact]
    public void Execute_MemberThatImplementsTheSharedInterfaceOnlyThroughADerivedType_ReportsItsReferences()
    {
        // The search for A.Flag learns of B.Flag.Values only at App, after it searched OtherUsers. That B.Flag implements
        // another interface itself does not change that.
        AssertReportsOtherUser(RenameTestWorkspace.Create(
            ("Core", [("ISetting.cs", """
                public interface ISetting { int Values { get; } }
                public interface IUnrelated { void Run(); }
                """)]),
            ("Lib", [("Flags.cs", """
                namespace A { public class Flag : ISetting { public int Values => 1; } }
                namespace B { public class Flag : IUnrelated { public int Values => 2; public void Run() { } } }
                """)]),
            ("OtherUsers", [("OtherUser.cs", "public class OtherUser { public int Read(B.Flag flag) => flag.Values; }")]),
            ("App", [("Derived.cs", "public class Derived : B.Flag, ISetting { }")])));
    }

    [Fact]
    public void Execute_UserReferencesOnlyTheProjectOfTheLaterTarget_ReportsItsReferences()
    {
        // SymbolFinder searches the projects that directly reference the project of a start symbol. The search for A.Flag
        // starts in Core, which OtherUsers does not reference.
        AssertReportsOtherUser(RenameTestWorkspace.CreateChain(
            ("Core", [("Setting.cs", Setting), ("Plain.cs", Plain)]),
            ("Lib", [("Flag.cs", "namespace B { public class Flag : Setting { public override int Values => 2; } }")]),
            ("OtherUsers", [("OtherUser.cs", "public class OtherUser { public int Read(B.Flag flag) => flag.Values; }")])));
    }

    [Fact]
    public void Execute_SharedInterfaceIsInternal_ReportsReferencesInProjectsThatCannotSeeIt()
    {
        // The search for A.Flag starts with internal members only, so it is limited to the friends of Core. Another attribute
        // with the name InternalsVisibleTo makes no friends.
        AssertReportsOtherUser(RenameTestWorkspace.Create(
            ("Core", [("ISetting.cs", """
                [assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Lib")]
                [assembly: Custom.InternalsVisibleTo("OtherUsers")]
                namespace Custom
                {
                    internal class InternalsVisibleToAttribute : System.Attribute { public InternalsVisibleToAttribute(string name) { } }
                }
                internal interface ISetting { int Values { get; } }
                namespace A { internal class Flag : ISetting { public int Values => 1; } }
                """)]),
            ("Lib", [("Flag.cs", "namespace B { public class Flag : ISetting { public int Values => 2; } }")]),
            ("OtherUsers", [("OtherUser.cs", "public class OtherUser { public int Read(B.Flag flag) => flag.Values; }")])));
    }

    [Fact]
    public void Execute_EarlierTargetHasAnotherGenericInterface_DoesNotReportUsesOfAnImpossibleConstruction()
    {
        // The search for A.Flag returns the call through IBar<string>, and the filter for A.Flag drops it: A.Flag implements
        // IBar<int>. The filter for B.Flag, which implements no IBar at all, would keep it.
        var (loaded, resolver) = RenameTestWorkspace.Create(
            ("Core", [("Setting.cs", Setting), ("IBar.cs", "public interface IBar<T> { int Values { get; } }")]),
            ("OtherUsers", [("OtherUser.cs", "public class OtherUser { public int Read(IBar<string> bar) => bar.Values; }")]),
            ("App", [("Flags.cs", """
                namespace A { public class Flag : Setting, IBar<int> { public override int Values => 1; } }
                namespace B { public class Flag : Setting { public override int Values => 2; } }
                """)]));
        Assert.Equal(["A.Flag", "B.Flag"], resolver.FindSymbols("Flag.Values").Select(t => t.ContainingType.ToDisplayString()));

        var result = FindReferencesLogic.Execute(
            loaded, resolver, new MetadataSymbolResolver(loaded, resolver), "Flag.Values");

        Assert.DoesNotContain(result.References, r => string.Equals(r.File, "OtherUser.cs", StringComparison.Ordinal));
    }

    private static void AssertReportsOtherUser((LoadedSolution Loaded, SymbolResolver Resolver) workspace)
    {
        var (loaded, resolver) = workspace;
        // The plain Flag is searched first; the other order would find everything in one search.
        Assert.Equal(["A.Flag", "B.Flag"], resolver.FindSymbols("Flag.Values").Select(t => t.ContainingType.ToDisplayString()));

        var result = FindReferencesLogic.Execute(
            loaded, resolver, new MetadataSymbolResolver(loaded, resolver), "Flag.Values");

        Assert.Contains(result.References, r => string.Equals(r.File, "OtherUser.cs", StringComparison.Ordinal));
    }
}
