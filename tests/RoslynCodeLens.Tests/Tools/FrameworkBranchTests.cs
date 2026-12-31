using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using RoslynCodeLens.Analysis;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tests.Fixtures;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests.Tools;

/// <summary>
/// A multi-targeted project compiles a file with <c>#if</c> differently per target framework, so a tool that reads only
/// the first framework's copy misses the code in the branch of another one (#824). Each tool reads every copy and
/// reports a finding once.
/// </summary>
public class FrameworkBranchTests
{
    private const string Net10 = "Demo(net10.0)";
    private const string Net48 = "Demo(net48)";

    /// <summary>Demo targets net10.0 and net48. The scan order, and the index's, takes net10.0 first.</summary>
    private static (LoadedSolution Loaded, SymbolResolver Resolver) Demo(params (string FilePath, string Source)[] files)
        => Valid(RenameTestWorkspace.CreateMultiTargeted("Demo", [("net10.0", ["NET10"]), ("net48", ["NET48"])], files));

    private static (LoadedSolution Loaded, SymbolResolver Resolver) Demo(string source) => Demo(("Demo/Code.cs", source));

    private static (LoadedSolution Loaded, SymbolResolver Resolver) Valid((LoadedSolution Loaded, SymbolResolver Resolver) workspace)
    {
        Assert.All(workspace.Loaded.Compilations.Values, c =>
            Assert.DoesNotContain(c.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error));
        return workspace;
    }

    // ---- scanner-based tools ---------------------------------------------------------------------------------------

    [Fact]
    public void FindCatchBlocks_ReportsEachBranch_AndSharedCodeOnce()
    {
        var (loaded, resolver) = Demo("""
            using System;
            public static class Io
            {
                public static void Both() { try { } catch (Exception) { } }
            #if NET48
                public static void Old() { try { } catch (Exception) { } }
            #else
                public static void New() { try { } catch (Exception) { } }
            #endif
            }
            """);

        var found = FindCatchBlocksLogic.Execute(
            loaded, resolver, new MetadataSymbolResolver(loaded, resolver), "System.Exception", includeBaseClauses: false);

        Assert.Equal([(4, Net10), (6, Net48), (8, Net10)], found.Select(f => (f.Line, f.Project)).Order());
    }

    [Fact]
    public void FindThrowSites_ReportsEachBranch_AndSharedCodeOnce()
    {
        var (loaded, resolver) = Demo("""
            using System;
            public static class Io
            {
                public static void Both() { throw new Exception(); }
            #if NET48
                public static void Old() { throw new Exception(); }
            #else
                public static void New() { throw new Exception(); }
            #endif
            }
            """);

        var found = FindThrowSitesLogic.Execute(
            loaded, resolver, new MetadataSymbolResolver(loaded, resolver), "System.Exception", includeDerived: false);

        Assert.Equal([(4, Net10), (6, Net48), (8, Net10)], found.Select(f => (f.Line, f.Project)).Order());
    }

    [Fact]
    public void FindAsyncViolations_ReportsEachBranch_AndSharedCodeOnce()
    {
        var (loaded, resolver) = Demo("""
            using System.Threading.Tasks;
            public static class Io
            {
                public static void Both(Task t) { t.Wait(); }
            #if NET48
                public static void Old(Task t) { t.Wait(); }
            #else
                public static void New(Task t) { t.Wait(); }
            #endif
            }
            """);

        var result = FindAsyncViolationsLogic.Execute(loaded, resolver);

        Assert.Equal([(4, Net10), (6, Net48), (8, Net10)], result.Violations.Select(f => (f.Line, f.Project)).Order());
        Assert.Equal(3, result.Summary.TotalViolations);
    }

    // One invocation can break two rules, and both stay reported.
    [Fact]
    public void FindAsyncViolations_TwoPatternsAtOnePlace_AreEachReportedOnce()
    {
        var (loaded, resolver) = Demo("""
            using System.Threading.Tasks;
            public static class Io
            {
                public static void Both(Task<Task> t) { t.GetAwaiter().GetResult(); }
            #if NET48
            #endif
            }
            """);

        var found = FindAsyncViolationsLogic.Execute(loaded, resolver).Violations;

        Assert.Equal(
            [AsyncViolationPattern.SyncOverAsyncGetAwaiterGetResult, AsyncViolationPattern.FireAndForget],
            found.Select(f => f.Pattern).Order());
        Assert.All(found, f => Assert.Equal(Net10, f.Project));
    }

    // One framework blocks here and the other only forgets the task, whichever comes first.
    [Theory]
    [InlineData("NET48", Net48)]
    [InlineData("NET10", Net10)]
    public void FindAsyncViolations_VerdictDiffersPerFramework_MostSevereIsReported(string blocksOn, string expected)
    {
        var (loaded, resolver) = Demo($$"""
            using System.Threading.Tasks;
            #if {{blocksOn}}
            using Work = System.Threading.Tasks.Task<System.Threading.Tasks.Task>;
            #else
            using Work = Awaitable;
            #endif
            public class Awaitable
            {
                public Awaitable GetAwaiter() => this;
                public Task GetResult() => Task.CompletedTask;
            }
            public static class Io
            {
                public static void Both(Work w) { w.GetAwaiter().GetResult(); }
            }
            """);

        var found = FindAsyncViolationsLogic.Execute(loaded, resolver).Violations;

        Assert.Equal(
            [AsyncViolationPattern.SyncOverAsyncGetAwaiterGetResult, AsyncViolationPattern.FireAndForget],
            found.Select(f => f.Pattern).Order());
        Assert.All(found, f => Assert.Equal(expected, f.Project));
    }

    [Fact]
    public void FindDisposableMisuse_ReportsEachBranch_AndSharedCodeOnce()
    {
        var (loaded, resolver) = Demo("""
            using System.IO;
            public static class Io
            {
                public static void Both() { var s = new MemoryStream(); s.ReadByte(); }
            #if NET48
                public static void Old() { var s = new MemoryStream(); s.ReadByte(); }
            #else
                public static void New() { var s = new MemoryStream(); s.ReadByte(); }
            #endif
            }
            """);

        var result = FindDisposableMisuseLogic.Execute(loaded, resolver);

        Assert.Equal([(4, Net10), (6, Net48), (8, Net10)], result.Violations.Select(f => (f.Line, f.Project)).Order());
        Assert.Equal(3, result.Summary.TotalViolations);
    }

    // The value is handed to a wrapper on one framework (Info) and leaks on the other (Warning), whichever comes first.
    [Theory]
    [InlineData("NET48", Net48)]
    [InlineData("NET10", Net10)]
    public void FindDisposableMisuse_VerdictDiffersPerFramework_MostSevereIsReported(string leaksOn, string expected)
    {
        var (loaded, resolver) = Demo($$"""
            using System.IO;
            public static class Io
            {
                public static object? Open()
                {
                    var s = new MemoryStream();
            #if {{leaksOn}}
                    s.ReadByte();
                    return null;
            #else
                    return new StreamReader(s);
            #endif
                }
            }
            """);

        var found = Assert.Single(FindDisposableMisuseLogic.Execute(loaded, resolver).Violations);

        Assert.Equal((DisposableMisuseSeverity.Warning, 6, expected), (found.Severity, found.Line, found.Project));
    }

    private const string Branches = "if (x == 1) return 1; if (x == 2) return 2; if (x == 3) return 3;";

    [Fact]
    public void GetComplexityMetrics_ReportsEachBranch_AndSharedCodeOnce()
    {
        var (loaded, resolver) = Demo($$"""
            public static class Io
            {
                public static int Both(int x) { {{Branches}} return 0; }
            #if NET48
                public static int Old(int x) { {{Branches}} return 0; }
            #else
                public static int New(int x) { {{Branches}} return 0; }
            #endif
            }
            """);

        var found = GetComplexityMetricsLogic.Execute(loaded, resolver, null, threshold: 2);

        Assert.Equal(
            [("Both", 4, Net10), ("New", 4, Net10), ("Old", 4, Net48)],
            found.Select(f => (f.MethodName, f.Complexity, f.Project)).Order());
    }

    // An attribute or modifier under #if moves the start of the declaration, not its name.
    [Theory]
    [InlineData("NET48", Net48)]
    [InlineData("NET10", Net10)]
    public void GetComplexityMetrics_MemberDiffersPerFramework_IsOneRowWithTheHighestScore(string complexOn, string expected)
    {
        var (loaded, resolver) = Demo($$"""
            public class Io
            {
            #if NET48
                [System.Obsolete]
            #endif
                public int Parse(int x)
                {
                    if (x == 0) return 0;
            #if {{complexOn}}
                    {{Branches}}
            #endif
                    return 9;
                }
            }
            """);

        foreach (var threshold in new[] { 1, 4 })
        {
            var found = Assert.Single(GetComplexityMetricsLogic.Execute(loaded, resolver, null, threshold));
            Assert.Equal(("Parse", 5, expected), (found.MethodName, found.Complexity, found.Project));
        }
    }

    // The score that picks the framework is the selected metric's.
    [Theory]
    [InlineData(ComplexityMetricKind.Cyclomatic, Net10)]
    [InlineData(ComplexityMetricKind.Cognitive, Net48)]
    public void GetComplexityMetrics_HighestScore_IsThatOfTheSelectedMetric(ComplexityMetricKind metric, string expected)
    {
        var (loaded, resolver) = Demo($$"""
            public class Io
            {
                public int Parse(int x)
                {
            #if NET10
                    switch (x) { case 1: return 1; case 2: return 2; case 3: return 3; case 4: return 4; case 5: return 5; }
            #else
                    if (x > 1) { if (x > 2) { if (x > 3) { return 3; } } }
            #endif
                    return 0;
                }
            }
            """);

        Assert.Equal(expected, Assert.Single(GetComplexityMetricsLogic.Execute(loaded, resolver, null, 1, metric)).Project);
    }

    [Fact]
    public void GetComplexityMetrics_EveryKindOfMember_IsOneRow()
    {
        var (loaded, resolver) = Demo("""
            public class Io
            {
            #if NET48
            #endif
                public Io() { }
                ~Io() { }
                public int P { get { return 1; } }
                public int this[int i] { get { return i; } }
                public static Io operator +(Io a, Io b) { return a; }
                public static implicit operator int(Io a) { return 1; }
                public static explicit operator long(Io a) { return 1; }
                public void M() { }
            }
            """);

        var found = GetComplexityMetricsLogic.Execute(loaded, resolver, null, threshold: 1);

        Assert.Equal([5, 6, 7, 8, 9, 10, 11, 12], found.Select(f => f.Line).Order());
    }

    [Fact]
    public void GetInstantiationOptions_ListsTheFactoriesOfEachBranchOnce()
    {
        var (loaded, resolver) = Demo("""
            public class Svc { private Svc() { } public static Svc Both() => new Svc(); }
            #if NET48
            public static class Old { public static Svc? Make() => null; }
            #else
            public static class New { public static Svc? Make() => null; }
            #endif
            """);

        var result = GetInstantiationOptionsLogic.Execute(loaded, resolver, "Svc", fromProject: null);

        Assert.Equal(["New", "Old", "Svc"], result.Factories.Select(f => f.DeclaringType).Order(StringComparer.Ordinal));
    }

    // Two projects in different folders can share a name, and each registers what the file they share registers.
    [Fact]
    public void GetDiRegistrations_SameNamedProjectsSharingAFile_AreEachRead()
    {
        (string, string)[] files = [("Shared.cs", """
            namespace Demo;
            public interface IServiceCollection { }
            public static class Extensions { public static IServiceCollection AddScoped<T>(this IServiceCollection s) => s; }
            public class Foo { }
            public static class Startup { public static void Configure(IServiceCollection s) => s.AddScoped<Foo>(); }
            """)];
        var (loaded, resolver) = Valid(RenameTestWorkspace.CreateCompilations(
            ("Common", "One.Common", [], files), ("Common", "Two.Common", [], files)));

        Assert.Equal(2, GetDiRegistrationsLogic.Execute(loaded, resolver, "Foo").Count);
    }

    // ---- type-index tools ------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData("Demo")]
    public void FindUnusedSymbols_ReportsEachBranch_AndSharedCodeOnce(string? project)
    {
        var (loaded, resolver) = Demo("""
            public class Io
            {
                public void Both() { }
            #if NET48
                public void Old() { }
                public void OldUsed() { }
            #else
                public void New() { }
            #endif
            }
            public class Entry
            {
                public static void Main(Io io)
                {
            #if NET48
                    io.OldUsed();
            #endif
                }
            }
            """);

        var (items, _) = FindUnusedSymbolsLogic.Execute(loaded, resolver, project, includeInternal: false);

        Assert.Equal(
            [("Io.Both", Net10), ("Io.New", Net10), ("Io.Old", Net48)],
            items.Select(i => (i.SymbolName, i.Project)).Order());
    }

    // A whole type is one row, and its members none, also when each framework declares it in a file of its own.
    [Fact]
    public void FindUnusedSymbols_UnusedType_IsOneRow()
    {
        var (loaded, resolver) = Valid(RenameTestWorkspace.CreateCompilations(
            (Net10, "Demo", [], [("Demo/A.cs", "public partial class Lost { public void New() { } }"), ("Demo/Lost.cs", "public partial class Lost { }"), ("Demo/N.cs", "public class Split { }")]),
            (Net48, "Demo", [], [("Demo/Lost.cs", "public partial class Lost { }"), ("Demo/O.cs", "public class Split { public void Old() { } }")])));

        var (items, _) = FindUnusedSymbolsLogic.Execute(loaded, resolver, null, includeInternal: false);

        Assert.Equal([("Lost", Net10), ("Split", Net10)], items.Select(i => (i.SymbolName, i.Project)).Order());
    }

    // One symbol, though each framework declares it in a file of its own.
    [Fact]
    public void FindUnusedSymbols_MemberDeclaredPerFramework_IsOneRow()
    {
        const string Shared = "public partial class Io { } public class Entry { public static void Main(Io io) { } }";
        const string Part = "public partial class Io { public void Lost(int x) { } }";
        var (loaded, resolver) = Valid(RenameTestWorkspace.CreateCompilations(
            (Net10, "Demo", [], [("Demo/Io.cs", Shared), ("Demo/Io.net10.cs", Part)]),
            (Net48, "Demo", [], [("Demo/Io.cs", Shared), ("Demo/Io.net48.cs", Part)])));

        var (items, _) = FindUnusedSymbolsLogic.Execute(loaded, resolver, null, includeInternal: false);

        Assert.Equal([("Io.Lost", Net10)], items.Select(i => (i.SymbolName, i.Project)));
    }

    // One declaration with another signature per framework is still one place to delete.
    [Fact]
    public void FindUnusedSymbols_SignatureDiffersPerFramework_IsOneRow()
    {
        var (loaded, resolver) = Demo("""
            public class Io
            {
                public void Lost(
            #if NET48
                    int x
            #else
                    long x
            #endif
                    ) { }
            }
            public class Entry { public static void Main(Io io) { } }
            """);

        var (items, _) = FindUnusedSymbolsLogic.Execute(loaded, resolver, null, includeInternal: false);

        Assert.Equal([("Io.Lost", Net10)], items.Select(i => (i.SymbolName, i.Project)));
    }

    // What one framework makes of a type counts for all: an entry point, or a class of extension methods, is not dead
    // code because another framework leaves the method out.
    [Fact]
    public void FindUnusedSymbols_TypeSkippedForOneFramework_IsNotReportedForAnother()
    {
        var (loaded, resolver) = Demo("""
            public static class Setup
            {
            #if NET10
                public static void Add(this string s) { }
            #endif
                public static void Helper() { }
            }
            public class Program
            {
            #if NET10
                public static void Main() { }
            #endif
                public void Helper() { }
            }
            """);

        var (items, _) = FindUnusedSymbolsLogic.Execute(loaded, resolver, null, includeInternal: false);

        Assert.Empty(items);
    }

    [Fact]
    public void FindUnusedSymbols_FilteredSymbol_IsCountedOnce()
    {
        var (loaded, resolver) = Demo("""
            using System.CodeDom.Compiler;
            namespace System.CodeDom.Compiler { public class GeneratedCodeAttribute(string tool, string version) : System.Attribute; }
            namespace Demo
            {
                [GeneratedCode("t", "1")] public class Gen { }
                public class Io
                {
                    [GeneratedCode("t", "1")] public void Both() { }
            #if NET48
                    [GeneratedCode("t", "1")] public void Old() { }
            #endif
                }
                public class Entry { public static void Main(Io io) { } }
            }
            """.Replace("using System.CodeDom.Compiler;\n", "", StringComparison.Ordinal)
            .Replace("[GeneratedCode(", "[System.CodeDom.Compiler.GeneratedCode(", StringComparison.Ordinal));

        var (_, counts) = FindUnusedSymbolsLogic.Execute(loaded, resolver, null, includeInternal: false);

        Assert.Equal(3, counts["generated"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Demo")]
    public void FindNamingViolations_ReportsEachBranch_AndSharedCodeOnce(string? project)
    {
        var (loaded, resolver) = Demo("""
            public class both
            {
                public void Run(int X) { }
            #if NET48
                public void old() { }
                private int counter;
            #else
                public void fresh() { }
            #endif
            }
            #if NET48
            public interface Old { }
            #endif
            """);

        var found = FindNamingViolationsLogic.Execute(loaded, resolver, project);

        Assert.Equal(
            [("Old", Net48), ("X", Net10), ("both", Net10), ("counter", Net48), ("fresh", Net10), ("old", Net48)],
            found.Select(f => (f.SymbolName, f.Project)).OrderBy(f => f.SymbolName, StringComparer.Ordinal));
    }

    private const string Members = "public int A; public int B; public int C; public int D;";

    // The row has the numbers of one framework, the one where the type is largest.
    [Theory]
    [InlineData("NET48", Net48)]
    [InlineData("NET10", Net10)]
    public void FindLargeClasses_TypeDiffersPerFramework_IsOneRowWithTheLargestVersion(string largeOn, string expected)
    {
        var (loaded, resolver) = Demo($$"""
            public class Big
            {
                public int Z;
            #if {{largeOn}}
                {{Members}}
            #endif
            }
            """);

        foreach (var maxMembers in new[] { 0, 3 })
        {
            var found = Assert.Single(FindLargeClassesLogic.Execute(loaded, resolver, null, maxMembers, maxLines: 500));
            Assert.Equal(("Big", 5, expected), (found.TypeName, found.MemberCount, found.Project));
        }
    }

    [Theory]
    [InlineData("NET48", Net48)]
    [InlineData("NET10", Net10)]
    public void FindGodObjects_TypeDiffersPerFramework_IsOneRowWithTheLargestVersion(string largeOn, string expected)
    {
        var (loaded, resolver) = Demo($$"""
            namespace Far { public class Thing { } }
            namespace Near
            {
                public class God
                {
                    public Far.Thing? T;
            #if {{largeOn}}
                    {{Members}}
            #endif
                }
            }
            """);

        foreach (var minimum in new[] { 1, 4 })
        {
            var found = Assert.Single(FindGodObjectsLogic.Execute(loaded, resolver, null, 1, minimum, minimum, 1, 1).Types);
            Assert.Equal(("Near.God", 5, expected), (found.TypeName, found.MemberCount, found.Project));
        }
    }

    // ---- the frameworks disagree, or write the code twice ------------------------------------------------------------

    // The handler swallows the exception on one framework only, whichever comes first.
    [Theory]
    [InlineData("NET48", Net48, "", true)]
    [InlineData("NET10", Net10, "", true)]
    [InlineData("NET48", Net48, "Console.WriteLine();", false)]
    public void FindCatchBlocks_HandlerDiffersPerFramework_TheOneThatSwallowsIsReported(
        string swallowsOn, string expected, string handler, bool isEmpty)
    {
        var (loaded, resolver) = Demo($$"""
            using System;
            public static class Console { public static void WriteLine() { } }
            public static class Io
            {
                public static void Both()
                {
                    try { }
                    catch (Exception)
                    {
            #if {{swallowsOn}}
                        {{handler}}
            #else
                        throw;
            #endif
                    }
                }
            }
            """);

        var found = Assert.Single(FindCatchBlocksLogic.Execute(
            loaded, resolver, new MetadataSymbolResolver(loaded, resolver), "System.Exception", includeBaseClauses: false));

        Assert.Equal((false, isEmpty, expected), (found.Rethrows, found.IsEmpty, found.Project));
    }

    // Both chains start at the same column, and each framework goes on to block in its own way.
    [Fact]
    public void FindAsyncViolations_DifferentCallsInOneChain_AreEachReported()
    {
        var (loaded, resolver) = Demo("""
            using System.Threading.Tasks;
            public static class Io
            {
                public static Task<Task<int>> Start() => null!;
                public static void Both()
                {
                    Start().Result
            #if NET48
                        .Wait();
            #else
                        .Result.ToString();
            #endif
                }
            }
            """);

        var found = FindAsyncViolationsLogic.Execute(loaded, resolver).Violations;

        Assert.Equal(
            [(AsyncViolationPattern.SyncOverAsyncResult, Net10), (AsyncViolationPattern.SyncOverAsyncResult, Net10), (AsyncViolationPattern.SyncOverAsyncWait, Net48)],
            found.Select(f => (f.Pattern, f.Project)).Order());
    }

    // The same member written once per framework is still one member.
    [Theory]
    [InlineData("public class C {\n#if NET10\n public int M(int x) { return x; }\n#else\n public int M(int x) { if (x == 1) return 1; return 0; }\n#endif\n}")]
    [InlineData("#if NET10\npublic class C { public int M(int x) { return x; } }\n#else\npublic class C { public int M(int x) { if (x == 1) return 1; return 0; } }\n#endif")]
    [InlineData("public class B { public virtual int M(int x) => x; }\npublic class C\n#if NET10\n : B { public override int M(int x) { return x; } }\n#else\n { public int M(int x) { if (x == 1) return 1; return 0; } }\n#endif")]
    public void GetComplexityMetrics_MemberWrittenPerFramework_IsOneRow(string source)
    {
        var (loaded, resolver) = Demo(source);

        var found = GetComplexityMetricsLogic.Execute(loaded, resolver, null, threshold: 1).Where(f => f.TypeName == "C");

        Assert.Equal([("M", 2, Net48)], found.Select(f => (f.MethodName, f.Complexity, f.Project)));
    }

    [Fact]
    public void GetComplexityMetrics_MemberInAFilePerFramework_IsOneRow_AndOverloadsAreNot()
    {
        var (loaded, resolver) = Valid(RenameTestWorkspace.CreateCompilations(
            (Net10, "Demo", [], [("Demo/C.net10.cs", "public class C { public int M(int x) { return x; } }")]),
            (Net48, "Demo", [], [("Demo/C.net48.cs", "public class C { public int M(int x) { return x; } public int M(long x) { return 0; } }")])));

        var found = GetComplexityMetricsLogic.Execute(loaded, resolver, null, threshold: 1);

        Assert.Equal(["Demo/C.net10.cs", "Demo/C.net48.cs"], found.Select(f => f.File).Order(StringComparer.Ordinal));
    }

    // The two parts of a partial method are two rows in every framework, also where only the implementation is under #if.
    [Fact]
    public void GetComplexityMetrics_PartialMethod_KeepsARowPerPart()
    {
        const string Definition = "public partial class C { public partial int M(int x); }";
        var (single, singleResolver) = Valid(RenameTestWorkspace.Create(
            ("A.cs", Definition), ("B.cs", "public partial class C { public partial int M(int x) { return x; } }")));
        var (loaded, resolver) = Demo(
            ("Demo/A.cs", Definition),
            ("Demo/B.cs", "public partial class C {\n#if NET10\n public partial int M(int x) { return x; }\n#else\n public partial int M(int x) { if (x == 1) return 1; return 0; }\n#endif\n}"));

        Assert.Equal([1, 1], GetComplexityMetricsLogic.Execute(single, singleResolver, null, 1).Select(f => f.Complexity));
        Assert.Equal([2, 1], GetComplexityMetricsLogic.Execute(loaded, resolver, null, 1).Select(f => f.Complexity));
    }

    // Size decides, not coupling: net10.0 couples to one namespace more, net48 has the most members.
    [Fact]
    public void FindGodObjects_LargestVersion_IsTheOneWithTheMostMembers()
    {
        var (loaded, resolver) = Demo("""
            namespace Far { public class Thing { } public class Caller { public Near.God? G; } }
            namespace Near
            {
                public class God
                {
                    public int F;
            #if NET10
                    public Far.Thing? T;
            #else
                    public int A() => 1; public int B() => 1; public int C() => 1;
            #endif
                }
            }
            """);

        var found = Assert.Single(FindGodObjectsLogic.Execute(loaded, resolver, null, 1, 2, 1, 1, 1).Types);

        Assert.Equal((4, Net48), (found.MemberCount, found.Project));
    }

    // With a filter, only the selected framework says what a type is.
    [Theory]
    [InlineData("NET10", Net10, Net48, "public static void Main() { }", "public class Lost")]
    [InlineData("NET48", Net48, Net10, "public static void Main() { }", "public class Lost")]
    [InlineData("NET10", Net10, Net48, "public static void Add(this string s) { }", "public static class Lost")]
    [InlineData("NET48", Net48, Net10, "public static void Add(this string s) { }", "public static class Lost")]
    public void FindUnusedSymbols_FilterForOneFramework_IgnoresWhatAnotherMakesOfTheType(
        string symbol, string with, string without, string member, string declaration)
    {
        var (loaded, resolver) = Demo($$"""
            {{declaration}}
            {
            #if {{symbol}}
                {{member}}
            #endif
                public static void Helper() { }
            }
            """);

        Assert.Equal(["Lost"], Names(without));
        Assert.Empty(Names(with));
        Assert.Empty(Names(null));

        IEnumerable<string> Names(string? project) =>
            FindUnusedSymbolsLogic.Execute(loaded, resolver, project, includeInternal: false).Items.Select(i => i.SymbolName);
    }

    // One symbol that a framework uses by reflection is not dead code, whichever framework comes first.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FindUnusedSymbols_MemberFilteredForOneFramework_IsCountedAndNotReported(bool first)
    {
        const string Shared = "public partial class Io { } public class Entry { public static void Main(Io io) { } } namespace System.CodeDom.Compiler { public class GeneratedCodeAttribute(string tool, string version) : System.Attribute; }";
        const string Plain = "public partial class Io { public void Lost() { } }";
        const string Marked = "public partial class Io { [System.CodeDom.Compiler.GeneratedCode(\"t\", \"1\")] public void Lost() { } }";
        var (loaded, resolver) = Valid(RenameTestWorkspace.CreateCompilations(
            (Net10, "Demo", [], [("Demo/Io.cs", Shared), ("Demo/Io.net10.cs", first ? Marked : Plain)]),
            (Net48, "Demo", [], [("Demo/Io.cs", Shared), ("Demo/Io.net48.cs", first ? Plain : Marked)])));

        var (items, counts) = FindUnusedSymbolsLogic.Execute(loaded, resolver, null, includeInternal: false);

        Assert.Empty(items);
        Assert.Equal(1, counts["generated"]);
    }

    // Two declarations of a parameter, but the row has the method's line, so a second one would say the same.
    [Fact]
    public void FindNamingViolations_ParameterTypeDiffersPerFramework_IsOneRow()
    {
        var (loaded, resolver) = Demo("""
            public class Io
            {
                public void Run(
            #if NET48
                    int Value
            #else
                    string Value
            #endif
                    ) { }
            }
            """);

        Assert.Equal([("Value", 3)], FindNamingViolationsLogic.Execute(loaded, resolver, null).Select(f => (f.SymbolName, f.Line)));
    }

    // Two projects can share an assembly name, and even their own name. They are not two frameworks of one project.
    [Theory]
    [InlineData("Lib.Linux", "Lib.Windows")]
    [InlineData("App", "App")]
    public void GetComplexityMetrics_ProjectsWithOneAssemblyName_KeepTheirOwnRows(string first, string second)
    {
        var (loaded, resolver) = SameAssembly(
            (first, "a/P.csproj", "a/Program.cs", Program), (second, "b/P.csproj", "b/Program.cs", Program));

        var found = GetComplexityMetricsLogic.Execute(loaded, resolver, null, threshold: 1);

        Assert.Equal(["a/Program.cs", "b/Program.cs"], found.Select(f => f.File).Order(StringComparer.Ordinal));
    }

    private const string Program = "public class Program { public int Run(int x) { return x; } }";

    private static (LoadedSolution Loaded, SymbolResolver Resolver) SameAssembly(
        params (string Name, string ProjectFile, string FilePath, string Source)[] projects)
    {
        var solution = new AdhocWorkspace().CurrentSolution;
        foreach (var (name, projectFile, filePath, source) in projects)
        {
            var id = ProjectId.CreateNewId();
            solution = solution
                .AddProject(ProjectInfo.Create(
                        id, VersionStamp.Create(), name, "Lib", LanguageNames.CSharp, filePath: projectFile,
                        compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
                    .WithMetadataReferences([TestReferences.CoreLib]))
                .AddDocument(
                    DocumentId.CreateNewId(id), "Program.cs", source, filePath: filePath);
        }

        return Valid(Load(solution));
    }

    private static (LoadedSolution Loaded, SymbolResolver Resolver) Load(Solution solution)
    {
        var loaded = new LoadedSolution
        {
            Solution = solution,
            Compilations = new ConcurrentDictionary<ProjectId, Compilation>(solution.Projects.Select(
                p => KeyValuePair.Create(p.Id, p.GetCompilationAsync().GetAwaiter().GetResult()!))),
        };
        return (loaded, new SymbolResolver(loaded));
    }

    // Choosing the largest version does not reorder types that rank the same.
    [Fact]
    public void FindGodObjects_TypesOfEqualRank_KeepTheirOrder()
    {
        var (loaded, resolver) = Demo("""
            namespace Far { public class Thing { } }
            namespace Near
            {
                public class A { public Far.Thing? T; public int F; public void M() { } }
                public class B { public Far.Thing? T; public int F, G, H, I; public void M() { } }
                public class C { public Far.Thing? T; public int F, G; public void M() { } }
            }
            """);

        var found = FindGodObjectsLogic.Execute(loaded, resolver, null, 1, 1, 1, 1, 1).Types;

        Assert.Equal(["Near.A", "Near.B", "Near.C"], found.Select(t => t.TypeName));
    }

    // The attribute is on the type, and it filters the members of the type too, whichever framework comes first.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FindUnusedSymbols_TypeFilteredForOneFramework_ItsMembersAreNotReported(bool first)
    {
        const string Shared = "namespace System.CodeDom.Compiler { public class GeneratedCodeAttribute(string tool, string version) : System.Attribute; }";
        const string Plain = "public class Gen { public void Lost() { } }";
        const string Marked = "[System.CodeDom.Compiler.GeneratedCode(\"t\", \"1\")] " + Plain;
        var (loaded, resolver) = Valid(RenameTestWorkspace.CreateCompilations(
            (Net10, "Demo", [], [("Demo/Shared.cs", Shared), ("Demo/Gen.net10.cs", first ? Marked : Plain)]),
            (Net48, "Demo", [], [("Demo/Shared.cs", Shared), ("Demo/Gen.net48.cs", first ? Plain : Marked)])));

        var (items, counts) = FindUnusedSymbolsLogic.Execute(loaded, resolver, null, includeInternal: false);

        Assert.Empty(items);
        Assert.Equal(1, counts["generated"]);
    }

    // Only net10.0 configures naming rules, so the built-in ones apply to what net48 compiles.
    [Fact]
    public void FindNamingViolations_RulesConfiguredForOneFramework_LeaveTheOtherToTheBuiltInRules()
    {
        var (demo, _) = Demo("""
            public class Io
            {
            #if NET48
                public void old() { }
            #endif
            }
            """);
        var configured = demo.Solution.Projects.Single(p => p.Name == Net10).Id;
        var (loaded, resolver) = Load(demo.Solution.AddAnalyzerConfigDocument(
            DocumentId.CreateNewId(configured), ".globalconfig", SourceText.From(FieldRules), filePath: "/Demo/.globalconfig"));

        var found = Assert.Single(FindNamingViolationsLogic.Execute(loaded, resolver, null));

        Assert.Equal(("old", Net48, "built-in"), (found.SymbolName, found.Project, found.Source));
    }

    // net48 shares its signature with net10.0 and its declaration with net472, so all three are one member.
    [Fact]
    public void FindUnusedSymbols_MemberSharedThroughAThirdFramework_IsOneRow()
    {
        const string Shared = "public partial class Io { } public class Entry { public static void Main(Io io) { } }";
        const string Old = "public partial class Io { public void Lost(\n#if NET48\n int x\n#else\n long x\n#endif\n) { } }";
        var (loaded, resolver) = Valid(RenameTestWorkspace.CreateCompilations(
            (Net10, "Demo", [], [("Demo/Io.cs", Shared), ("Demo/Io.new.cs", "public partial class Io { public void Lost(int x) { } }")]),
            (Net48, "Demo", ["NET48"], [("Demo/Io.cs", Shared), ("Demo/Io.old.cs", Old)]),
            ("Demo(net9.0)", "Demo", [], [("Demo/Io.cs", Shared), ("Demo/Io.old.cs", Old)])));

        var (items, _) = FindUnusedSymbolsLogic.Execute(loaded, resolver, null, includeInternal: false);

        Assert.Equal(["Io.Lost"], items.Select(i => i.SymbolName));
    }

    // Two projects in different folders can share a name, and only one of them configures the file they share.
    [Fact]
    public void FindNamingViolations_SameNamedProjects_KeepTheirOwnRules()
    {
        (string, string)[] files = [("Shared.cs", "public class Io { public void low() { } }")];
        var (common, _) = Valid(RenameTestWorkspace.CreateCompilations(
            ("Common", "One.Common", [], files), ("Common", "Two.Common", [], files)));
        var configured = common.Solution.Projects.First(p => p.AssemblyName == "One.Common").Id;
        var (loaded, resolver) = Load(common.Solution.AddAnalyzerConfigDocument(
            DocumentId.CreateNewId(configured), ".globalconfig", SourceText.From(FieldRules), filePath: "/One/.globalconfig"));

        var found = Assert.Single(FindNamingViolationsLogic.Execute(loaded, resolver, null));

        Assert.Equal(("low", "built-in"), (found.SymbolName, found.Source));
    }

    private const string FieldRules = """
        is_global = true
        dotnet_naming_rule.fields.symbols = fields
        dotnet_naming_rule.fields.style = camel
        dotnet_naming_rule.fields.severity = warning
        dotnet_naming_symbols.fields.applicable_kinds = field
        dotnet_naming_style.camel.capitalization = camel_case
        """;

    // ---- copies matched whatever the order of the frameworks -------------------------------------------------------

    private static (LoadedSolution Loaded, SymbolResolver Resolver) InOrder(
        int[] order, params (string[] Symbols, (string FilePath, string Source)[] Files)[] frameworks)
        => Valid(RenameTestWorkspace.CreateCompilations(order
            .Select((framework, i) => ($"Demo(net{i + 1}.0)", "Demo", frameworks[framework].Symbols, frameworks[framework].Files))
            .ToArray()));

    public static TheoryData<int[]> Orders => new([[0, 1, 2], [0, 2, 1], [1, 0, 2], [1, 2, 0], [2, 0, 1], [2, 1, 0]]);

    // An entry point in one project says nothing about a type of another project with the same assembly name.
    [Fact]
    public void FindUnusedSymbols_ProjectsWithOneAssemblyName_AreCheckedApart()
    {
        var (loaded, resolver) = SameAssembly(
            ("A", "a/A.csproj", "a/C.cs", "public class C { }"),
            ("B", "b/B.csproj", "b/C.cs", "public class C { public static void Main() { } }"));

        var (items, _) = FindUnusedSymbolsLogic.Execute(loaded, resolver, null, includeInternal: false);

        Assert.Equal([("C", "A")], items.Select(i => (i.SymbolName, i.Project)));
    }

    [Fact]
    public void FindLargeClassesAndGodObjects_ProjectsWithOneAssemblyName_KeepTheirOwnRows()
    {
        const string Source = "namespace Far { public class T { } } namespace Near { public class C { public Far.T? F; public int G; public void M() { } } }";
        var (loaded, resolver) = SameAssembly(("A", "a/A.csproj", "a/C.cs", Source), ("B", "b/B.csproj", "b/C.cs", Source));

        var large = FindLargeClassesLogic.Execute(loaded, resolver, null, maxMembers: 2, maxLines: 100);
        var god = FindGodObjectsLogic.Execute(loaded, resolver, null, 1, 2, 1, 1, 1).Types;

        Assert.Equal(["A", "B"], large.Select(c => c.Project));
        Assert.Equal(["A", "B"], god.Select(c => c.Project));
    }

    // BenchmarkDotNet finds the class by reflection where the attribute is, so the class is no dead code.
    [Theory]
    [InlineData("NET10")]
    [InlineData("NET48")]
    public void FindUnusedSymbols_BenchmarkForOneFramework_IsNotAnUnusedType(string benchmarkOn)
    {
        var (loaded, resolver) = Demo($$"""
            namespace BenchmarkDotNet.Attributes { public class BenchmarkAttribute : System.Attribute { } }
            public class Bench
            {
            #if {{benchmarkOn}}
                [BenchmarkDotNet.Attributes.Benchmark]
            #endif
                public void Run() { }
                public void Lost() { }
            }
            """);

        var (items, counts) = FindUnusedSymbolsLogic.Execute(loaded, resolver, null, includeInternal: false);

        Assert.Equal(["Bench.Lost"], items.Select(i => i.SymbolName).Where(n => n.StartsWith("Bench", StringComparison.Ordinal)));
        Assert.Equal(2, counts["benchmark"]);
    }

    // The first declaration is one member, though #if gives it another parameter. The second one is an overload in net48.
    [Theory]
    [InlineData("NET10")]
    [InlineData("NET48")]
    public void FindUnusedSymbols_OverloadsOfOneFramework_AreEachReported(string overloadedOn)
    {
        var (loaded, resolver) = Demo($$"""
            public class Io
            {
                public void Lost(
            #if {{overloadedOn}}
                    int x
            #else
                    long x
            #endif
                    ) { }
            #if {{overloadedOn}}
                public void Lost(long x) { }
            #endif
            }
            public class Entry { public static void Main(Io io) { } }
            """);

        var (items, _) = FindUnusedSymbolsLogic.Execute(loaded, resolver, null, includeInternal: false);

        Assert.Equal([("Io.Lost", 3), ("Io.Lost", 11)], items.Select(i => (i.SymbolName, i.Line)).Order());
    }

    // One framework compiles both parts of the type, the other two one part each.
    [Theory]
    [MemberData(nameof(Orders))]
    public void FindNamingViolations_PartsOfATypePerFramework_AreOneRow(int[] order)
    {
        var a = ("Demo/A.cs", "public partial class bad { }");
        var b = ("Demo/B.cs", "public partial class bad { }");
        var (loaded, resolver) = InOrder(order, ([], [a]), ([], [b]), ([], [a, b]));

        Assert.Single(FindNamingViolationsLogic.Execute(loaded, resolver, null));
    }

    // The third version shares its place with the second and its signature with the first, also when it scores too low.
    [Theory]
    [MemberData(nameof(Orders))]
    public void GetComplexityMetrics_CopyThatConnectsTwoOthers_MakesThemOneRow(int[] order)
    {
        (string, string)[] files = [("Demo/Code.cs", """
            public class Io
            {
            #if A
                public int M(int x) { if (x == 1) return 1; return 0; }
            #else
                public int M(
            #if B
                    long x
            #else
                    int x
            #endif
                    )
                {
            #if B
                    if (x == 1) return 1;
                    if (x == 2) return 2;
            #endif
                    return 0;
                }
            #endif
            }
            """)];
        var (loaded, resolver) = InOrder(order, (["A"], files), (["B"], files), (["C"], files));

        var row = Assert.Single(GetComplexityMetricsLogic.Execute(loaded, resolver, null, threshold: 2));

        Assert.Equal(3, row.Complexity);
    }

    // A test skeleton can only call a factory that the target framework of the type has.
    [Theory]
    [InlineData("NET10", true)]
    [InlineData("NET48", false)]
    public void GenerateTestSkeleton_FactoryOfAnotherFramework_IsNotCalled(string factoryOn, bool isCalled)
    {
        var (loaded, resolver) = Demo($$"""
            namespace Demo
            {
                public class Svc
                {
                    private Svc() { }
                    public int Run() => 1;
            #if {{factoryOn}}
                    public static Svc Create() => new Svc();
            #endif
                }
            }
            """);

        var skeleton = GenerateTestSkeletonLogic.Execute(loaded, resolver, "Demo.Svc", "xunit");

        Assert.Equal(isCalled, skeleton.Code.Contains("Svc.Create()", StringComparison.Ordinal));
    }

    // Two frameworks give one place different signatures, and the third has an overload that fits either.
    [Theory]
    [MemberData(nameof(Orders))]
    public void OverlappingOverloads_GiveTheSameRowsInEachOrder(int[] order)
    {
        const string Entry = "public class Entry { public static void Main(Io io) { } }";
        var shared = ("Demo/Shared.cs", """
            public class Io
            {
                public void M(
            #if A
                    int x
            #else
                    long x
            #endif
                    ) { }
                public void M(
            #if A
                    long x
            #else
                    bool x
            #endif
                    ) { }
            }
            """);
        var own = ("Demo/Own.cs", "public class Io { public void M(int x) { } public void M(long x) { } }");
        var entry = ("Demo/Entry.cs", Entry);
        var (loaded, resolver) = InOrder(order, (["A"], [shared, entry]), (["B"], [shared, entry]), (["C"], [own, entry]));

        var complex = GetComplexityMetricsLogic.Execute(loaded, resolver, null, threshold: 1);
        var (unused, _) = FindUnusedSymbolsLogic.Execute(loaded, resolver, null, includeInternal: false);

        Assert.Equal(2, complex.Count(c => c.MethodName == "M"));
        Assert.Equal(2, unused.Count(u => u.SymbolName == "Io.M"));
    }

    // A caller of one project's type says nothing about the type of another project with the same assembly name.
    [Fact]
    public void FindGodObjects_ProjectsWithOneAssemblyName_KeepTheirOwnCallers()
    {
        const string Type = "namespace Near { public class C { public int F, G; public void M() { } } }";
        var (loaded, resolver) = SameAssembly(
            ("A", "a/A.csproj", "a/C.cs", Type + " namespace Far { public class Caller { public Near.C? C; } }"),
            ("B", "b/B.csproj", "b/C.cs", Type));

        var found = FindGodObjectsLogic.Execute(loaded, resolver, null, 1, 2, 2, 1, 1).Types;

        Assert.Equal(["A"], found.Select(t => t.Project));
    }

    // Only the second of two same-named projects is a test project.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void FindGodObjects_SameNamedTestProject_DoesNotHideTheProductionProject(int testProject)
    {
        const string Source = "namespace Far { public class T { } } namespace Near { public class C { public Far.T? F; public int G; public void M() { } } }";
        var (common, _) = SameAssembly(("Common", "a/Common.csproj", "a/C.cs", Source), ("Common", "b/Common.csproj", "b/C.cs", Source));
        var tests = common.Solution.Projects.ElementAt(testProject);
        var (loaded, _) = Load(common.Solution);
        loaded = new LoadedSolution
        {
            Solution = common.Solution.AddMetadataReference(
                tests.Id, MetadataReference.CreateFromImage([], filePath: "/packages/xunit.core.dll")),
            Compilations = loaded.Compilations,
        };

        var found = Assert.Single(FindGodObjectsLogic.Execute(loaded, new SymbolResolver(loaded), null, 1, 2, 1, 1, 1).Types);

        Assert.Equal(testProject == 0 ? "b/C.cs" : "a/C.cs", found.FilePath);
    }

    // A call through the base type runs the override, so the framework that has one needs the member.
    [Theory]
    [InlineData("NET10", null)]
    [InlineData("NET48", null)]
    [InlineData("NET10", Net48)]
    [InlineData("NET48", Net10)]
    public void FindUnusedSymbols_OverrideForOneFramework_IsNotReported(string overrideOn, string? project)
    {
        var (loaded, resolver) = Demo($$"""
            public class Base { public virtual void Write() { } }
            public class Buf
            #if {{overrideOn}}
                : Base
            #endif
            {
                public
            #if {{overrideOn}}
                    override
            #endif
                    void Write() { }
                public void Lost() { }
            }
            public class Entry { public static void Main(Buf buf) { ((object)buf).ToString(); } public static void Go(Base b) { b.Write(); } }
            """);

        var (items, _) = FindUnusedSymbolsLogic.Execute(loaded, resolver, project, includeInternal: false);

        Assert.Equal(["Buf.Lost"], items.Select(i => i.SymbolName));
    }

    // The frameworks write the member in files of their own, so only the signature connects the two.
    [Theory]
    [InlineData("public class Buf : Base { public override void Write() { } }")]
    [InlineData("public class Buf : IWrite { public void Write() { } }")]
    public void FindUnusedSymbols_MemberNeededInAnotherFrameworksFile_IsNotReported(string needed)
    {
        var shared = ("Demo/Shared.cs", """
            public interface IWrite { void Write(); }
            public class Base { public virtual void Write() { } }
            public class Entry { public static void Main(Buf buf) { } public static void Go(Base b, IWrite w) { b.Write(); w.Write(); } }
            """);
        var (loaded, resolver) = Valid(RenameTestWorkspace.CreateCompilations(
            (Net10, "Demo", [], [shared, ("Demo/Buf.net10.cs", needed)]),
            (Net48, "Demo", [], [shared, ("Demo/Buf.net48.cs", "public class Buf { public void Write() { } }")])));

        Assert.Empty(FindUnusedSymbolsLogic.Execute(loaded, resolver, null, includeInternal: false).Items);
    }

    // ---- get_project_health ----------------------------------------------------------------------------------------

    // The test project compiles the more complex version of the file it links, and its rows are left out.
    [Fact]
    public void GetProjectHealth_FileLinkedIntoATestProject_StillCountsForTheProductionProject()
    {
        string Method(string extra) => "if (x == 1) return 1; if (x == 2) return 2; if (x == 3) return 3; if (x == 4) return 4; if (x == 5) return 5; "
            + "if (x == 6) return 6; if (x == 7) return 7; if (x == 8) return 8; if (x == 9) return 9; if (x == 10) return 10;\n" + extra;
        (string, string)[] files = [("Shared.cs", $$"""
            public class Io
            {
                public int Parse(int x)
                {
                    {{Method("#if TESTS\n if (x == 11) return 11;\n#endif\n")}}
                    return 0;
                }
            }
            """)];
        var (loaded, _) = Valid(RenameTestWorkspace.CreateCompilations(
            ("App", "App", [], files), ("App.Tests", "App.Tests", ["TESTS"], files)));
        var solution = loaded.Solution;
        var tests = solution.Projects.Single(p => p.Name == "App.Tests");
        solution = solution.AddMetadataReference(
            tests.Id, MetadataReference.CreateFromImage([], filePath: "/packages/xunit.core.dll"));
        loaded = new LoadedSolution { Solution = solution, Compilations = loaded.Compilations };

        var row = Assert.Single(GetProjectHealthLogic.Execute(loaded, new SymbolResolver(loaded), null, 5).Projects);

        Assert.Equal(("App", 1), (row.Project, row.Counts.ComplexityHotspots));
    }

    // ---- attributes and reflection (#884) --------------------------------------------------------------------------

    private static IReadOnlyList<AttributeUsageInfo> Attributes(
        (LoadedSolution Loaded, SymbolResolver Resolver) workspace, string attribute)
        => FindAttributeUsagesLogic.Execute(
            workspace.Loaded, workspace.Resolver, new MetadataSymbolResolver(workspace.Loaded, workspace.Resolver), attribute);

    // The full name takes another path than the simple one.
    [Theory]
    [InlineData("NET48", Net48, "Obsolete")]
    [InlineData("NET10", Net10, "Obsolete")]
    [InlineData("NET48", Net48, "System.ObsoleteAttribute")]
    [InlineData("NET10", Net10, "System.ObsoleteAttribute")]
    public void FindAttributeUsages_AttributeOfOneFramework_IsFoundOnEveryKindOfSymbol(
        string markedOn, string expected, string attribute)
    {
        var mark = $"\n#if {markedOn}\n[System.Obsolete]\n#endif\n";
        var workspace = Demo($$"""
            {{mark}} public class Io
            {
                {{mark}} public Io() { }
                {{mark}} public void Run() { }
                {{mark}} public int Size { get; set; }
                {{mark}} public int Field;
                {{mark}} public event System.Action? Changed;
                public int Half { {{mark}} get { return 1; } }
            }
            """);

        var found = Attributes(workspace, attribute);

        Assert.Equal(
            ["class", "constructor", "event", "field", "method", "method", "property"],
            found.Select(f => f.TargetKind).Order(StringComparer.Ordinal));
        Assert.All(found, f => Assert.Equal(expected, f.Project));
    }

    [Theory]
    [InlineData("class")]
    [InlineData("interface")]
    [InlineData("struct")]
    [InlineData("enum")]
    public void FindAttributeUsages_TypeMarkedInOneFramework_HasItsKind(string kind)
    {
        var workspace = Demo($"#if NET48\n[System.Obsolete]\n#endif\npublic {kind} Io {{ }}");

        Assert.Equal([(kind, "Io", 4, Net48)], Attributes(workspace, "Obsolete").Select(f => (f.TargetKind, f.TargetName, f.Line, f.Project)));
    }

    [Fact]
    public void FindAttributeUsages_ReportsEachBranch_AndSharedCodeOnce()
    {
        var workspace = Demo("""
            using System;
            [Obsolete] public class Io
            {
                [Obsolete] public void Both() { }
            #if NET48
                [Obsolete] public void Old() { }
            #else
                [Obsolete] public void New() { }
            #endif
            }
            """);

        Assert.Equal(
            [(2, Net10), (4, Net10), (6, Net48), (8, Net10)],
            Attributes(workspace, "Obsolete").Select(f => (f.Line, f.Project)).Order());
    }

    // One declaration, though #if gives it another signature or each framework has it in a file of its own.
    [Fact]
    public void FindAttributeUsages_DeclarationDiffersPerFramework_IsOneRow()
    {
        var signature = Demo("""
            public class Io
            {
                [System.Obsolete] public void Run(
            #if NET48
                    int x
            #else
                    long x
            #endif
                    ) { }
            }
            """);
        const string Own = "[System.Obsolete] public class Io { [System.Obsolete] public void Run() { } }";
        var files = Valid(RenameTestWorkspace.CreateCompilations(
            (Net10, "Demo", [], [("Demo/Io.net10.cs", Own)]),
            (Net48, "Demo", [], [("Demo/Io.net48.cs", Own)])));

        Assert.Equal([(3, Net10)], Attributes(signature, "Obsolete").Select(f => (f.Line, f.Project)));
        Assert.Equal([("class", Net10), ("method", Net10)], Attributes(files, "Obsolete").Select(f => (f.TargetKind, f.Project)));
    }

    // A copy without the attribute still says which declaration is which. In the second framework the first declaration has
    // another signature, and the second one has the signature that the first has in the third framework.
    [Theory]
    [MemberData(nameof(Orders))]
    public void FindAttributeUsages_OverloadsMarkedInDifferentFrameworks_AreEachReported(int[] order)
    {
        (string, string)[] files = [("Demo/Io.cs", """
            #if A
            using X = System.Int32;
            using Y = System.Boolean;
            #elif B
            using X = System.Boolean;
            using Y = System.Int64;
            #else
            using X = System.Int64;
            using Y = System.Boolean;
            #endif
            public class Io
            {
            #if !B
                [System.Obsolete]
            #endif
                public void M(X x) { }
            #if B
                [System.Obsolete]
            #endif
                public void M(Y x) { }
            }
            """)];
        var workspace = InOrder(order, (["A"], files), (["B"], files), (["C"], files));

        Assert.Equal([16, 20], Attributes(workspace, "Obsolete").Select(f => f.Line).Order());
    }

    // The framework without the attribute has the place of one copy and the signature of the other, so all are one member.
    [Theory]
    [MemberData(nameof(Orders))]
    public void FindAttributeUsages_CopyWithoutTheAttributeConnectsTwoOthers_IsOneRow(int[] order)
    {
        const string Shared = """
            public class Io
            {
            #if B
                [System.Obsolete]
            #endif
                public void M(
            #if B
                    long x
            #else
                    int x
            #endif
                    ) { }
            }
            """;
        var workspace = InOrder(
            order,
            ([], [("Demo/Own.cs", "public class Io { [System.Obsolete] public void M(int x) { } }")]),
            (["B"], [("Demo/Io.cs", Shared)]),
            (["C"], [("Demo/Io.cs", Shared)]));

        Assert.Single(Attributes(workspace, "Obsolete"));
    }

    // As above, for an accessor that only the implementation of a partial event has.
    [Theory]
    [MemberData(nameof(Orders))]
    public void FindAttributeUsages_PartialEventAccessorConnectsTwoOthers_IsOneRow(int[] order)
    {
        const string Hidden = "[System.Diagnostics.DebuggerHidden]";
        var shared = ("Demo/C.cs", $$"""
            #if B
            using T = System.Int32;
            #else
            using T = System.Int64;
            #endif
            public partial class C
            {
                public partial event System.Action<T> E;
                public partial event System.Action<T> E
                {
            #if C
                    {{Hidden}}
            #endif
                    add { }
                    remove { }
                }
            }
            """);
        var workspace = InOrder(
            order,
            ([], [("Demo/Own.cs", $"public partial class C {{ public event System.Action<int> E {{ {Hidden} add {{ }} remove {{ }} }} }}")]),
            (["B"], [shared]),
            (["C"], [shared]));

        Assert.Single(Attributes(workspace, "DebuggerHidden"));
    }

    // The overloads share an implementation, and the second framework has one more. Only the definitions tell them apart.
    [Theory]
    [InlineData("#if F2\npartial void M(long x);\n#endif\npartial void M(int x);")]
    [InlineData("partial void M(int x);\n#if F2\npartial void M(long x);\n#endif")]
    public void FindAttributeUsages_PartialOverloadsWithASharedImplementation_AreEachReported(string definitions)
    {
        var definition = ("Demo/D.cs", $"public partial class C {{\n{definitions}\n}}");
        var shared = ("Demo/I.cs", """
            #if F2
            using X = System.Int64;
            #else
            using X = System.Int32;
            #endif
            public partial class C { [System.Obsolete] partial void M(X x) { } }
            """);
        var workspace = Valid(RenameTestWorkspace.CreateCompilations(
            (Net10, "Demo", [], [definition, shared]),
            (Net48, "Demo", ["F2"], [definition, shared, ("Demo/Own.cs", "public partial class C { partial void M(int x) { } }")])));

        Assert.Equal(
            [("C.M(int)", Net10), ("C.M(long)", Net48)],
            Attributes(workspace, "Obsolete").Select(f => (f.TargetName, f.Project)).Order());
    }

    // The type has another name in the framework that marks the method first.
    [Fact]
    public void FindAttributeUsages_TypeNameDiffersPerFramework_GivesTheFirstFrameworkWithTheAttribute()
    {
        var shared = ("Demo/C.cs", """
            public partial class
            #if B
                Other
            #else
                Io
            #endif
            {
            #if !A
                [System.Obsolete]
            #endif
                public void M() { }
            }
            """);
        var workspace = InOrder([0, 1, 2], (["A"], [shared]), (["B"], [shared]), (["C"], [shared]));

        Assert.Equal([("Other.M()", "Demo(net2.0)")], Attributes(workspace, "Obsolete").Select(f => (f.TargetName, f.Project)));
    }

    // Members of several blocks with one receiver, marked in the second framework only.
    [Fact]
    public void FindAttributeUsages_ExtensionBlocksInParts_EveryMarkedMemberIsFoundOnce()
    {
        var workspace = Demo("""
            public static class Ext
            {
                extension(int v)
                {
                    [System.Obsolete] public int A() => v;
                }
                extension(int v)
                {
            #if NET48
                    [System.Obsolete]
            #endif
                    public int B() => v;
                }
            }
            """);

        Assert.Equal([(5, Net10), (12, Net48)], Attributes(workspace, "Obsolete").Select(f => (f.Line, f.Project)).Order());
    }

    // A primary constructor has the place of its type, but is another target.
    [Theory]
    [InlineData("NET48")]
    [InlineData("NET10")]
    public void FindAttributeUsages_TypeAndItsPrimaryConstructor_AreTwoTargets(string typeOn)
    {
        var workspace = Demo($$"""
            #if {{typeOn}}
            [System.Obsolete]
            #else
            [method: System.Obsolete]
            #endif
            public class Io(int x) { public int X => x; }
            """);

        Assert.Equal(["class", "constructor"], Attributes(workspace, "Obsolete").Select(f => f.TargetKind).Order(StringComparer.Ordinal));
    }

    /// <summary>Two unrelated projects that each generate a document at <paramref name="path"/>.</summary>
    private static (LoadedSolution Loaded, SymbolResolver Resolver) GeneratedIn(string path, string one, string two)
    {
        var projects = RenameTestWorkspace.CreateCompilations(
            ("One", "One", [], [("One/A.cs", "public class A { }")]), ("Two", "Two", [], [("Two/B.cs", "public class B { }")]));
        return Valid(RenameTestWorkspace.WithGeneratedTree(
            RenameTestWorkspace.WithGeneratedTree(projects, path, one, "One"), path, two, "Two"));
    }

    // Two projects can generate a document with the same path, and their declarations have nothing to do with each other.
    // Nothing in the path or the text needs to say that it is generated.
    [Theory]
    [InlineData("Gen/Out.g.cs")]
    [InlineData("Gen/Out.cs")]
    public void GeneratedDocumentsWithOnePath_KeepTheirOwnRows(string path)
    {
        const string Source = "[System.Obsolete] public class Gen { public static object? M(System.Type t) => t.GetMethod(\"M\"); }";
        var (loaded, resolver) = GeneratedIn(path, $"namespace One {{ {Source} }}", $"namespace Two {{ {Source} }}");

        Assert.Equal(
            [("One.Gen", "One"), ("Two.Gen", "Two")],
            Attributes((loaded, resolver), "Obsolete").Select(f => (f.TargetName, f.Project)).Order());
        Assert.Equal(2, FindReflectionUsageLogic.Execute(loaded, resolver, symbol: null).Count);
    }

    // The attribute is on one part of the type, which only one framework compiles.
    [Fact]
    public void FindAttributeUsages_PartialType_GivesThePartWithTheAttribute()
    {
        const string Part = "public partial class Io { }";
        var workspace = Valid(RenameTestWorkspace.CreateCompilations(
            (Net10, "Demo", [], [("Demo/A.cs", Part)]),
            (Net48, "Demo", [], [("Demo/A.cs", Part), ("Demo/B.cs", Part + "\n[System.Obsolete]\n" + Part)])));

        Assert.Equal([("Demo/B.cs", 3, Net48)], Attributes(workspace, "Obsolete").Select(f => (f.File, f.Line, f.Project)));
    }

    // The attribute is on the implementation, which comes after or before the definition, or is in a file of its own.
    [Theory]
    [InlineData("void M();", "void M() { }")]
    [InlineData("int P { get; }", "int P { get { return 1; } }")]
    [InlineData("int this[int i] { get; }", "int this[int i] { get { return 1; } }")]
    [InlineData("event System.Action E;", "event System.Action E { add { } remove { } }")]
    [InlineData("Io();", "Io() { }")]
    [InlineData("int P { get; }", "int P { [System.Obsolete] get { return 1; } }", "")]
    [InlineData("int P { get; set; }", "int P { get { return 1; } [System.Obsolete] set { } }", "")]
    [InlineData("event System.Action E;", "event System.Action E { [System.Diagnostics.DebuggerHidden] add { } remove { } }", "", "DebuggerHidden")]
    [InlineData("event System.Action E;", "event System.Action E { add { } [System.Diagnostics.DebuggerHidden] remove { } }", "", "DebuggerHidden")]
    public void FindAttributeUsages_PartialMember_GivesThePartWithTheAttribute(
        string definition, string implementation, string mark = "[System.Obsolete] ", string attribute = "Obsolete")
    {
        var body = mark + "partial " + implementation;
        AssertFoundAt("Demo/A.cs", 3, ("Demo/A.cs", $"partial class Io {{\n partial {definition}\n {body}\n}}"));
        AssertFoundAt("Demo/A.cs", 2, ("Demo/A.cs", $"partial class Io {{\n {body}\n partial {definition}\n}}"));
        AssertFoundAt("Demo/B.cs", 1, ("Demo/A.cs", $"partial class Io {{ partial {definition} }}"), ("Demo/B.cs", $"partial class Io {{ {body} }}"));

        void AssertFoundAt(string file, int line, params (string, string)[] files)
        {
            var (loaded, resolver) = Valid(RenameTestWorkspace.Create(RenameTestWorkspaceOptions.PreviewLanguage, files));
            Assert.Equal([(file, line)], Attributes((loaded, resolver), attribute).Select(f => (f.File, f.Line)));
        }
    }

    // Compilations have new ids on every load, which must not decide the project of a shared call site.
    [Fact]
    public void FindObsoleteUsage_SharedCallSite_HasTheSameProjectOnEveryLoad()
    {
        for (var load = 0; load < 10; load++)
        {
            var (loaded, resolver) = Demo("""
                public static class Io { [System.Obsolete] public static void Run() { } }
                public static class Caller { public static void Call() { Io.Run(); } }
                """);

            var group = Assert.Single(FindObsoleteUsageLogic.Execute(loaded, resolver, null, errorOnly: false).Groups);
            Assert.Equal(Net10, Assert.Single(group.Usages).Project);
        }
    }

    // Two projects that link one file share its declarations.
    [Fact]
    public void FindAttributeUsages_FileLinkedIntoTwoProjects_IsOneRow()
    {
        (string, string)[] files = [("Shared.cs", "[System.Obsolete] public class Io { }")];
        var workspace = Valid(RenameTestWorkspace.CreateCompilations(("One", "One", [], files), ("Two", "Two", [], files)));

        Assert.Single(Attributes(workspace, "Obsolete"));
    }

    // It reads the same index.
    [Theory]
    [InlineData("NET48", Net48)]
    [InlineData("NET10", Net10)]
    public void FindObsoleteUsage_SymbolObsoleteForOneFramework_IsFound(string obsoleteOn, string expected)
    {
        var (loaded, resolver) = Demo($$"""
            public static class Io
            {
            #if {{obsoleteOn}}
                [System.Obsolete("old")]
            #endif
                public static void Run() { }
            }
            public static class Caller { public static void Call() { Io.Run(); } }
            """);

        var group = Assert.Single(FindObsoleteUsageLogic.Execute(loaded, resolver, null, errorOnly: false).Groups);

        Assert.Equal(("old", expected), (group.DeprecationMessage, Assert.Single(group.Usages).Project));
    }

    [Fact]
    public void FindReflectionUsage_ReportsEachBranch_AndSharedCodeOnce()
    {
        var (loaded, resolver) = Demo("""
            public static class Io
            {
                public static object? Both() => typeof(Io).GetMethod("Both");
            #if NET48
                public static object? Old() => typeof(Io).GetMethod("Old");
            #else
                public static object? New() => typeof(Io).GetMethod("New");
            #endif
            }
            """);

        var found = FindReflectionUsageLogic.Execute(loaded, resolver, symbol: null);

        Assert.Equal([(3, "Both"), (5, "Old"), (7, "New")], found.Select(f => (f.Line, f.Target)).Order());
    }

    [Fact]
    public void FindReflectionUsage_FileWithoutBranches_IsReportedOnce()
    {
        var (loaded, resolver) = Demo("public static class Io { public static object? Both() => typeof(Io).GetMethod(\"Both\"); }");

        Assert.Single(FindReflectionUsageLogic.Execute(loaded, resolver, symbol: null));
        Assert.Equal(1, Assert.Single(GetProjectHealthLogic.Execute(loaded, resolver, null, 5).Projects).Counts.ReflectionUsages);
    }

    // Calls in one chain start at the same place, and one call can look up another member per framework.
    [Fact]
    public void FindReflectionUsage_CallsAtOnePlace_AreEachReportedOnce()
    {
        var (loaded, resolver) = Demo("""
            public static class Io
            {
                public static object? Chain() => typeof(Io).GetMethod("Both")!.Invoke(null, null);
                public static object? Branch() => typeof(Io).GetMethod(
            #if NET48
                    "Old"
            #else
                    "New"
            #endif
                    );
            }
            """);

        var found = FindReflectionUsageLogic.Execute(loaded, resolver, symbol: null);

        Assert.Equal([(3, "Both"), (3, "null"), (4, "New"), (4, "Old")], found.Select(f => (f.Line, f.Target)).Order());
    }

    // A version differs in its receiver or a later argument too, and its snippet leaves the other version out.
    [Theory]
    [InlineData("System.Activator.CreateInstance(\"Lib\",\n#if NET48\n\"Old\"\n#else\n\"New\"\n#endif\n)",
        "System.Activator.CreateInstance(\"Lib\", \"New\")", "System.Activator.CreateInstance(\"Lib\", \"Old\")")]
    [InlineData("typeof(\n#if NET48\nOld\n#else\nNew\n#endif\n).GetMethod(\"M\")",
        "typeof(New).GetMethod(\"M\")", "typeof(Old).GetMethod(\"M\")")]
    [InlineData("\n#if NET48\ntypeof(Old)\n#else\ntypeof(New)\n#endif\n.GetMethod(\"M\")",
        "typeof(New).GetMethod(\"M\")", "typeof(Old).GetMethod(\"M\")")]
    [InlineData("\n#if NET48\ntypeof(Old)\n#elif NET10\ntypeof(New)\n#endif\n.GetMethod(\"M\")",
        "typeof(New).GetMethod(\"M\")", "typeof(Old).GetMethod(\"M\")")]
    [InlineData("typeof(New).GetMethod(\"M\" +\n#if NET48\n\"Old\"\n#else\n\"New\"\n#endif\n)",
        "typeof(New).GetMethod(\"M\" + \"New\")", "typeof(New).GetMethod(\"M\" + \"Old\")")]
    [InlineData("typeof(New).GetMethod(/* why */\n#pragma warning disable\n\"M\")", "typeof(New).GetMethod(/* why */\n#pragma warning disable\n\"M\")")]
    [InlineData("typeof(New).GetMethod(\n#if NET48\n// a comment\n#endif\n\"M\")", "typeof(New).GetMethod(\"M\")")]
    public void FindReflectionUsage_CallDiffersPerFramework_EachVersionIsReported(string call, params string[] expected)
    {
        var (loaded, resolver) = Demo("public class Old { } public class New { } public static class Io { public static object? Get() =>\n" + call + "; }");

        var found = FindReflectionUsageLogic.Execute(loaded, resolver, symbol: null);

        Assert.Equal(expected, found.Select(f => f.Snippet).Order(StringComparer.Ordinal));
        Assert.All(found, f => Assert.DoesNotContain('#', f.Target));
        Assert.Equal(expected.Count(e => e.Contains("Old", StringComparison.Ordinal)), FindReflectionUsageLogic.Execute(loaded, resolver, "Old").Count);
    }

    // Generated code is reported too, and each framework can generate its own version. The same call at the same place is
    // still one finding, also when the text before it differs.
    [Fact]
    public void FindReflectionUsage_GeneratedPerFramework_EachVersionIsRead()
    {
        const string Path = "Demo/obj/Gen/Out.cs";
        const string Shared = "public static class Gen {\n public static object? A() => typeof(Gen).GetMethod(\"A\");\n";
        var demo = Demo("public class Io { }");
        var first = RenameTestWorkspace.WithGeneratedTree(demo, Path, "// net10.0\n" + Shared + "}", Net10);
        var (loaded, resolver) = Valid(RenameTestWorkspace.WithGeneratedTree(
            first, Path, "// net48\n" + Shared + " public static object? B() => typeof(Gen).GetMethod(\"B\"); }", Net48));

        var found = FindReflectionUsageLogic.Execute(loaded, resolver, symbol: null);

        Assert.Equal(["A", "B"], found.Select(f => f.Target).Order(StringComparer.Ordinal));
        Assert.All(found, f => Assert.True(f.IsGenerated));
    }

    // Each project binds a linked file against its own types, and what both find is one finding.
    [Fact]
    public void FindReflectionUsage_LinkedFile_IsReadForEveryProject()
    {
        const string Shared = "public static class Io { public static object? A() => Own.T.GetMethod(\"A\"); public static object? B() => typeof(Io).GetMethod(\"B\"); }";
        var (loaded, resolver) = Valid(RenameTestWorkspace.CreateCompilations(
            ("One", "One", [], [("Shared.cs", Shared), ("One/Own.cs", "public class Own { public static Own T = new(); public object? GetMethod(string s) => null; }")]),
            ("Two", "Two", [], [("Shared.cs", Shared), ("Two/Own.cs", "public class Own { public static System.Type T = typeof(Own); }")])));

        var found = FindReflectionUsageLogic.Execute(loaded, resolver, symbol: null);

        Assert.Equal(["A", "B"], found.Select(f => f.Target).Order(StringComparer.Ordinal));
    }
}
