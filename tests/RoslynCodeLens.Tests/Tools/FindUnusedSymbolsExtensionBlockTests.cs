using Microsoft.CodeAnalysis;
using RoslynCodeLens.Analysis;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tests.Fixtures;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests.Tools;

/// <summary>
/// The members of a C# 14 extension block sit in a type of their own inside the static class, and the static class
/// also exposes a method for each of them. A use binds to the member in the block.
/// </summary>
public class FindUnusedSymbolsExtensionBlockTests
{
    [Fact]
    public void UsedClasses_AreNotReported()
    {
        const string source = """
            public static class PropOnly   { extension(string s) { public int Twice => 2; } }
            public static class StaticOnly { extension(string)   { public static int Make() => 2; } }
            public static class MethodOnly { extension(string s) { public int Do() => 2; } }
            public static class Generic    { extension<T>(T[] a) { public int Size => 2; } }
            public static class Settable   { extension(string s) { public int Slot { get => 2; set { } } } }
            public static class Adder      { extension(string)   { public static string operator -(string a, string b) => a; } }
            public class Entry
            {
                public int Go(string s, int[] a) { s.Slot = 1; return s.Twice + string.Make() + s.Do() + a.Size + (s - s).Length; }
            }
            public class Start { public void Run() => new Entry().Go("", []); }
            """;

        Assert.Equal(["Start"], Unused(source));
    }

    [Fact]
    public void ClassNothingUses_IsReportedOnceByItsOwnName()
    {
        const string source = """
            public static class PropOnly   { extension(string s) { public int Twice => 2; } }
            public static class StaticOnly { extension(string)   { public static int Make() => 2; } }
            """;

        Assert.Equal(["PropOnly", "StaticOnly"], Unused(source));
    }

    [Fact]
    public void UnusedMemberOfAUsedClass_IsReportedByItsOwnName()
    {
        const string source = """
            public static class Mixed
            {
                extension(string s) { public int Used => 2; public int Dead => 2; }
                extension(string)   { public static int Make() => 2; public static int DeadMake() => 2; }
                public static int Plain() => 2;
            }
            public class Entry { public int Go() => "a".Used + string.Make(); }
            public class Start { public void Run() => new Entry().Go(); }
            """;

        Assert.Equal(["Method Mixed.DeadMake", "Method Mixed.Plain", "Property Mixed.Dead", "Start"],
            Unused(source, i => i.SymbolKind is "Class" ? i.SymbolName : $"{i.SymbolKind} {i.SymbolName}"));
    }

    // The unused one is on line 4: the blocks have no name, so only the receiver tells the two apart.
    [Fact]
    public void SameMemberNameForTwoReceivers_ReportsOnlyTheUnusedOne()
    {
        const string source = """
            public static class Sizes
            {
                extension(string s) { public int Size => 2; }
                extension(int i)    { public int Size => 2; }
            }
            public class Entry { public int Go() => "a".Size; }
            public class Start { public void Run() => new Entry().Go(); }
            """;

        Assert.Equal(["Sizes.Size:4", "Start:7"], Unused(source, i => $"{i.SymbolName}:{i.Line}"));
    }

    [Fact]
    public void MemberCalledThroughItsStaticMethod_IsUsed()
    {
        const string source = """
            public static class PropOnly   { extension(string s) { public int Twice => 2; } }
            public static class StaticOnly { extension(string)   { public static int Make() => 2; } }
            public class Entry { public int Go() => PropOnly.get_Twice("a") + StaticOnly.Make(); }
            public class Start { public void Run() => new Entry().Go(); }
            """;

        Assert.Equal(["Start"], Unused(source));
    }

    [Fact]
    public void MemberUsedOnlyInAnotherProject_IsUsed()
    {
        var workspace = RenameTestWorkspace.Create(RenameTestWorkspaceOptions.PreviewLanguage,
            ("Lib", [("Lib/Ext.cs", "public static class Ext { extension(string s) { public int Used => 2; public int Dead => 2; } }")]),
            ("App", [("App/Start.cs", "public class Start { public int Go() => \"a\".Used; }")]));

        Assert.Equal(["Ext.Dead", "Start"], Unused(workspace, i => i.SymbolName));
    }

    // Each project compiles its own copy of the linked file, and only App uses the property of its copy.
    [Fact]
    public void MemberOfALinkedFile_IsUsedWhenOneProjectUsesIt()
    {
        var linked = ("Shared/Ext.cs", "public static class Ext { extension(string s) { public int Used => 2; public int Dead => 2; } }");
        var workspace = RenameTestWorkspace.CreateCompilations(
            ("Lib", "Lib", [], [linked]),
            ("App", "App", [], [linked, ("App/Start.cs", "public class Start { public int Go() => \"a\".Used; }")]));

        Assert.Equal(["Ext.Dead", "Start"], Unused(workspace, i => i.SymbolName).Distinct());
    }

    [Theory]
    [InlineData("operator -(C a, C b) => a", "a - a")]
    [InlineData("operator -(C a) => a", "-a")]
    [InlineData("operator -(C a, C b) => a", "a -= a")]
    [InlineData("operator ++(C a) => a", "a++")]
    public void ClassWithOnlyAUsedOperator_IsNotReported(string declaration, string use)
    {
        var source = $$"""
            public class C { }
            public static class Ops { extension(C) { public static C {{declaration}}; } }
            public class Start { public C Go(C a) => {{use}}; }
            """;

        Assert.Equal(["Start.Go"], Unused(source));
        Assert.Equal(["Ops", "Start.Go"], Unused(source.Replace(use + ";", "a;", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("if (c) { }")]
    [InlineData("while (c) { }")]
    [InlineData("do { } while (c);")]
    [InlineData("for (; c; ) { }")]
    [InlineData("_ = c ? 1 : 2;")]
    [InlineData("switch (1) { case 1 when c: break; }")]
    [InlineData("try { } catch when (c) { }")]
    public void OperatorTrueInACondition_IsUsed(string use)
    {
        var source = $$"""
            public struct C { }
            public static class Ops
            {
                extension(C) { public static bool operator true(C c) => true; public static bool operator false(C c) => false; }
            }
            public class Start { public void Go(C c) { {{use}} } }
            """;

        Assert.Equal(["Start.Go"], Unused(source));
        Assert.Equal(["Ops", "Start.Go"], Unused(source.Replace(use, "_ = c;", StringComparison.Ordinal)));
    }

    [Fact]
    public void ClassWithAnInstanceMethodInItsBlock_IsCheckedLikeAnyOther()
    {
        const string source = """
            public static class Dead { extension(string s) { public int Do() => 2; } }
            public static class Mixed { extension(string s) { public int Used => 2; public int Idle => 2; public int Do() => 2; } }
            public class Start { public int Go() => "a".Used; }
            """;

        Assert.Equal(["Dead", "Mixed.Do", "Mixed.Idle", "Start"], Unused(source));
    }

    // A class with a classic extension method is skipped, as likely DI setup; the members of its blocks are not.
    [Fact]
    public void ClassWithAClassicExtensionMethod_StillHasItsBlockMembersChecked()
    {
        const string source = """
            public static class Setup
            {
                public static int AddIt(this string s) => 2;
                public static int Plain() => 2;
                extension(string s) { public int Used => 2; public int Idle => 2; }
            }
            public class Start { public int Go() => "a".Used; }
            """;

        Assert.Equal(["Setup.Idle", "Start"], Unused(source));
    }

    // Each project uses the property of another receiver.
    [Fact]
    public void SameMemberNameForTwoReceivers_InALinkedFile_MatchesEachToItsOwn()
    {
        var linked = ("Shared/Sizes.cs", """
            public static class Sizes
            {
                extension(string s) { public int Size => 2; }
                extension(int i)    { public int Size => 2; }
                extension(long i)   { public int Size => 2; }
            }
            """);
        var workspace = RenameTestWorkspace.CreateCompilations(
            ("Lib", "Lib", [], [linked, ("Lib/A.cs", "public class A { public int Go() => \"a\".Size; }")]),
            ("App", "App", [], [linked, ("App/B.cs", "public class B { public int Go() => 1.Size; }")]));

        Assert.Equal(["A:1", "B:1", "Sizes.Size:5"], Unused(workspace, i => $"{i.SymbolName}:{i.Line}").Distinct());
    }

    // The block's own code reads its receiver, which must not make the class look used.
    [Fact]
    public void DeadClassWhoseBlockReadsItsReceiver_IsReported()
    {
        Assert.Equal(["PropOnly"], Unused("public static class PropOnly { extension(string s) { public int Twice => s.Length * 2; } }"));
    }

    // A nested type that uses itself says nothing about the class around it.
    [Fact]
    public void DeadClassWhoseNestedTypeUsesItself_IsReported()
    {
        const string source = """
            public class Outer { public class Nested { public int A() => B(); public int B() => 2; } }
            """;

        Assert.Equal(["Outer", "Outer.Nested.A"], Unused(source));
    }

    // The compiler merges blocks with the same receiver into one, but in source each is a symbol of its own.
    [Theory]
    [InlineData("Lib", "Lib")]
    [InlineData("Lib(net10.0)", "Lib", "Lib(net11.0)", "Lib")]
    public void BlocksWithTheSameReceiver_AreAllFoundOnce(params string[] projects)
    {
        var file = ("Shared/Ext.cs", """
            public static class Ext
            {
                extension(string s) { public int SizeA => 2; }
                extension(string s) { public int SizeB => 2; }
                extension(string t) { public int SizeC => 2; }
            }
            """);
        var (loaded, resolver) = RenameTestWorkspace.CreateCompilations(
            projects.Chunk(2).Select(p => (p[0], p[1], Array.Empty<string>(), new[] { file })).ToArray());

        var found = SearchSymbolsLogic.Execute(resolver, new MetadataSymbolResolver(loaded, resolver), "Size")
            .Where(s => s.File.EndsWith("Ext.cs", StringComparison.Ordinal));

        Assert.Equal([3, 4, 5], found.Select(s => s.Line).Order());
    }

    // A block has no metadata name to look its counterpart in the other target framework up by.
    [Fact]
    public void BlockMembersOfOneTargetFramework_AreFoundOnce_AndListedForThatFramework()
    {
        var file = ("Lib/Ext.cs", """
            public static class Ext
            {
            #if NET11
                extension(string s) { public int SizeA => 2; }
            #endif
                extension(string s)
                {
                    public int SizeB => 2;
            #if NET11
                    public int SizeC => 2;
            #endif
                }
            #if NET11
                extension(int i)    { public int SizeD => 2; }
            #endif
            }
            """);
        var (loaded, resolver) = RenameTestWorkspace.CreateCompilations(
            ("Lib(net10.0)", "Lib", [], [file]), ("Lib(net11.0)", "Lib", ["NET11"], [file]));

        var found = SearchSymbolsLogic.Execute(resolver, new MetadataSymbolResolver(loaded, resolver), "Size")
            .Where(s => s.File.EndsWith("Ext.cs", StringComparison.Ordinal));
        Assert.Equal([4, 8, 10, 14], found.Select(s => s.Line).Order());

        Assert.Equal(["SizeB"], BlockProperties("Lib(net10.0)"));
        Assert.Equal(["SizeA", "SizeB", "SizeC", "SizeD"], BlockProperties("Lib(net11.0)"));

        IEnumerable<string> BlockProperties(string project) =>
            resolver.InstancesIn(ProjectSelector.Create(loaded.Solution, project))
                .SelectMany(instances => instances)
                .Where(t => t.IsExtension)
                .SelectMany(t => t.GetMembers().OfType<IPropertySymbol>())
                .Select(p => p.Name)
                .Order(StringComparer.Ordinal);
    }

    private static string[] Unused(string source, Func<UnusedSymbolInfo, string>? show = null) =>
        Unused(RenameTestWorkspace.Create(RenameTestWorkspaceOptions.PreviewLanguage, ("Code.cs", source)), show ?? (i => i.SymbolName));

    private static string[] Unused(
        (LoadedSolution Loaded, SymbolResolver Resolver) workspace, Func<UnusedSymbolInfo, string> show)
    {
        Assert.All(workspace.Loaded.Compilations.Values, c =>
            Assert.Empty(c.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)));
        var (items, _) = FindUnusedSymbolsLogic.Execute(workspace.Loaded, workspace.Resolver, null, false);
        return items.Select(show).Order(StringComparer.Ordinal).ToArray();
    }
}
