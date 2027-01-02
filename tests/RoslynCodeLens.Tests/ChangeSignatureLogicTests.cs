using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using RoslynCodeLens;
using RoslynCodeLens.Models;
using RoslynCodeLens.Tests.Fixtures;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests;

public class ChangeSignatureLogicTests
{
    private static Task<ChangeSignatureResult> RunAsync(
        LoadedSolution loaded, SymbolResolver resolver, string method,
        IReadOnlyList<SignatureOperation> operations,
        bool preview = true, bool force = false,
        CommitWrittenDocuments? commit = null)
        => ChangeSignatureLogic.ExecuteAsync(
            loaded, resolver, method, operations, preview, force, commit, CancellationToken.None);

    /// <summary>Applies preview edits for one file back onto its source, as the rename tests do.</summary>
    private static string ApplyEdits(string source, IEnumerable<TextEdit> edits, string filePath)
    {
        var text = SourceText.From(source);
        var changes = edits
            .Where(e => string.Equals(e.FilePath, filePath, StringComparison.OrdinalIgnoreCase))
            .Select(e => new TextChange(
                TextSpan.FromBounds(
                    text.Lines[e.StartLine - 1].Start + e.StartColumn - 1,
                    text.Lines[e.EndLine - 1].Start + e.EndColumn - 1),
                e.NewText));
        return text.WithChanges(changes).ToString();
    }

    private static (LoadedSolution Loaded, SymbolResolver Resolver) Degrade(
        (LoadedSolution Loaded, SymbolResolver Resolver) workspace)
    {
        var degraded = new LoadedSolution
        {
            Solution = workspace.Loaded.Solution,
            Compilations = workspace.Loaded.Compilations,
            LoadDiagnostics = ["SigProj: metadata reference 'Missing.dll' could not be resolved"],
        };
        return (degraded, new SymbolResolver(degraded));
    }

    // ---------------------------------------------------------------- operations

    private const string TwoParamSource = """
        namespace SigDemo;
        public class Svc
        {
            public int Add(int a, string b) => a;
            public int Use() => Add(1, "x");
        }
        """;

    [Fact]
    public async Task Remove_DropsParameterAndUpdatesCallSites()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", TwoParamSource));

        var result = await RunAsync(loaded, resolver, "Svc.Add",
            [new SignatureOperation("remove", Parameter: "b")]);

        Assert.True(result.Success, result.Message);
        Assert.False(result.Applied);
        var after = ApplyEdits(TwoParamSource, result.Edits, "Svc.cs");
        Assert.Contains("Add(int a)", after, StringComparison.Ordinal);
        Assert.Contains("Add(1)", after, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reorder_RewritesCallSitesInNewOrder()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", TwoParamSource));

        var result = await RunAsync(loaded, resolver, "Svc.Add",
            [new SignatureOperation("reorder", Order: ["b", "a"])]);

        Assert.True(result.Success, result.Message);
        var after = ApplyEdits(TwoParamSource, result.Edits, "Svc.cs");
        Assert.Contains("Add(string b, int a)", after, StringComparison.Ordinal);
        Assert.Contains("Add(\"x\", 1)", after, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reorder_ReportsOldAndNewSignature()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", TwoParamSource));

        var result = await RunAsync(loaded, resolver, "Svc.Add",
            [new SignatureOperation("reorder", Order: ["b", "a"])]);

        Assert.Equal("Add(int a, string b)", result.OldSignature);
        Assert.Equal("Add(string b, int a)", result.NewSignature);
        Assert.Equal("SigDemo.Svc.Add(int, string)", result.Method);
    }

    private const string OneParamSource = """
        using System.Threading;

        namespace SigDemo;
        public class Svc
        {
            public int Add(int a) => a;
            public int Use() => Add(1);
        }
        """;

    /// <summary>
    /// Also the proof for the bridge's positionForTypeBinding choice: the added parameter's type
    /// name is bound/simplified with the file's usings in scope, so `System.Threading.CancellationToken`
    /// renders as `CancellationToken` rather than degrading.
    /// </summary>
    [Fact]
    public async Task Add_InsertsCallSiteValueEverywhere()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", OneParamSource));

        var result = await RunAsync(loaded, resolver, "Svc.Add",
        [
            new SignatureOperation("add",
                Name: "token", Type: "System.Threading.CancellationToken",
                CallSiteValue: "CancellationToken.None"),
        ]);

        Assert.True(result.Success, result.Message);
        var after = ApplyEdits(OneParamSource, result.Edits, "Svc.cs");
        Assert.Contains("CancellationToken token", after, StringComparison.Ordinal);
        Assert.Contains("Add(1, CancellationToken.None)", after, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Add_WithDefault_LeavesExistingCallSitesAlone()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", OneParamSource));

        var result = await RunAsync(loaded, resolver, "Svc.Add",
        [
            new SignatureOperation("add",
                Name: "token", Type: "System.Threading.CancellationToken",
                CallSiteValue: "CancellationToken.None", DefaultValue: "default"),
        ]);

        Assert.True(result.Success, result.Message);
        var after = ApplyEdits(OneParamSource, result.Edits, "Svc.cs");
        Assert.Contains("CancellationToken token = default", after, StringComparison.Ordinal);
        // isRequired:false + CallSiteKind.Omitted ⇒ the existing call keeps its single argument.
        Assert.Contains("Add(1)", after, StringComparison.Ordinal);
        Assert.DoesNotContain("CancellationToken.None", after, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NamedArguments_AreRewritten()
    {
        const string source = """
            namespace SigDemo;
            public class Svc
            {
                public int Add(int a, string b) => a;
                public int Use() => Add(a: 1, b: "x");
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", source));

        var result = await RunAsync(loaded, resolver, "Svc.Add",
            [new SignatureOperation("reorder", Order: ["b", "a"])]);

        Assert.True(result.Success, result.Message);
        var after = ApplyEdits(source, result.Edits, "Svc.cs");
        Assert.Contains("Add(string b, int a)", after, StringComparison.Ordinal);
        Assert.Contains("Add(b: \"x\", a: 1)", after, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Combined_RemoveThenAdd_AppliesInOrder()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", TwoParamSource));

        var result = await RunAsync(loaded, resolver, "Svc.Add",
        [
            new SignatureOperation("remove", Parameter: "b"),
            new SignatureOperation("add", Name: "count", Type: "System.Int32", CallSiteValue: "0"),
        ]);

        Assert.True(result.Success, result.Message);
        var after = ApplyEdits(TwoParamSource, result.Edits, "Svc.cs");
        Assert.Contains("Add(int a, int count)", after, StringComparison.Ordinal);
        Assert.Contains("Add(1, 0)", after, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- added-parameter types

    private const string AmbiguousTypeSource = """
        namespace Left { public class Thing { } }
        namespace Right { public class Thing { } }
        namespace SigDemo
        {
            public class Svc
            {
                public int Add(int a) => a;
                public int Use() => Add(1);
            }
        }
        """;

    [Fact]
    public async Task Add_AmbiguousTypeName_ThrowsInvalidArgumentNamingTheCandidates()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", AmbiguousTypeSource));

        var ex = await Assert.ThrowsAsync<McpToolException>(
            () => RunAsync(loaded, resolver, "SigDemo.Svc.Add",
                [new SignatureOperation("add", Name: "thing", Type: "Thing", CallSiteValue: "null")]));

        Assert.Equal(ToolErrorCode.InvalidArgument, ex.Code);
        Assert.Contains("Left.Thing", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Right.Thing", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Add_QualifiedFormOfAnOtherwiseAmbiguousType_Resolves()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", AmbiguousTypeSource));

        var result = await RunAsync(loaded, resolver, "SigDemo.Svc.Add",
            [new SignatureOperation("add", Name: "thing", Type: "Left.Thing", CallSiteValue: "null")]);

        Assert.True(result.Success, result.Message);
        Assert.DoesNotContain("could not be resolved", result.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Box<T>")]
    [InlineData("SigDemo.Box<T>")]
    [InlineData("Outer.Part<T>")]
    public async Task Add_GenericTypeWhoseTypeParameterIsNotInScope_IsAConflict(string type)
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", """
            namespace SigDemo;
            public class Box<T> { }
            public class Outer { public class Part<T> { } }
            public class Svc { public void Add(int a) { } }
            """));

        var result = await RunAsync(loaded, resolver, "SigDemo.Svc.Add",
            [new SignatureOperation("add", Name: "box", Type: type, CallSiteValue: "null")]);

        Assert.NotEmpty(result.Conflicts);
    }

    /// <summary>
    /// An unresolvable type CANNOT be written as a literal, contrary to what the original code
    /// assumed: CSharpChangeSignatureService.CreateNewParameterSyntax calls
    /// <c>addedParameter.Type.GenerateTypeSyntax()</c> unconditionally, so a null Type
    /// NullReferenceExceptions deep inside Roslyn (surfacing as an opaque Internal error) rather
    /// than degrading. It is therefore refused up front, with the reason stated.
    /// </summary>
    [Fact]
    public async Task Add_UnresolvableType_ThrowsInvalidArgumentRatherThanCrashingRoslyn()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", OneParamSource));

        var ex = await Assert.ThrowsAsync<McpToolException>(
            () => RunAsync(loaded, resolver, "Svc.Add",
                [new SignatureOperation("add", Name: "thing", Type: "Nowhere.NotYetWritten", CallSiteValue: "null")]));

        Assert.Equal(ToolErrorCode.InvalidArgument, ex.Code);
        Assert.Contains("Nowhere.NotYetWritten", ex.Message, StringComparison.Ordinal);
        Assert.Contains("could not be resolved", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Add_KeywordAliasType_Resolves()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", OneParamSource));

        var result = await RunAsync(loaded, resolver, "Svc.Add",
            [new SignatureOperation("add", Name: "count", Type: "int", CallSiteValue: "0")]);

        Assert.True(result.Success, result.Message);
        var after = ApplyEdits(OneParamSource, result.Edits, "Svc.cs");
        Assert.Contains("int count", after, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- cascade

    [Fact]
    public async Task InterfaceImplementation_IsCascaded()
    {
        const string source = """
            namespace SigDemo;
            public interface IGreet
            {
                string Greet(string name, int times);
            }
            public class Greeter : IGreet
            {
                public string Greet(string name, int times) => name;
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(("Greet.cs", source));

        var result = await RunAsync(loaded, resolver, "IGreet.Greet",
            [new SignatureOperation("remove", Parameter: "times")]);

        Assert.True(result.Success, result.Message);
        Assert.Contains(result.CascadedTo, s => s.Contains("Greeter.Greet", StringComparison.Ordinal));
        var after = ApplyEdits(source, result.Edits, "Greet.cs");
        Assert.DoesNotContain("int times", after, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Override_IsCascaded()
    {
        const string source = """
            namespace SigDemo;
            public class Base
            {
                public virtual string Greet(string name, int times) => name;
            }
            public class Derived : Base
            {
                public override string Greet(string name, int times) => name;
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(("Greet.cs", source));

        var result = await RunAsync(loaded, resolver, "Base.Greet",
            [new SignatureOperation("remove", Parameter: "times")]);

        Assert.True(result.Success, result.Message);
        Assert.Contains(result.CascadedTo, s => s.Contains("Derived.Greet", StringComparison.Ordinal));
        var after = ApplyEdits(source, result.Edits, "Greet.cs");
        Assert.DoesNotContain("int times", after, StringComparison.Ordinal);
    }

    /// <summary>
    /// Roslyn cascades across the WHOLE hierarchy, not downward from the target. Targeting a
    /// derived override must therefore report the base it overrides and the sibling overrides
    /// that Roslyn also rewrites — walking only downward reported none of them.
    /// </summary>
    [Fact]
    public async Task DerivedOverrideTarget_CascadesUpToTheBaseAndAcrossToSiblings()
    {
        const string source = """
            namespace SigDemo;
            public class Base
            {
                public virtual string Greet(string name, int times) => name;
            }
            public class Derived : Base
            {
                public override string Greet(string name, int times) => name;
            }
            public class Sibling : Base
            {
                public override string Greet(string name, int times) => name;
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(("Greet.cs", source));

        var result = await RunAsync(loaded, resolver, "Derived.Greet",
            [new SignatureOperation("remove", Parameter: "times")]);

        Assert.True(result.Success, result.Message);
        Assert.Contains(result.CascadedTo, s => s.Contains("Base.Greet", StringComparison.Ordinal));
        Assert.Contains(result.CascadedTo, s => s.Contains("Sibling.Greet", StringComparison.Ordinal));
        // The target itself is not part of its own blast radius.
        Assert.DoesNotContain(result.CascadedTo, s => s.Contains("Derived.Greet", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ImplementationTarget_CascadesUpToTheInterfaceAndAcrossToOtherImplementers()
    {
        const string source = """
            namespace SigDemo;
            public interface IGreet
            {
                string Greet(string name, int times);
            }
            public class First : IGreet
            {
                public string Greet(string name, int times) => name;
            }
            public class Second : IGreet
            {
                public string Greet(string name, int times) => name;
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(("Greet.cs", source));

        var result = await RunAsync(loaded, resolver, "First.Greet",
            [new SignatureOperation("remove", Parameter: "times")]);

        Assert.True(result.Success, result.Message);
        Assert.Contains(result.CascadedTo, s => s.Contains("IGreet.Greet", StringComparison.Ordinal));
        Assert.Contains(result.CascadedTo, s => s.Contains("Second.Greet", StringComparison.Ordinal));
        Assert.DoesNotContain(result.CascadedTo, s => s.Contains("First.Greet", StringComparison.Ordinal));
    }

    private const string ShelfHierarchy = """
        namespace SigDemo;
        public interface IShelf { bool Drop(int id, bool now); }
        public interface IBin { bool Drop(int id, bool now); }
        public class Shelf : IShelf { public virtual bool Drop(int id, bool now) => now; }
        public class TopShelf : Shelf { public override bool Drop(int id, bool now) => base.Drop(id, now); }
        public class HighShelf : TopShelf { public override bool Drop(int id, bool now) => now; }
        public class Crate : IShelf, IBin { public virtual bool Drop(int id, bool now) => now; }
        public class BigCrate : Crate { public override bool Drop(int id, bool now) => now; }
        public class Bin : IBin { bool IBin.Drop(int id, bool now) => now; }
        public class Other { public bool Drop(int id, bool now) => now; }
        """;

    // Crate connects the two interfaces, so each of these methods is rewritten for any of the others (#907).
    private static readonly string[] ShelfMethods =
    [
        "SigDemo.BigCrate.Drop(int, bool)", "SigDemo.Bin.SigDemo.IBin.Drop(int, bool)", "SigDemo.Crate.Drop(int, bool)",
        "SigDemo.HighShelf.Drop(int, bool)", "SigDemo.IBin.Drop(int, bool)", "SigDemo.IShelf.Drop(int, bool)",
        "SigDemo.Shelf.Drop(int, bool)", "SigDemo.TopShelf.Drop(int, bool)",
    ];

    [Theory]
    [InlineData("IShelf")]
    [InlineData("IBin")]
    [InlineData("Shelf")]
    [InlineData("TopShelf")]
    [InlineData("HighShelf")]
    [InlineData("Crate")]
    [InlineData("BigCrate")]
    public async Task Cascade_ListsEveryRewrittenMethod_WhicheverIsTheTarget(string type)
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Shelf.cs", ShelfHierarchy));

        var result = await RunAsync(loaded, resolver, $"{type}.Drop", [new SignatureOperation("reorder", Order: ["now", "id"])]);

        Assert.True(result.Success, result.Message);
        Assert.Equal(ShelfMethods.Where(m => !m.StartsWith($"SigDemo.{type}.", StringComparison.Ordinal)), result.CascadedTo);
        // Lines 2 to 9 declare these methods, and nothing else changes.
        Assert.Equal(Enumerable.Range(2, 8), result.Edits.Select(e => e.StartLine).Distinct().Order());
    }

    [Fact]
    public async Task Cascade_InSeveralTargetFrameworks_LeavesOutTheTarget()
    {
        var (loaded, resolver) = RenameTestWorkspace.CreateMultiTargeted(
            "Demo", [("net9.0", []), ("net10.0", [])], ("Demo/Shelf.cs", ShelfHierarchy));

        var result = await RunAsync(loaded, resolver, "IShelf.Drop", [new SignatureOperation("reorder", Order: ["now", "id"])]);

        Assert.Equal(ShelfMethods.Where(m => !m.StartsWith("SigDemo.IShelf.", StringComparison.Ordinal)), result.CascadedTo);
    }

    [Fact]
    public async Task Cascade_LeavesOutCompiledMembers_WhichCannotBeRewritten()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("ById.cs", """
            namespace SigDemo;
            public class ById : System.Collections.Generic.IEqualityComparer<string>
            {
                public virtual bool Equals(string x, string y) => x == y;
                public int GetHashCode(string obj) => 0;
            }
            public class ByName : ById { public override bool Equals(string x, string y) => x != y; }
            """));

        var result = await RunAsync(loaded, resolver, "ById.Equals", [new SignatureOperation("reorder", Order: ["y", "x"])]);

        Assert.Equal(["SigDemo.ByName.Equals(string, string)"], result.CascadedTo);
    }

    // The copy of the target in another project is the same declaration, also under another name.
    [Theory]
    [InlineData("namespace Demo;")]
    [InlineData("#if BETA\nnamespace B;\n#else\nnamespace Demo;\n#endif")]
    public async Task Cascade_OfAMethodInALinkedFile_LeavesOutItsOtherCopies(string header)
    {
        var shared = header + "\npublic class Widget { public virtual int Run(int left, int right) => left; }";
        var (loaded, resolver) = RenameTestWorkspace.WithPreprocessorSymbols(
            RenameTestWorkspace.CreateCompilations(
                ("Alpha", "Alpha", [], [("Shared.cs", shared)]),
                ("Beta", "Beta", [], [("Shared.cs", shared)])), "Beta", "BETA");

        var result = await RunAsync(loaded, resolver, "Demo.Widget.Run", [new SignatureOperation("reorder", Order: ["right", "left"])]);

        Assert.True(result.Success, result.Message);
        Assert.Empty(result.CascadedTo);
    }

    [Fact]
    public async Task Cascade_OfAConstructor_IsEmpty()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Box.cs", """
            namespace SigDemo;
            public class Box { public Box(int id, bool now) { } }
            public class BigBox : Box { public BigBox() : base(1, true) { } }
            """));

        var result = await RunAsync(loaded, resolver, "Box.Box", [new SignatureOperation("reorder", Order: ["now", "id"])]);

        Assert.True(result.Success, result.Message);
        Assert.Empty(result.CascadedTo);
    }

    [Fact]
    public async Task NoHierarchy_CascadesToNothing()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", TwoParamSource));

        var result = await RunAsync(loaded, resolver, "Svc.Add",
            [new SignatureOperation("remove", Parameter: "b")]);

        Assert.True(result.Success, result.Message);
        Assert.Empty(result.CascadedTo);
    }

    [Fact]
    public async Task ExtensionMethod_ThisParameterPreserved()
    {
        const string source = """
            namespace SigDemo;
            public static class Ext
            {
                public static int Twice(this int value, int factor, string label) => value;
                public static int Use() => 3.Twice(2, "x");
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(("Ext.cs", source));

        var result = await RunAsync(loaded, resolver, "Ext.Twice",
            [new SignatureOperation("reorder", Order: ["value", "label", "factor"])]);

        Assert.True(result.Success, result.Message);
        var after = ApplyEdits(source, result.Edits, "Ext.cs");
        Assert.Contains("Twice(this int value, string label, int factor)", after, StringComparison.Ordinal);
        Assert.Contains("3.Twice(\"x\", 2)", after, StringComparison.Ordinal);
    }

    private const string ExtensionSource = """
        namespace SigDemo;
        public static class Ext
        {
            public static int Twice(this int value, int factor, string label) => value;
            public static int Use() => 3.Twice(2, "x");
        }
        """;

    /// <summary>
    /// The receiver is index 0 by position, not by identity: Roslyn's ParameterConfiguration
    /// re-derives `this` from whatever lands first. A reorder that promotes another parameter
    /// would silently rebind the receiver, so it is refused.
    /// </summary>
    [Fact]
    public async Task ExtensionMethod_ReorderDisplacingReceiver_ThrowsInvalidArgument()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Ext.cs", ExtensionSource));

        var ex = await Assert.ThrowsAsync<McpToolException>(
            () => RunAsync(loaded, resolver, "Ext.Twice",
                [new SignatureOperation("reorder", Order: ["factor", "value", "label"])]));

        Assert.Equal(ToolErrorCode.InvalidArgument, ex.Code);
        Assert.Contains("value", ex.Message, StringComparison.Ordinal);
        Assert.Contains("extension", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExtensionMethod_RemovingReceiver_ThrowsInvalidArgument()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Ext.cs", ExtensionSource));

        var ex = await Assert.ThrowsAsync<McpToolException>(
            () => RunAsync(loaded, resolver, "Ext.Twice",
                [new SignatureOperation("remove", Parameter: "value")]));

        Assert.Equal(ToolErrorCode.InvalidArgument, ex.Code);
        Assert.Contains("extension", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Add_DuplicateParameterName_ThrowsInvalidArgument()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", TwoParamSource));

        var ex = await Assert.ThrowsAsync<McpToolException>(
            () => RunAsync(loaded, resolver, "Svc.Add",
                [new SignatureOperation("add", Name: "a", Type: "System.Int32", CallSiteValue: "0")]));

        Assert.Equal(ToolErrorCode.InvalidArgument, ex.Code);
        Assert.Contains("'a'", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Add_NameDifferingOnlyByCase_IsAllowed()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", TwoParamSource));

        // C# identifiers are case-sensitive, so `A` alongside `a` is legal.
        var result = await RunAsync(loaded, resolver, "Svc.Add",
            [new SignatureOperation("add", Name: "A", Type: "System.Int32", CallSiteValue: "0")]);

        Assert.True(result.Success, result.Message);
    }

    private const string ParamsSource = """
        namespace SigDemo;
        public class Svc
        {
            public int Sum(int a, params int[] rest) => a;
            public int Use() => Sum(1, 2, 3);
        }
        """;

    /// <summary>
    /// Roslyn recognises `params` only on the LAST parameter, so an add that lands after it
    /// would emit CS0231. Refused rather than silently reordered.
    /// </summary>
    [Fact]
    public async Task ParamsMethod_Add_ThrowsInvalidArgument()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", ParamsSource));

        var ex = await Assert.ThrowsAsync<McpToolException>(
            () => RunAsync(loaded, resolver, "Svc.Sum",
                [new SignatureOperation("add", Name: "seed", Type: "System.Int32", CallSiteValue: "0")]));

        Assert.Equal(ToolErrorCode.InvalidArgument, ex.Code);
        Assert.Contains("params", ex.Message, StringComparison.Ordinal);
        Assert.Contains("rest", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ParamsMethod_ReorderMovingParamsOffTheEnd_ThrowsInvalidArgument()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", ParamsSource));

        var ex = await Assert.ThrowsAsync<McpToolException>(
            () => RunAsync(loaded, resolver, "Svc.Sum",
                [new SignatureOperation("reorder", Order: ["rest", "a"])]));

        Assert.Equal(ToolErrorCode.InvalidArgument, ex.Code);
        Assert.Contains("params", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ParamsMethod_RemovingTheParamsArray_IsAllowed()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", ParamsSource));

        var result = await RunAsync(loaded, resolver, "Svc.Sum",
            [new SignatureOperation("remove", Parameter: "rest")]);

        Assert.True(result.Success, result.Message);
    }

    [Theory]
    [InlineData("1st")]
    [InlineData("x, int y")]
    [InlineData("a b")]
    // NOTE: a reserved keyword ("class") is NOT rejected — SyntaxFacts.IsValidIdentifier checks
    // lexical form only, and this deliberately uses the same guard as rename_symbol. Such a name
    // produces parse errors that surface as Conflicts, so it cannot land silently.
    public async Task Add_InvalidIdentifier_ThrowsInvalidArgument(string name)
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", TwoParamSource));

        var ex = await Assert.ThrowsAsync<McpToolException>(
            () => RunAsync(loaded, resolver, "Svc.Add",
                [new SignatureOperation("add", Name: name, Type: "System.Int32", CallSiteValue: "0")]));

        Assert.Equal(ToolErrorCode.InvalidArgument, ex.Code);
        Assert.Contains("identifier", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------- conflicts

    private const string BodyUsesParamSource = """
        namespace SigDemo;
        public class Svc
        {
            public int Add(int a, string b) => a + b.Length;
            public int Use() => Add(1, "x");
        }
        """;

    [Fact]
    public async Task RemovedParameterStillUsed_ProducesConflict()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", BodyUsesParamSource));

        var result = await RunAsync(loaded, resolver, "Svc.Add",
            [new SignatureOperation("remove", Parameter: "b")]);

        Assert.True(result.Success, result.Message);
        // The body still says `b.Length` after `b` is gone: CS0103 (name does not exist).
        var conflict = Assert.Single(result.Conflicts);
        Assert.Equal("CS0103", conflict.Id);
        Assert.Contains("b", conflict.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RemovedParameterStillUsed_Apply_RefusesWithoutForce()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", BodyUsesParamSource));

        var result = await RunAsync(loaded, resolver, "Svc.Add",
            [new SignatureOperation("remove", Parameter: "b")], preview: false);

        Assert.False(result.Success);
        Assert.False(result.Applied);
        Assert.NotEmpty(result.Conflicts);
        Assert.Contains("force", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------- resolution errors

    [Fact]
    public async Task Overloads_AreAmbiguous()
    {
        const string source = """
            namespace SigDemo;
            public class Svc
            {
                public int Add(int a) => a;
                public int Add(int a, string b) => a;
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", source));

        var ex = await Assert.ThrowsAsync<McpToolException>(
            () => RunAsync(loaded, resolver, "Svc.Add",
                [new SignatureOperation("remove", Parameter: "a")]));

        Assert.Equal(ToolErrorCode.AmbiguousMatch, ex.Code);
        Assert.Contains("Add(int, string)", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConstructorOfALaterTargetFramework_IsAnAmbiguousOverload()
    {
        // Widget(int) exists only in net9.0; net10.0 comes first in stable order and holds the indexed Widget. Picking
        // Widget(string) alone would silently skip the other constructor.
        const string source = """
            namespace A;
            public class Widget
            {
                public Widget(string name) { }
            #if NET9_0
                public Widget(int size) { }
            #endif
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.CreateMultiTargeted(
            "Alpha", [("net9.0", ["NET9_0"]), ("net10.0", ["NET10_0"])], ("Alpha/Widget.cs", source));

        var ex = await Assert.ThrowsAsync<McpToolException>(
            () => RunAsync(loaded, resolver, "A.Widget.Widget", [new SignatureOperation("remove", Parameter: "name")]));

        Assert.Equal(ToolErrorCode.AmbiguousMatch, ex.Code);
        Assert.Contains("A.Widget.Widget(string)", ex.Message, StringComparison.Ordinal);
        Assert.Contains("A.Widget.Widget(int)", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// One declaration of Run whose parameter names #if swaps in net9.0. The type index holds net10.0's Widget, so the
    /// net9.0 copy is reachable only as a target-framework counterpart; a positional rewrite of either list would be
    /// wrong for the other.
    /// </summary>
    /// <param name="symbols">The target frameworks' symbols; without NET10_0 Run is absent from the indexed instance.</param>
    [Theory]
    [InlineData("NET8_0 || NET9_0 || NET10_0")]
    [InlineData("NET8_0 || NET9_0")]
    public async Task ParameterNamesSwappedInALaterTargetFramework_AreInconsistent(string symbols)
    {
        var source = $$"""
            namespace A;
            public class Widget
            {
            #if {{symbols}}
            #if NET9_0
                public void Run(int right, int left) { }
            #else
                public void Run(int left, int right) { }
            #endif
            #endif
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.CreateMultiTargeted(
            "Alpha", [("net8.0", ["NET8_0"]), ("net9.0", ["NET9_0"]), ("net10.0", ["NET10_0"])], ("Alpha/Widget.cs", source));

        var ex = await Assert.ThrowsAsync<McpToolException>(
            () => RunAsync(loaded, resolver, "A.Widget.Run", [new SignatureOperation("remove", Parameter: "left")]));

        Assert.Equal(ToolErrorCode.AmbiguousMatch, ex.Code);
        Assert.Contains("inconsistent parameter lists", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConstructorOfATypeDeclaredPerTargetFramework_IsAnAmbiguousOverload()
    {
        // Each target framework compiles its own declaration of Widget, so the two instances share no declaration.
        const string source = """
            namespace A;
            #if NET9_0
            public class Widget
            {
                public Widget(string name) { }
                public Widget(int size) { }
            }
            #else
            public class Widget
            {
                public Widget(string name) { }
            }
            #endif
            """;
        var (loaded, resolver) = RenameTestWorkspace.CreateMultiTargeted(
            "Alpha", [("net9.0", ["NET9_0"]), ("net10.0", ["NET10_0"])], ("Alpha/Widget.cs", source));

        var ex = await Assert.ThrowsAsync<McpToolException>(
            () => RunAsync(loaded, resolver, "A.Widget.Widget", [new SignatureOperation("remove", Parameter: "name")]));

        Assert.Equal(ToolErrorCode.AmbiguousMatch, ex.Code);
        Assert.Contains("A.Widget.Widget(int)", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LinkedOnlyThroughAnotherProjectsLaterTargetFramework_IsAnAmbiguousOverload()
    {
        // Shared.cs compiles as A.Widget in Alpha and as B.Widget, with one more constructor, in Beta's net9.0. Beta's
        // net10.0 is the indexed instance of B.Widget, and it declares the type in its own file, so only the net9.0
        // copy shares Alpha's declaration.
        const string shared = """
            #if NET9_0
            namespace B;
            #else
            namespace A;
            #endif
            public class Widget
            {
                public Widget(string name) { }
            #if NET9_0
                public Widget(int size) { }
            #endif
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.CreateCompilations(
            ("Alpha", "Alpha", [], [("Shared/Widget.cs", shared)]),
            ("Beta(net9.0)", "Beta", ["NET9_0"], [("Shared/Widget.cs", shared)]),
            ("Beta(net10.0)", "Beta", ["NET10_0"], [("Beta/Widget.cs", "namespace B; public class Widget { }")]));

        var ex = await Assert.ThrowsAsync<McpToolException>(
            () => RunAsync(loaded, resolver, "A.Widget.Widget", [new SignatureOperation("remove", Parameter: "name")]));

        Assert.Equal(ToolErrorCode.AmbiguousMatch, ex.Code);
        Assert.Contains("Widget(int)", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ambiguous_TypeShadowsQualifiedMethod_OffersOnlyReusableSelectors()
    {
        // Gamma's type Api.Helper.Common would capture a retry with "Api.Helper.Common", so that name is not offered;
        // Alpha's method is listed with its origin. "Other.Helper.Common" selects Beta's method on a retry.
        var (loaded, resolver) = RenameTestWorkspace.Create(
            ("Alpha", [("Alpha.cs", "namespace Api; public class Helper { public int Common() => 1; }")]),
            ("Beta", [("Beta.cs", "namespace Other; public class Helper { public int Common() => 2; }")]),
            ("Gamma", [("Gamma.cs", "namespace Api.Helper; public class Common { }")]));

        var ex = await Assert.ThrowsAsync<McpToolException>(
            () => RunAsync(loaded, resolver, "Helper.Common", [new SignatureOperation("add", Name: "x", Type: "int")]));

        Assert.Equal(ToolErrorCode.AmbiguousMatch, ex.Code);
        Assert.Contains("Api.Helper.Common() (project Alpha), Other.Helper.Common.", ex.Message, StringComparison.Ordinal);
        var retry = ChangeSignatureLogic.ResolveMethod(resolver, "Other.Helper.Common");
        Assert.Equal("Other.Helper", retry.ContainingType.ToDisplayString());
    }

    /// <summary>
    /// Both synthesized Equals overloads point their declaration at the record's name; sharing that location does not
    /// make them one declaration.
    /// </summary>
    /// <param name="record">The record's name; <c>Object</c> differs from the type of <c>Equals(object?)</c> only in its
    /// namespace.</param>
    [Theory]
    [InlineData("Shipment")]
    [InlineData("Object")]
    public async Task SynthesizedRecordEquals_AreAmbiguousOverloads(string record)
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(
            ($"{record}.cs", $"namespace SigDemo; public record {record}(int Id);"));

        var ex = await Assert.ThrowsAsync<McpToolException>(
            () => RunAsync(loaded, resolver, $"SigDemo.{record}.Equals",
                [new SignatureOperation("remove", Parameter: "obj")]));

        Assert.Equal(ToolErrorCode.AmbiguousMatch, ex.Code);
        Assert.Equal(
            $"'SigDemo.{record}.Equals' matched 2 overloads: SigDemo.{record}.Equals(SigDemo.{record}?), "
                + $"SigDemo.{record}.Equals(object?). change_signature edits one overload — qualify the call or rename it first.",
            ex.Message);
    }

    [Fact]
    public async Task MethodOfFullNameDeclaredInTwoProjects_IsAmbiguousNamingTheProjects()
    {
        // Not two overloads: two methods of two distinct types that share a full name.
        var (loaded, resolver) = RenameTestWorkspace.Create(
            ("Alpha", [("Alpha/Helper.cs", "namespace Duplicate; public class Helper { public int Common(int a) => a; }")]),
            ("Beta", [("Beta/Helper.cs", "namespace Duplicate; public class Helper { public int Common(int a) => a; }")]));

        var ex = await Assert.ThrowsAsync<McpToolException>(
            () => RunAsync(loaded, resolver, "Duplicate.Helper.Common",
                [new SignatureOperation("remove", Parameter: "a")]));

        Assert.Equal(ToolErrorCode.AmbiguousMatch, ex.Code);
        Assert.Equal(
            "'Duplicate.Helper.Common' matched 2 distinct symbols: Duplicate.Helper.Common(int) (project Alpha), "
                + "Duplicate.Helper.Common(int) (project Beta). "
                + "Candidates marked with their origin cannot be selected by the listed name.",
            ex.Message);
    }

    [Fact]
    public async Task PartialMethodWithDefinitionPerProjectAndLinkedImplementation_RewritesEveryPartAndCallSite()
    {
        // The definitions do not point at the linked implementation, yet it makes the projects' methods one target.
        const string alpha = "namespace Demo; public partial class Helper { public partial int Compute(int value, int other); }";
        const string beta = "namespace Demo; public partial class Helper { public partial int Compute(int value, int other); "
            + "public int Beta() => Compute(3, 4); }";
        const string shared = "namespace Demo; public partial class Helper { public partial int Compute(int value, int other) => value; "
            + "public int Use() => Compute(1, 2); }";
        var (loaded, resolver) = RenameTestWorkspace.Create(
            ("Alpha", [("Alpha/Helper.cs", alpha), ("Shared/Helper.Impl.cs", shared)]),
            ("Beta", [("Beta/Helper.cs", beta), ("Shared/Helper.Impl.cs", shared)]));

        var result = await RunAsync(loaded, resolver, "Demo.Helper.Compute",
            [new SignatureOperation("remove", Parameter: "other")]);

        Assert.True(result.Success, result.Message);
        Assert.Equal(3, result.FilesChanged);
        // The linked file is one document per project; its change is reported once.
        var originals = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Alpha/Helper.cs"] = alpha, ["Beta/Helper.cs"] = beta, ["Shared/Helper.Impl.cs"] = shared,
        };
        Assert.Equal(
            [
                ("Alpha/Helper.cs", "namespace Demo; public partial class Helper { public partial int Compute(int value); }"),
                ("Beta/Helper.cs", "namespace Demo; public partial class Helper { public partial int Compute(int value); "
                    + "public int Beta() => Compute(3); }"),
                ("Shared/Helper.Impl.cs", "namespace Demo; public partial class Helper { public partial int Compute(int value) => value; "
                    + "public int Use() => Compute(1); }"),
            ],
            TextEdits.ApplyPerFile(result.Edits, path => originals[path]));
    }

    [Fact]
    public async Task LinkedPartialOverloadsConnectedByAnotherProject_AreAmbiguousOverloads()
    {
        // Input is int in Alpha and string in Beta. Alpha's own file completes its two overloads, each with one part in the
        // linked file; Beta's single Run(string) has both linked parts and so shares a declaration with each of Alpha's.
        const string shared = "namespace Demo; public partial class Helper { public partial void Run(Input value); public partial void Run(string value) { } }";
        var (loaded, resolver) = RenameTestWorkspace.Create(
            ("Alpha", [("Shared.cs", shared), ("Alpha.cs", "global using Input = System.Int32; namespace Demo; "
                + "public partial class Helper { public partial void Run(int value) { } public partial void Run(string value); }")]),
            ("Beta", [("Shared.cs", shared), ("Beta.cs", "global using Input = System.String;")]));

        var ex = await Assert.ThrowsAsync<McpToolException>(() => RunAsync(loaded, resolver, "Demo.Helper.Run",
            [new SignatureOperation("remove", Parameter: "value")]));
        Assert.Equal(ToolErrorCode.AmbiguousMatch, ex.Code);
        Assert.Equal(
            "'Demo.Helper.Run' matched 2 overloads: Demo.Helper.Run(int), Demo.Helper.Run(string). "
                + "change_signature edits one overload — qualify the call or rename it first.",
            ex.Message);
    }

    [Fact]
    public void ResolveMethod_LinkedPartialTypeWithSameOverloadPerProject_NamesEachProject()
    {
        // Run(string) is linked and so one declaration; each project adds its own Run(int), which only the project tells apart.
        const string own = "namespace Demo; public partial class Helper { public void Run(int value) { } }";
        const string shared = "namespace Demo; public partial class Helper { public void Run(string value) { } }";
        var (_, resolver) = RenameTestWorkspace.Create(
            ("Alpha", [("Shared/Helper.cs", shared), ("Alpha/Helper.Alpha.cs", own)]),
            ("Beta", [("Shared/Helper.cs", shared), ("Beta/Helper.Beta.cs", own)]));

        var ex = Assert.Throws<McpToolException>(() => ChangeSignatureLogic.ResolveMethod(resolver, "Demo.Helper.Run"));

        Assert.Equal(ToolErrorCode.AmbiguousMatch, ex.Code);
        Assert.Equal(
            "'Demo.Helper.Run' matched 3 overloads: Demo.Helper.Run(int) (project Alpha), Demo.Helper.Run(int) (project Beta), "
                + "Demo.Helper.Run(string). change_signature edits one overload — qualify the call or rename it first.",
            ex.Message);
        Assert.Equal(
            """{"overloads":["Demo.Helper.Run(int) (project Alpha)","Demo.Helper.Run(int) (project Beta)","Demo.Helper.Run(string)"]}""",
            System.Text.Json.JsonSerializer.Serialize(ex.Details));
    }

    [Fact]
    public async Task Execute_LinkedImplementationWithSwappedParameterNames_RefusesRemoval()
    {
        const string shared = "namespace Demo; public partial class Helper { public partial int Compute(int left, int right) => 0; }";
        var (loaded, resolver) = RenameTestWorkspace.Create(
            ("Alpha", [("Alpha.cs", "namespace Demo; public partial class Helper { public partial int Compute(int left, int right); }"),
                ("Shared.cs", shared)]),
            ("Beta", [("Beta.cs", "namespace Demo; public partial class Helper { public partial int Compute(int right, int left); }"),
                ("Shared.cs", shared)]));

        var ex = await Assert.ThrowsAsync<McpToolException>(() => RunAsync(loaded, resolver, "Demo.Helper.Compute",
            [new SignatureOperation("remove", Parameter: "left")]));
        Assert.Equal(ToolErrorCode.AmbiguousMatch, ex.Code);
        Assert.Equal("'Demo.Helper.Compute' has inconsistent parameter lists across linked declarations: Alpha (left, right), Beta (right, left).", ex.Message);
    }

    [Fact]
    public async Task Execute_LinkedDeclarationWithParamsInOneProject_RefusesReorder()
    {
        // Only Beta compiles the params modifier, so moving 'rest' to the front is valid in Alpha but leaves Beta with a
        // params array that is not last.
        const string shared = """
            namespace Demo;
            public class Helper
            {
                public int Compute(int first,
            #if BETA
                    params
            #endif
                    int[] rest) => 0;
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.WithPreprocessorSymbols(
            RenameTestWorkspace.Create(("Alpha", [("Shared.cs", shared)]), ("Beta", [("Shared.cs", shared)])), "Beta", "BETA");

        var ex = await Assert.ThrowsAsync<McpToolException>(() => RunAsync(loaded, resolver, "Demo.Helper.Compute",
            [new SignatureOperation("reorder", Order: ["rest", "first"])]));
        Assert.Equal(ToolErrorCode.AmbiguousMatch, ex.Code);
        Assert.Equal("'Demo.Helper.Compute' has inconsistent parameter lists across linked declarations: Alpha (first, rest), Beta (first, params rest).", ex.Message);
    }

    [Fact]
    public async Task Execute_LinkedFileCompiledIntoTwoNamespacesWithSwappedParameterNames_RefusesRemoval()
    {
        // The linked file compiles into A in Alpha and into B in Beta, so the qualified request finds only Alpha's instance
        // of the declaration; Beta's must be compared all the same.
        const string shared = """
            #if BETA
            namespace B;
            #else
            namespace A;
            #endif
            public class Widget
            {
                public int Run(
            #if BETA
                    int right, int left
            #else
                    int left, int right
            #endif
                    ) => 0;
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.WithPreprocessorSymbols(
            RenameTestWorkspace.Create(("Alpha", [("Shared.cs", shared)]), ("Beta", [("Shared.cs", shared)])), "Beta", "BETA");

        var ex = await Assert.ThrowsAsync<McpToolException>(() => RunAsync(loaded, resolver, "A.Widget.Run",
            [new SignatureOperation("remove", Parameter: "left")]));
        Assert.Equal(ToolErrorCode.AmbiguousMatch, ex.Code);
        Assert.Equal("'A.Widget.Run' has inconsistent parameter lists across linked declarations: Alpha (left, right), Beta (right, left).", ex.Message);
    }

    [Fact]
    public async Task Execute_LinkedExtensionMethodWithReceiverInOneProject_RefusesReorder()
    {
        // Only Beta compiles the method as an extension method, so moving 'factor' to the front is valid in Alpha but displaces
        // Beta's receiver.
        const string shared = """
            namespace Demo;
            public static class Helper
            {
                public static int Scale(
            #if BETA
                    this
            #endif
                    int value, int factor) => value * factor;
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.WithPreprocessorSymbols(
            RenameTestWorkspace.Create(("Alpha", [("Shared.cs", shared)]), ("Beta", [("Shared.cs", shared)])), "Beta", "BETA");

        var ex = await Assert.ThrowsAsync<McpToolException>(() => RunAsync(loaded, resolver, "Demo.Helper.Scale",
            [new SignatureOperation("reorder", Order: ["factor", "value"])]));
        Assert.Equal(ToolErrorCode.AmbiguousMatch, ex.Code);
        Assert.Equal("'Demo.Helper.Scale' has inconsistent parameter lists across linked declarations: Alpha (value, factor), Beta (this value, factor).", ex.Message);
    }

    [Fact]
    public async Task ConstructorOfFullNameDeclaredInTwoProjects_IsAmbiguousNamingTheProjects()
    {
        const string helper = "namespace Duplicate; public class Helper { public Helper(int a) { } }";
        var (loaded, resolver) = RenameTestWorkspace.Create(
            ("Alpha", [("Alpha/Helper.cs", helper)]),
            ("Beta", [("Beta/Helper.cs", helper)]));

        var ex = await Assert.ThrowsAsync<McpToolException>(
            () => RunAsync(loaded, resolver, "Helper.Helper",
                [new SignatureOperation("remove", Parameter: "a")]));

        Assert.Equal(ToolErrorCode.AmbiguousMatch, ex.Code);
        Assert.Equal(
            "'Helper.Helper' matched 2 types: Duplicate.Helper (project Alpha), Duplicate.Helper (project Beta). "
                + "Candidates marked with their origin cannot be selected by the listed name.",
            ex.Message);
    }

    // The same file path in two projects stands for a file linked into both: one declaration compiled twice.
    [Theory]
    [InlineData("Shared.Widget")]
    [InlineData("Shared.Widget.Widget")]
    public void ResolveMethod_ConstructorInLinkedFile_ReturnsTheOneConstructor(string name)
    {
        const string widget = "namespace Shared; public class Widget { public Widget(int size) { } }";
        var (_, resolver) = RenameTestWorkspace.Create(
            ("Alpha", [("Shared/Widget.cs", widget)]),
            ("Beta", [("Shared/Widget.cs", widget)]));

        var ctor = ChangeSignatureLogic.ResolveMethod(resolver, name);

        Assert.Equal("Shared.Widget.Widget(int)", ctor.ToDisplayString());
    }

    [Fact]
    public void ResolveMethod_PartialTypeWithLinkedPart_ReturnsItsConstructor()
    {
        // Each project lists its own part first, so the two copies of the type start at different declarations
        // and are one type only through the linked part.
        const string shared = "namespace Shared; public partial class Widget { public Widget(int size) { } }";
        var (_, resolver) = RenameTestWorkspace.Create(
            ("Alpha", [("Alpha/Widget.Alpha.cs", "namespace Shared; public partial class Widget { }"), ("Shared/Widget.cs", shared)]),
            ("Beta", [("Beta/Widget.Beta.cs", "namespace Shared; public partial class Widget { }"), ("Shared/Widget.cs", shared)]));

        var ctor = ChangeSignatureLogic.ResolveMethod(resolver, "Shared.Widget");

        Assert.Equal("Shared.Widget.Widget(int)", ctor.ToDisplayString());
    }

    /// <summary>
    /// Only the empty part is linked; each project declares its own constructor, so the one type has two of them and
    /// neither may be picked for the caller.
    /// </summary>
    /// <param name="name">The type form or the constructor form of the request.</param>
    [Theory]
    [InlineData("Shared.Widget")]
    [InlineData("Shared.Widget.Widget")]
    public void ResolveMethod_LinkedPartialTypeWithConstructorPerProject_IsAmbiguous(string name)
    {
        const string shared = "namespace Shared; public partial class Widget { }";
        var (_, resolver) = RenameTestWorkspace.Create(
            ("Alpha", [("Shared/Widget.cs", shared), ("Alpha/Widget.Alpha.cs", "namespace Shared; public partial class Widget { public Widget(int size) { } }")]),
            ("Beta", [("Shared/Widget.cs", shared), ("Beta/Widget.Beta.cs", "namespace Shared; public partial class Widget { public Widget(string name) { } }")]));

        var ex = Assert.Throws<McpToolException>(() => ChangeSignatureLogic.ResolveMethod(resolver, name));

        Assert.Equal(ToolErrorCode.AmbiguousMatch, ex.Code);
        Assert.Equal(
            $"'{name}' has 2 constructors: Shared.Widget.Widget(int), Shared.Widget.Widget(string). change_signature edits one "
                + "constructor, and a type without a primary constructor does not say which one is meant.",
            ex.Message);
    }

    [Fact]
    public void ResolveMethod_LinkedPartialTypeWithPrimaryConstructorPerProject_IsAmbiguous()
    {
        // Each project gives the type a different parameter list on its own part, so the primary constructor does not
        // say which constructor is meant either.
        const string shared = "namespace Shared; public partial class Widget { }";
        var (_, resolver) = RenameTestWorkspace.Create(
            ("Alpha", [("Shared/Widget.cs", shared), ("Alpha/Widget.Alpha.cs", "namespace Shared; public partial class Widget(int size) { }")]),
            ("Beta", [("Shared/Widget.cs", shared), ("Beta/Widget.Beta.cs", "namespace Shared; public partial class Widget(string name) { }")]));

        var ex = Assert.Throws<McpToolException>(() => ChangeSignatureLogic.ResolveMethod(resolver, "Shared.Widget"));

        Assert.Equal(ToolErrorCode.AmbiguousMatch, ex.Code);
        Assert.Equal(
            "'Shared.Widget' has 2 constructors: Shared.Widget.Widget(int), Shared.Widget.Widget(string). change_signature edits one "
                + "constructor, and the type's projects declare different constructors.",
            ex.Message);
    }

    [Fact]
    public void ResolveMethod_LinkedPartialTypeWithSameConstructorPerProject_NamesEachProject()
    {
        // Both projects declare the same signature on their own part, so only the project tells the two constructors apart.
        const string shared = "namespace Shared; public partial class Widget { }";
        const string own = "namespace Shared; public partial class Widget { public Widget(int size) { } }";
        var (_, resolver) = RenameTestWorkspace.Create(
            ("Alpha", [("Shared/Widget.cs", shared), ("Alpha/Widget.Alpha.cs", own)]),
            ("Beta", [("Shared/Widget.cs", shared), ("Beta/Widget.Beta.cs", own)]));

        var ex = Assert.Throws<McpToolException>(() => ChangeSignatureLogic.ResolveMethod(resolver, "Shared.Widget"));

        Assert.Equal(ToolErrorCode.AmbiguousMatch, ex.Code);
        Assert.Equal(
            "'Shared.Widget' has 2 constructors: Shared.Widget.Widget(int) (project Alpha), Shared.Widget.Widget(int) (project Beta). "
                + "change_signature edits one constructor, and a type without a primary constructor does not say which one is meant.",
            ex.Message);
        Assert.Equal(
            """{"overloads":["Shared.Widget.Widget(int) (project Alpha)","Shared.Widget.Widget(int) (project Beta)"]}""",
            System.Text.Json.JsonSerializer.Serialize(ex.Details));
    }

    /// <summary>
    /// The linked file compiles into A in Alpha and into B in Beta, and only Beta compiles the <c>params</c> modifier. The
    /// qualified request finds only Alpha's instance of the type, but Beta's constructor must be compared all the same.
    /// </summary>
    /// <param name="name">The type form or the constructor form of the request.</param>
    /// <param name="declaration">An ordinary constructor or a primary constructor.</param>
    [Theory]
    [InlineData("A.Widget", "public class Widget { public Widget(PARAMS int[] sizes) { } }")]
    [InlineData("A.Widget.Widget", "public class Widget { public Widget(PARAMS int[] sizes) { } }")]
    [InlineData("A.Widget", "public class Widget(PARAMS int[] sizes) { }")]
    public void ResolveMethod_LinkedFileCompiledIntoTwoNamespacesWithParamsInOneProject_IsAmbiguous(string name, string declaration)
    {
        var shared = "#if BETA\nnamespace B;\n#else\nnamespace A;\n#endif\n"
            + declaration.Replace("PARAMS", "\n#if BETA\nparams\n#endif\n", StringComparison.Ordinal);
        var (_, resolver) = RenameTestWorkspace.WithPreprocessorSymbols(
            RenameTestWorkspace.Create(("Alpha", [("Shared.cs", shared)]), ("Beta", [("Shared.cs", shared)])), "Beta", "BETA");

        var ex = Assert.Throws<McpToolException>(() => ChangeSignatureLogic.ResolveMethod(resolver, name));

        Assert.Equal(ToolErrorCode.AmbiguousMatch, ex.Code);
        Assert.Equal($"'{name}' has inconsistent parameter lists across linked declarations: Alpha (sizes), Beta (params sizes).", ex.Message);
    }

    [Fact]
    public async Task UnknownMethod_ThrowsSymbolNotFound()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", TwoParamSource));

        var ex = await Assert.ThrowsAsync<McpToolException>(
            () => RunAsync(loaded, resolver, "Svc.NoSuchMethod",
                [new SignatureOperation("remove", Parameter: "a")]));

        Assert.Equal(ToolErrorCode.SymbolNotFound, ex.Code);
    }

    [Fact]
    public async Task NonMethodTarget_ThrowsInvalidArgument()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", TwoParamSource));

        var ex = await Assert.ThrowsAsync<McpToolException>(
            () => RunAsync(loaded, resolver, "Svc",
                [new SignatureOperation("remove", Parameter: "a")]));

        Assert.Equal(ToolErrorCode.InvalidArgument, ex.Code);
    }

    [Fact]
    public async Task UnknownParameter_ThrowsSymbolNotFound()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", TwoParamSource));

        var ex = await Assert.ThrowsAsync<McpToolException>(
            () => RunAsync(loaded, resolver, "Svc.Add",
                [new SignatureOperation("remove", Parameter: "nope")]));

        Assert.Equal(ToolErrorCode.SymbolNotFound, ex.Code);
        Assert.Contains("nope", ex.Message, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- argument validation

    [Fact]
    public async Task EmptyOperations_ThrowsInvalidArgument()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", TwoParamSource));

        var ex = await Assert.ThrowsAsync<McpToolException>(
            () => RunAsync(loaded, resolver, "Svc.Add", []));

        Assert.Equal(ToolErrorCode.InvalidArgument, ex.Code);
    }

    [Fact]
    public async Task NullOperations_ThrowsInvalidArgumentLikeAnEmptyArray()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", TwoParamSource));

        var ex = await Assert.ThrowsAsync<McpToolException>(
            () => RunAsync(loaded, resolver, "Svc.Add", null!));

        Assert.Equal(ToolErrorCode.InvalidArgument, ex.Code);
        Assert.Contains("No operations supplied", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownKind_ThrowsInvalidArgument()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", TwoParamSource));

        var ex = await Assert.ThrowsAsync<McpToolException>(
            () => RunAsync(loaded, resolver, "Svc.Add",
                [new SignatureOperation("rename", Parameter: "a")]));

        Assert.Equal(ToolErrorCode.InvalidArgument, ex.Code);
    }

    [Fact]
    public async Task ReorderNotAPermutation_ThrowsInvalidArgumentNamingTheDifference()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", TwoParamSource));

        var ex = await Assert.ThrowsAsync<McpToolException>(
            () => RunAsync(loaded, resolver, "Svc.Add",
                [new SignatureOperation("reorder", Order: ["a"])]));

        Assert.Equal(ToolErrorCode.InvalidArgument, ex.Code);
        Assert.Contains("b", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReorderWithUnknownName_ThrowsInvalidArgumentNamingTheDifference()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", TwoParamSource));

        var ex = await Assert.ThrowsAsync<McpToolException>(
            () => RunAsync(loaded, resolver, "Svc.Add",
                [new SignatureOperation("reorder", Order: ["a", "zzz"])]));

        Assert.Equal(ToolErrorCode.InvalidArgument, ex.Code);
        Assert.Contains("zzz", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AddWithoutCallSiteValue_ThrowsInvalidArgument()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", TwoParamSource));

        var ex = await Assert.ThrowsAsync<McpToolException>(
            () => RunAsync(loaded, resolver, "Svc.Add",
                [new SignatureOperation("add", Name: "token", Type: "System.Int32")]));

        Assert.Equal(ToolErrorCode.InvalidArgument, ex.Code);
        Assert.Contains("callSiteValue", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AddWithoutNameOrType_ThrowsInvalidArgument()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", TwoParamSource));

        var missingName = await Assert.ThrowsAsync<McpToolException>(
            () => RunAsync(loaded, resolver, "Svc.Add",
                [new SignatureOperation("add", Type: "System.Int32", CallSiteValue: "0")]));
        Assert.Equal(ToolErrorCode.InvalidArgument, missingName.Code);

        var missingType = await Assert.ThrowsAsync<McpToolException>(
            () => RunAsync(loaded, resolver, "Svc.Add",
                [new SignatureOperation("add", Name: "token", CallSiteValue: "0")]));
        Assert.Equal(ToolErrorCode.InvalidArgument, missingType.Code);
    }

    [Fact]
    public async Task RemoveWithoutParameterName_ThrowsInvalidArgument()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", TwoParamSource));

        var ex = await Assert.ThrowsAsync<McpToolException>(
            () => RunAsync(loaded, resolver, "Svc.Add", [new SignatureOperation("remove")]));

        Assert.Equal(ToolErrorCode.InvalidArgument, ex.Code);
    }

    [Fact]
    public async Task RemovingEveryParameter_IsAllowed()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", TwoParamSource));

        var result = await RunAsync(loaded, resolver, "Svc.Add",
        [
            new SignatureOperation("remove", Parameter: "a"),
            new SignatureOperation("remove", Parameter: "b"),
        ]);

        Assert.True(result.Success, result.Message);
        var after = ApplyEdits(TwoParamSource, result.Edits, "Svc.cs");
        Assert.Contains("Add()", after, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- degraded load

    [Fact]
    public async Task Degraded_Preview_MessageCarriesWarning()
    {
        var (loaded, resolver) = Degrade(RenameTestWorkspace.Create(("Svc.cs", TwoParamSource)));

        var result = await RunAsync(loaded, resolver, "Svc.Add",
            [new SignatureOperation("remove", Parameter: "b")]);

        Assert.True(result.Success, result.Message);
        Assert.Contains("degraded", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("1 load diagnostic", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Degraded_Apply_RefusedWithoutForce()
    {
        var commitCalls = 0;
        var (loaded, resolver) = Degrade(RenameTestWorkspace.Create(("Svc.cs", TwoParamSource)));

        var result = await RunAsync(loaded, resolver, "Svc.Add",
            [new SignatureOperation("remove", Parameter: "b")], preview: false,
            commit: (_, _) => { commitCalls++; return Task.CompletedTask; });

        Assert.False(result.Success);
        Assert.False(result.Applied);
        Assert.Contains("degraded", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("rebuild_solution", result.Message, StringComparison.Ordinal);
        Assert.Contains("force=true", result.Message, StringComparison.Ordinal);
        Assert.Equal(0, commitCalls);
    }

    // ---------------------------------------------------------------- write path

    [Fact]
    public async Task Preview_LeavesDiskUntouched()
    {
        var dir = Directory.CreateTempSubdirectory("sig-preview-").FullName;
        try
        {
            var path = Path.Combine(dir, "Svc.cs");
            await File.WriteAllTextAsync(path, TwoParamSource);
            var (loaded, resolver) = RenameTestWorkspace.Create((path, TwoParamSource));

            var commitCalls = 0;
            var result = await RunAsync(loaded, resolver, "Svc.Add",
                [new SignatureOperation("remove", Parameter: "b")],
                commit: (_, _) => { commitCalls++; return Task.CompletedTask; });

            Assert.False(result.Applied);
            Assert.Equal(0, commitCalls);
            Assert.Equal(TwoParamSource, await File.ReadAllTextAsync(path));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Apply_WritesAndCommits()
    {
        var dir = Directory.CreateTempSubdirectory("sig-apply-").FullName;
        try
        {
            var path = Path.Combine(dir, "Svc.cs");
            await File.WriteAllTextAsync(path, TwoParamSource);
            var (loaded, resolver) = RenameTestWorkspace.Create((path, TwoParamSource));

            var commits = new List<IReadOnlyList<WrittenDocument>>();
            var result = await RunAsync(loaded, resolver, "Svc.Add",
                [new SignatureOperation("remove", Parameter: "b")], preview: false,
                commit: (docs, _) => { commits.Add(docs); return Task.CompletedTask; });

            Assert.True(result.Success, result.Message);
            Assert.True(result.Applied);
            Assert.Equal(1, result.FilesChanged);

            var onDisk = await File.ReadAllTextAsync(path);
            Assert.Contains("Add(int a)", onDisk, StringComparison.Ordinal);
            Assert.Contains("Add(1)", onDisk, StringComparison.Ordinal);

            var docs = Assert.Single(commits);
            var pair = Assert.Single(docs);
            Assert.Equal(loaded.Solution.GetDocumentIdsWithFilePath(path).Single(), pair.Id);
            Assert.Equal(onDisk, pair.Text.ToString());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Apply_DiskChangedSinceSnapshot_RefusedAndFileNotOverwritten()
    {
        var dir = Directory.CreateTempSubdirectory("sig-stale-").FullName;
        try
        {
            var path = Path.Combine(dir, "Svc.cs");
            await File.WriteAllTextAsync(path, TwoParamSource);
            var (loaded, resolver) = RenameTestWorkspace.Create((path, TwoParamSource));

            var drifted = TwoParamSource + "\n// concurrent edit\n";
            await File.WriteAllTextAsync(path, drifted);

            var result = await RunAsync(loaded, resolver, "Svc.Add",
                [new SignatureOperation("remove", Parameter: "b")], preview: false);

            Assert.False(result.Success);
            Assert.False(result.Applied);
            Assert.Contains("rebuild_solution", result.Message, StringComparison.Ordinal);
            Assert.Equal(drifted, await File.ReadAllTextAsync(path));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---------------------------------------------------------------- force

    /// <summary>
    /// force=true is the conflict override: the caller has inspected the reported errors and
    /// wants the change anyway.
    /// </summary>
    [Fact]
    public async Task Conflicts_Apply_ForceWrites()
    {
        var dir = Directory.CreateTempSubdirectory("sig-force-conflict-").FullName;
        try
        {
            var path = Path.Combine(dir, "Svc.cs");
            await File.WriteAllTextAsync(path, BodyUsesParamSource);
            var (loaded, resolver) = RenameTestWorkspace.Create((path, BodyUsesParamSource));

            var result = await RunAsync(loaded, resolver, "Svc.Add",
                [new SignatureOperation("remove", Parameter: "b")], preview: false, force: true);

            Assert.True(result.Success, result.Message);
            Assert.True(result.Applied);
            Assert.NotEmpty(result.Conflicts);   // reported, but not refused
            Assert.Contains("Add(int a)", await File.ReadAllTextAsync(path), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Degraded_Apply_ForceWrites()
    {
        var dir = Directory.CreateTempSubdirectory("sig-force-degraded-").FullName;
        try
        {
            var path = Path.Combine(dir, "Svc.cs");
            await File.WriteAllTextAsync(path, TwoParamSource);
            var (loaded, resolver) = Degrade(RenameTestWorkspace.Create((path, TwoParamSource)));

            var result = await RunAsync(loaded, resolver, "Svc.Add",
                [new SignatureOperation("remove", Parameter: "b")], preview: false, force: true);

            Assert.True(result.Success, result.Message);
            Assert.True(result.Applied);
            Assert.Contains("Add(int a)", await File.ReadAllTextAsync(path), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>
    /// force overrides RISK judgements (conflicts, a degraded load) — never the freshness check.
    /// That one guards against clobbering an edit the snapshot never saw, which no amount of
    /// caller intent makes safe, because the text that would be written was computed from
    /// something else entirely.
    /// </summary>
    [Fact]
    public async Task Apply_DiskChangedSinceSnapshot_ForceStillRefusesAndWritesNothing()
    {
        var dir = Directory.CreateTempSubdirectory("sig-force-stale-").FullName;
        try
        {
            var path = Path.Combine(dir, "Svc.cs");
            await File.WriteAllTextAsync(path, TwoParamSource);
            var (loaded, resolver) = RenameTestWorkspace.Create((path, TwoParamSource));

            var drifted = TwoParamSource + "\n// concurrent edit\n";
            await File.WriteAllTextAsync(path, drifted);

            var commitCalls = 0;
            var result = await RunAsync(loaded, resolver, "Svc.Add",
                [new SignatureOperation("remove", Parameter: "b")], preview: false, force: true,
                commit: (_, _) => { commitCalls++; return Task.CompletedTask; });

            Assert.False(result.Success);
            Assert.False(result.Applied);
            Assert.Contains("rebuild_solution", result.Message, StringComparison.Ordinal);
            Assert.Equal(drifted, await File.ReadAllTextAsync(path));
            Assert.Equal(0, commitCalls);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---------------------------------------------------------------- Roslyn's own refusal

    /// <summary>
    /// Roslyn's <c>ChangeSignatureFailureKind</c> is narrow (None / DefinedInMetadata /
    /// IncorrectKind) and both failure kinds are produced by the ANALYSIS step, which this design
    /// bypasses by constructing a succeeded context from an already-resolved symbol. The
    /// metadata-defined case is therefore refused one layer earlier, by the logic: a method with
    /// no source declaration has no document to drive the change from. This test pins that
    /// refusal so the metadata path can never reach the bridge silently.
    /// </summary>
    [Fact]
    public async Task MetadataMethod_IsRefusedBeforeTheBridge()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", TwoParamSource));

        var ex = await Assert.ThrowsAsync<McpToolException>(
            () => RunAsync(loaded, resolver, "System.Object.GetHashCode",
                [new SignatureOperation("add", Name: "seed", Type: "int", CallSiteValue: "0")]));

        Assert.Equal(ToolErrorCode.InvalidArgument, ex.Code);
        Assert.Contains("source", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------- constructors

    private const string RecordSource = """
        namespace SigDemo;
        public record Shipment(int Id, int Weight);
        public class Use
        {
            public Shipment Make() => new Shipment(1, 2);
        }
        """;

    [Theory]
    [InlineData("Shipment")]
    [InlineData("SigDemo.Shipment")]
    [InlineData("Shipment.Shipment")]
    [InlineData("SigDemo.Shipment.Shipment")]
    public async Task Record_TypeNameOrCtorForm_ResolvesThePrimaryConstructor(string name)
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Shipment.cs", RecordSource));

        var result = await RunAsync(loaded, resolver, name,
            [new SignatureOperation("add", Name: "Carrier", Type: "string", CallSiteValue: "\"none\"")]);

        Assert.True(result.Success, result.Message);
        Assert.Equal("Shipment(int Id, int Weight)", result.OldSignature);
        Assert.Equal("Shipment(int Id, int Weight, string Carrier)", result.NewSignature);
        Assert.Equal("SigDemo.Shipment.Shipment(int, int)", result.Method);
        var after = ApplyEdits(RecordSource, result.Edits, "Shipment.cs");
        Assert.Contains("record Shipment(int Id, int Weight, string Carrier)", after, StringComparison.Ordinal);
        Assert.Contains("new Shipment(1, 2, \"none\")", after, StringComparison.Ordinal);
        Assert.Empty(result.Conflicts);
    }

    [Fact]
    public async Task RecordStruct_Reorder_RewritesDeclarationAndCallSites()
    {
        const string source = """
            namespace SigDemo;
            public record struct Point(int X, string Label);
            public class Use
            {
                public Point Make() => new Point(1, "a");
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(("Point.cs", source));

        var result = await RunAsync(loaded, resolver, "Point",
            [new SignatureOperation("reorder", Order: ["Label", "X"])]);

        Assert.True(result.Success, result.Message);
        var after = ApplyEdits(source, result.Edits, "Point.cs");
        Assert.Contains("record struct Point(string Label, int X)", after, StringComparison.Ordinal);
        Assert.Contains("new Point(\"a\", 1)", after, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClassPrimaryConstructor_Remove_RewritesDeclarationAndCallSites()
    {
        const string source = """
            namespace SigDemo;
            public class Svc(int a, string b)
            {
                public int A => a;
            }
            public class Use
            {
                public Svc Make() => new Svc(1, "x");
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", source));

        var result = await RunAsync(loaded, resolver, "Svc",
            [new SignatureOperation("remove", Parameter: "b")]);

        Assert.True(result.Success, result.Message);
        Assert.Equal("Svc(int a, string b)", result.OldSignature);
        Assert.Equal("Svc(int a)", result.NewSignature);
        var after = ApplyEdits(source, result.Edits, "Svc.cs");
        Assert.Contains("class Svc(int a)", after, StringComparison.Ordinal);
        Assert.Contains("new Svc(1)", after, StringComparison.Ordinal);
        // Only records generate properties and Deconstruct — a plain class has nothing to warn about.
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public async Task PrimaryConstructor_WinsOverOtherConstructors_AndChainedThisIsRewritten()
    {
        const string source = """
            namespace SigDemo;
            public record Shipment(int Id, int Weight)
            {
                public Shipment(int id) : this(id, 0) { }
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(("Shipment.cs", source));

        var result = await RunAsync(loaded, resolver, "Shipment",
            [new SignatureOperation("add", Name: "Carrier", Type: "string", CallSiteValue: "\"none\"")]);

        Assert.True(result.Success, result.Message);
        var after = ApplyEdits(source, result.Edits, "Shipment.cs");
        Assert.Contains("record Shipment(int Id, int Weight, string Carrier)", after, StringComparison.Ordinal);
        Assert.Contains(": this(id, 0, \"none\")", after, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SingleDeclaredConstructor_IsTheTarget()
    {
        const string source = """
            namespace SigDemo;
            public class Svc
            {
                public Svc(int a, string b) { }
            }
            public class Use
            {
                public Svc Make() => new Svc(1, "x");
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", source));

        var result = await RunAsync(loaded, resolver, "Svc.Svc",
            [new SignatureOperation("reorder", Order: ["b", "a"])]);

        Assert.True(result.Success, result.Message);
        Assert.Equal("Svc(string b, int a)", result.NewSignature);
        var after = ApplyEdits(source, result.Edits, "Svc.cs");
        Assert.Contains("public Svc(string b, int a)", after, StringComparison.Ordinal);
        Assert.Contains("new Svc(\"x\", 1)", after, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SeveralConstructorsWithoutPrimary_AreAmbiguousListingSignatures()
    {
        const string source = """
            namespace SigDemo;
            public class Svc
            {
                public Svc(int a) { }
                public Svc(int a, string b) { }
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", source));

        var ex = await Assert.ThrowsAsync<McpToolException>(
            () => RunAsync(loaded, resolver, "Svc",
                [new SignatureOperation("remove", Parameter: "a")]));

        Assert.Equal(ToolErrorCode.AmbiguousMatch, ex.Code);
        Assert.Contains("Svc(int)", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Svc(int, string)", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(".ctor", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TypeWithoutDeclaredConstructor_ThrowsInvalidArgumentNamingConstructors()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", TwoParamSource));

        var ex = await Assert.ThrowsAsync<McpToolException>(
            () => RunAsync(loaded, resolver, "Svc",
                [new SignatureOperation("add", Name: "a", Type: "int", CallSiteValue: "0")]));

        Assert.Equal(ToolErrorCode.InvalidArgument, ex.Code);
        Assert.Contains("constructor", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Method_HasNoWarnings()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", TwoParamSource));

        var result = await RunAsync(loaded, resolver, "Svc.Add",
            [new SignatureOperation("remove", Parameter: "b")]);

        Assert.True(result.Success, result.Message);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public async Task Record_Remove_WarnsAboutTheGeneratedPropertyAndItsReferences()
    {
        const string source = """
            namespace SigDemo;
            public record Shipment(int Id, int Weight);
            public class Use
            {
                public int Read(Shipment s) => s.Weight;
                public Shipment Heavier(Shipment s) => s with { Weight = 9 };
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(("Shipment.cs", source));

        var result = await RunAsync(loaded, resolver, "Shipment",
            [new SignatureOperation("remove", Parameter: "Weight")]);

        Assert.True(result.Success, result.Message);
        var property = Assert.Single(result.Warnings,
            w => w.Contains("property", StringComparison.OrdinalIgnoreCase)
                && w.Contains("Weight", StringComparison.Ordinal));
        Assert.Contains("Shipment.cs:5", property, StringComparison.Ordinal);
        Assert.Contains("Shipment.cs:6", property, StringComparison.Ordinal);
        Assert.Contains(result.Warnings, w => w.Contains("string literal", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Record_SameTypedReorder_WarnsAboutDeconstructionsAndPositionalPatterns()
    {
        const string source = """
            namespace SigDemo;
            public record Shipment(int Id, int Weight);
            public class Use
            {
                public int Split(Shipment s)
                {
                    var (id, weight) = s;
                    return id + weight;
                }
                public bool IsFirst(Shipment s) => s is (1, _);
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(("Shipment.cs", source));

        var result = await RunAsync(loaded, resolver, "Shipment",
            [new SignatureOperation("reorder", Order: ["Weight", "Id"])]);

        Assert.True(result.Success, result.Message);
        // The reorder compiles cleanly, which is exactly why it needs a warning.
        Assert.Empty(result.Conflicts);
        var deconstruction = Assert.Single(result.Warnings, w => w.Contains("Shipment.cs:7", StringComparison.Ordinal));
        Assert.Contains("compiles", deconstruction, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("same type", deconstruction, StringComparison.OrdinalIgnoreCase);
        var pattern = Assert.Single(result.Warnings, w => w.Contains("Shipment.cs:10", StringComparison.Ordinal));
        Assert.Contains("positional pattern", pattern, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Record_SameTypedReorder_WarnsAboutDirectDeconstructCalls()
    {
        const string source = """
            namespace SigDemo;
            public record Shipment(int Id, int Weight);
            public class Use
            {
                public int Split(Shipment s)
                {
                    s.Deconstruct(out var id, out var weight);
                    return id - weight;
                }
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(("Shipment.cs", source));

        var result = await RunAsync(loaded, resolver, "Shipment",
            [new SignatureOperation("reorder", Order: ["Weight", "Id"])]);

        Assert.True(result.Success, result.Message);
        Assert.Empty(result.Conflicts);
        var call = Assert.Single(result.Warnings, w => w.Contains("Shipment.cs:7", StringComparison.Ordinal));
        Assert.Contains("Deconstruct call", call, StringComparison.Ordinal);
        Assert.Contains("same type", call, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Record_SameTypedReorder_WarnsAboutConditionalAndUnqualifiedDeconstructCalls()
    {
        const string source = """
            namespace SigDemo;
            public record Shipment(int Id, int Weight)
            {
                public int Diff()
                {
                    Deconstruct(out var id, out var weight);
                    return id - weight;
                }
            }
            public class Use
            {
                public void Split(Shipment? s)
                {
                    s?.Deconstruct(out var id, out var weight);
                }
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(("Shipment.cs", source));

        var result = await RunAsync(loaded, resolver, "Shipment",
            [new SignatureOperation("reorder", Order: ["Weight", "Id"])]);

        Assert.True(result.Success, result.Message);
        var unqualified = Assert.Single(result.Warnings, w => w.Contains("Shipment.cs:6", StringComparison.Ordinal));
        Assert.Contains("Deconstruct call", unqualified, StringComparison.Ordinal);
        var conditional = Assert.Single(result.Warnings, w => w.Contains("Shipment.cs:14", StringComparison.Ordinal));
        Assert.Contains("Deconstruct call", conditional, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Record_Add_WarnsThatDeconstructionsChangeArity()
    {
        const string source = """
            namespace SigDemo;
            public record Shipment(int Id, int Weight);
            public class Use
            {
                public int Split(Shipment s)
                {
                    var (id, weight) = s;
                    return id + weight;
                }
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(("Shipment.cs", source));

        var result = await RunAsync(loaded, resolver, "Shipment",
            [new SignatureOperation("add", Name: "Carrier", Type: "string", CallSiteValue: "\"none\"")]);

        Assert.True(result.Success, result.Message);
        var deconstruction = Assert.Single(result.Warnings, w => w.Contains("Shipment.cs:7", StringComparison.Ordinal));
        Assert.Contains("from 2 to 3", deconstruction, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Record_PositionalPatternsInDependentProjects_AreReported()
    {
        const string lib = """
            namespace SigDemo;
            public record Shipment(int Id, int Weight);
            """;
        const string app = """
            namespace App;
            public class Use
            {
                public bool Light(SigDemo.Shipment s) => s is (_, < 10);
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(
            ("Lib", [("Shipment.cs", lib)]),
            ("App", [("Use.cs", app)]));

        var result = await RunAsync(loaded, resolver, "SigDemo.Shipment",
            [new SignatureOperation("reorder", Order: ["Weight", "Id"])]);

        Assert.True(result.Success, result.Message);
        Assert.Contains(result.Warnings, w => w.Contains("Use.cs:4", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Record_SameTypedReorder_WarnsAboutDeconstructMethodGroups()
    {
        const string source = """
            namespace SigDemo;
            public record Shipment(int Id, int Weight);
            public delegate void Split(out int id, out int weight);
            public class Use
            {
                public Split Splitter(Shipment s) => s.Deconstruct;
                public string Name() => nameof(Shipment.Deconstruct);
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(("Shipment.cs", source));

        var result = await RunAsync(loaded, resolver, "Shipment",
            [new SignatureOperation("reorder", Order: ["Weight", "Id"])]);

        Assert.True(result.Success, result.Message);
        var group = Assert.Single(result.Warnings, w => w.Contains("Shipment.cs:6", StringComparison.Ordinal));
        Assert.Contains("Deconstruct method group", group, StringComparison.Ordinal);
        // nameof binds no values, so it is not a positional site.
        Assert.DoesNotContain(result.Warnings, w => w.Contains("Shipment.cs:7", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Record_SameTypedReorder_WarnsAboutForEachDeconstructions()
    {
        const string source = """
            namespace SigDemo;
            public record Shipment(int Id, int Weight);
            public class Use
            {
                public int Sum(System.Collections.Generic.List<Shipment> all)
                {
                    var total = 0;
                    foreach (var (id, weight) in all)
                        total += id - weight;
                    return total;
                }
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(("Shipment.cs", source));

        var result = await RunAsync(loaded, resolver, "Shipment",
            [new SignatureOperation("reorder", Order: ["Weight", "Id"])]);

        Assert.True(result.Success, result.Message);
        var loop = Assert.Single(result.Warnings, w => w.Contains("Shipment.cs:8", StringComparison.Ordinal));
        Assert.Contains("deconstruction", loop, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Record_MixedTypeReorder_NamesOnlyTheMovedPositions()
    {
        const string source = """
            namespace SigDemo;
            public record Parcel(int Id, string Label, int Weight);
            public class Use
            {
                public string Show(Parcel p)
                {
                    var (id, label, weight) = p;
                    return label + id + weight;
                }
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(("Parcel.cs", source));

        var result = await RunAsync(loaded, resolver, "Parcel",
            [new SignatureOperation("reorder", Order: ["Label", "Id", "Weight"])]);

        Assert.True(result.Success, result.Message);
        var deconstruction = Assert.Single(result.Warnings, w => w.Contains("Parcel.cs:7", StringComparison.Ordinal));
        Assert.Contains("position 1 now holds 'Label' (string) instead of 'Id' (int)", deconstruction, StringComparison.Ordinal);
        Assert.Contains("position 2 now holds 'Id'", deconstruction, StringComparison.Ordinal);
        Assert.DoesNotContain("position 3", deconstruction, StringComparison.Ordinal);
        Assert.Contains("compiles only through", deconstruction, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Record_RemovingAParameterWithAHandDeclaredProperty_DoesNotWarnThePropertyGoes()
    {
        const string source = """
            namespace SigDemo;
            public record Shipment(int Id, int Weight)
            {
                public int Weight { get; init; } = Weight;
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(("Shipment.cs", source));

        var result = await RunAsync(loaded, resolver, "Shipment",
            [new SignatureOperation("remove", Parameter: "Weight")]);

        Assert.True(result.Success, result.Message);
        Assert.DoesNotContain(result.Warnings, w => w.Contains("generated property", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ConstructorForm_MatchingTypesInTwoNamespaces_ThrowsAmbiguousMatch()
    {
        const string source = """
            namespace A { public record Shipment(int Id); }
            namespace B { public record Shipment(int Id); }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(("Shipment.cs", source));

        var ex = await Assert.ThrowsAsync<McpToolException>(
            () => RunAsync(loaded, resolver, "Shipment.Shipment",
                [new SignatureOperation("remove", Parameter: "Id")]));

        Assert.Equal(ToolErrorCode.AmbiguousMatch, ex.Code);
        Assert.Contains("A.Shipment", ex.Message, StringComparison.Ordinal);
        Assert.Contains("B.Shipment", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Property_ThrowsInvalidArgument_NamingMethodsAndConstructors()
    {
        const string source = """
            namespace SigDemo;
            public class Svc
            {
                public int Count { get; set; }
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(("Svc.cs", source));

        var ex = await Assert.ThrowsAsync<McpToolException>(
            () => RunAsync(loaded, resolver, "Svc.Count",
                [new SignatureOperation("remove", Parameter: "x")]));

        Assert.Equal(ToolErrorCode.InvalidArgument, ex.Code);
        Assert.Contains("methods and constructors", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Record_Apply_WritesAndCommits()
    {
        var dir = Directory.CreateTempSubdirectory("sig-record-apply-").FullName;
        try
        {
            var path = Path.Combine(dir, "Shipment.cs");
            await File.WriteAllTextAsync(path, RecordSource);
            var (loaded, resolver) = RenameTestWorkspace.Create((path, RecordSource));

            var commitCalls = 0;
            var result = await RunAsync(loaded, resolver, "Shipment",
                [new SignatureOperation("add", Name: "Carrier", Type: "string", CallSiteValue: "\"none\"")],
                preview: false,
                commit: (_, _) => { commitCalls++; return Task.CompletedTask; });

            Assert.True(result.Success, result.Message);
            Assert.True(result.Applied);
            Assert.Equal(1, commitCalls);
            var onDisk = await File.ReadAllTextAsync(path);
            Assert.Contains("record Shipment(int Id, int Weight, string Carrier)", onDisk, StringComparison.Ordinal);
            Assert.Contains("new Shipment(1, 2, \"none\")", onDisk, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
