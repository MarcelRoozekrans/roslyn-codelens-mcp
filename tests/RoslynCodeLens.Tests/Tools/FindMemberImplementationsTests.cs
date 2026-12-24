using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tests.Fixtures;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests.Tools;

/// <summary>
/// find_implementations takes a member too (#754): an interface member returns the members that implement it, explicit
/// ones and overrides included, and a class member returns its overrides.
/// </summary>
public class FindMemberImplementationsTests
{
    private const string Workers = """
        namespace Demo;

        public interface IWorker
        {
            int Run(int count);
        }

        public class Fast : IWorker
        {
            public int Run(int count) => count;
            public int Run(string count) => 0;
        }

        public class Slow : IWorker
        {
            int IWorker.Run(int count) => count * 2;
            public int Run(int count) => 0;
        }
        """;

    private static FindImplementationsResult Find(
        (LoadedSolution Loaded, SymbolResolver Resolver) workspace, string symbol)
        => FindImplementationsLogic.Execute(
            workspace.Loaded, workspace.Resolver, new MetadataSymbolResolver(workspace.Loaded, workspace.Resolver), symbol);

    private static string[] Names(FindImplementationsResult result)
    {
        Assert.True(result.Found);
        return result.Implementations.Select(i => i.FullName).Order(StringComparer.Ordinal).ToArray();
    }

    private static string[] Names(string source, string symbol)
        => Names(Find(RenameTestWorkspace.Create(("Code.cs", source)), symbol));

    [Theory]
    [InlineData("IWorker.Run")]
    [InlineData("Demo.IWorker.Run")]
    [InlineData("Demo.IWorker.Run(int)")]
    [InlineData("M:Demo.IWorker.Run(System.Int32)")]
    public void InterfaceMethod_ReturnsImplicitAndExplicitImplementations(string symbol)
        => Assert.Equal(["Demo.Fast.Run(int)", "Demo.Slow.Demo.IWorker.Run(int)"], Names(Workers, symbol));

    [Fact]
    public void Implementation_ReportsKindLocationAndProject()
    {
        var result = Find(RenameTestWorkspace.Create(("Code.cs", Workers)), "IWorker.Run");

        var fast = Assert.Single(result.Implementations, i => i.FullName.StartsWith("Demo.Fast", StringComparison.Ordinal));
        Assert.Equal(("method", "Code.cs", 10, "RenameProj"), (fast.Type, fast.File, fast.Line, fast.Project));
    }

    [Fact]
    public void Overloads_AreToldApart()
    {
        const string source = """
            namespace Demo;
            public interface IW { void Run(int a); void Run(string a); }
            public class W : IW { public void Run(int a) { } public void Run(string a) { } }
            """;

        Assert.Equal(["Demo.W.Run(string)"], Names(source, "IW.Run(string)"));
        Assert.Equal(["Demo.W.Run(int)", "Demo.W.Run(string)"], Names(source, "IW.Run"));
    }

    [Fact]
    public void InterfaceMethod_IncludesOverridesOfTheImplementation()
    {
        const string source = """
            namespace Demo;
            public interface IW { void Run(); }
            public abstract class A : IW { public abstract void Run(); }
            public class B : A { public override void Run() { } }
            public class C : B { public override void Run() { } }
            public class D : C { public new void Run() { } }
            """;

        Assert.Equal(["Demo.A.Run()", "Demo.B.Run()", "Demo.C.Run()"], Names(source, "IW.Run"));
    }

    [Fact]
    public void InterfaceMethod_ImplementedByABaseClassOfTheImplementor()
    {
        // Base.Run implements IW for Derived only, so the override in Other, which is no IW, does not implement it.
        const string source = """
            namespace Demo;
            public interface IW { void Run(); }
            public class Base { public virtual void Run() { } }
            public class Derived : Base, IW { }
            public class Other : Base { public override void Run() { } }
            """;

        Assert.Equal(["Demo.Base.Run()"], Names(source, "IW.Run"));
    }

    [Fact]
    public void DefaultInterfaceMethod_ReturnsReimplementationsOnly()
    {
        const string source = """
            namespace Demo;
            public interface IW { void Run() { } }
            public interface IDerived : IW { void IW.Run() { } }
            public class Uses : IW { }
            public class Own : IW { public void Run() { } }
            """;

        Assert.Equal(["Demo.IDerived.Demo.IW.Run()", "Demo.Own.Run()"], Names(source, "IW.Run"));
    }

    [Fact]
    public void DefaultInterfaceMethod_IncludesReabstractions()
    {
        const string source = """
            namespace Demo;
            public interface IW { void Run() { } }
            public interface IAgain : IW { abstract void IW.Run(); }
            public interface IPlain : IW { void Other(); }
            """;

        Assert.Equal(["Demo.IAgain.Demo.IW.Run()"], Names(source, "IW.Run"));
    }

    /// <summary>A nested type is also a member of its outer type, but a name of it stays a type lookup.</summary>
    [Theory]
    [InlineData("Outer.Base", "Demo.D")]
    [InlineData("Demo.Outer.Base", "Demo.D")]
    [InlineData("T:Demo.Outer.Base", "Demo.D")]
    [InlineData("Outer.IInner", "Demo.E")]
    public void NestedTypeName_StaysATypeLookup(string symbol, string expected)
    {
        const string source = """
            namespace Demo;
            public class Outer { public class Base { } public interface IInner { } }
            public class D : Outer.Base { }
            public class E : Outer.IInner { }
            """;

        var result = Find(RenameTestWorkspace.Create(("Code.cs", source)), symbol);

        Assert.Equal([expected], Names(result));
        Assert.False(result.IsMember);
    }

    [Fact]
    public void AbstractMethod_ReturnsOverridesAtEveryLevel()
    {
        const string source = """
            namespace Demo;
            public abstract class A { public abstract void Run(); public abstract void Run(int a); }
            public class B : A { public override void Run() { } public override void Run(int a) { } }
            public class C : B { public override void Run() { } }
            public class D : B { public new void Run() { } }
            """;

        Assert.Equal(["Demo.B.Run()", "Demo.C.Run()"], Names(source, "A.Run()"));
        Assert.Equal(["Demo.C.Run()"], Names(source, "B.Run()"));
    }

    [Fact]
    public void GenericInterface_ReturnsImplementationsOfEveryConstruction()
    {
        const string source = """
            namespace Demo;
            public interface IRepo<T> { T Get(T key); }
            public class Both : IRepo<int>, IRepo<string>
            {
                int IRepo<int>.Get(int key) => key;
                public string Get(string key) => key;
            }
            public class Open<T> : IRepo<T> { public virtual T Get(T key) => key; }
            public class Closed : Open<long> { public override long Get(long key) => key; }
            """;

        Assert.Equal(
            ["Demo.Both.Demo.IRepo<int>.Get(int)", "Demo.Both.Get(string)", "Demo.Closed.Get(long)", "Demo.Open<T>.Get(T)"],
            Names(source, "Demo.IRepo.Get"));
    }

    [Fact]
    public void PropertyIndexerAndEvent_ReturnImplementationsAndOverrides()
    {
        const string source = """
            namespace Demo;
            public interface IW { int Size { get; } int this[int i] { get; } event System.Action Done; }
            public class W : IW
            {
                public virtual int Size => 1;
                public virtual int this[int i] => i;
                public virtual event System.Action Done { add { } remove { } }
            }
            public class X : W
            {
                public override int Size => 2;
                public override int this[int i] => i;
                public override event System.Action Done { add { } remove { } }
            }
            """;
        var workspace = RenameTestWorkspace.Create(("Code.cs", source));

        Assert.Equal(["Demo.W.Size", "Demo.X.Size"], Names(Find(workspace, "IW.Size")));
        Assert.All(Find(workspace, "IW.Size").Implementations, i => Assert.Equal("property", i.Type));
        Assert.Equal(["Demo.W.this[int]", "Demo.X.this[int]"], Names(Find(workspace, "IW.this[]")));
        Assert.Equal(["Demo.W.Done", "Demo.X.Done"], Names(Find(workspace, "IW.Done")));
        Assert.All(Find(workspace, "IW.Done").Implementations, i => Assert.Equal("event", i.Type));
        Assert.Equal(["Demo.X.Size"], Names(Find(workspace, "W.Size")));
    }

    [Fact]
    public void ImplementationsInOtherProjects_AreReported()
    {
        var workspace = RenameTestWorkspace.Create(
            ("Lib", [("Lib.cs", Workers)]),
            ("App", [("App.cs", """
                namespace App;
                public class Remote : Demo.IWorker { public int Run(int count) => 3; }
                public class Faster : Demo.Fast { }
                """)]));

        var result = Find(workspace, "Demo.IWorker.Run");

        Assert.Equal(
            [("App", "App.Remote.Run(int)"), ("Lib", "Demo.Fast.Run(int)"), ("Lib", "Demo.Slow.Demo.IWorker.Run(int)")],
            result.Implementations.Select(i => (i.Project, i.FullName)).Order());
    }

    [Fact]
    public void ImplementationSeenThroughACompiledCopy_ReportsTheDeclaration()
    {
        // App references a compiled Lib, and its types map to members of that copy, which have no source location.
        var (lib, _) = RenameTestWorkspace.Create(("Lib", [("Lib.cs", Workers + """

            public class Plain { public int Run(int count) => count; }
            """)]));
        using var image = new MemoryStream();
        Assert.True(lib.Compilations.Values.Single().Emit(image).Success);

        var appId = ProjectId.CreateNewId();
        var solution = lib.Solution
            .AddProject(ProjectInfo.Create(
                    appId, VersionStamp.Create(), "App", "App", LanguageNames.CSharp,
                    compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
                .WithMetadataReferences([TestReferences.CoreLib, MetadataReference.CreateFromImage(image.ToArray())]))
            .AddDocument(
                DocumentId.CreateNewId(appId), "App.cs",
                "namespace App; public class Refast : Demo.Fast, Demo.IWorker { } public class Relisted : Demo.Plain, Demo.IWorker { }", filePath: "App.cs");
        var loaded = new LoadedSolution
        {
            Solution = solution,
            Compilations = new ConcurrentDictionary<ProjectId, Compilation>(solution.ProjectIds.Select(
                id => KeyValuePair.Create(id, solution.GetProject(id)!.GetCompilationAsync().GetAwaiter().GetResult()!))),
        };

        var result = Find((loaded, new SymbolResolver(loaded)), "Demo.IWorker.Run");

        // Only App.Relisted makes Plain.Run an implementation, so no lookup in Lib itself finds it.
        Assert.Equal(
            [("Demo.Fast.Run(int)", "Lib.cs", "Lib"), ("Demo.Plain.Run(int)", "Lib.cs", "Lib"), ("Demo.Slow.Demo.IWorker.Run(int)", "Lib.cs", "Lib")],
            result.Implementations.Select(i => (i.FullName, i.File, i.Project)).Order());
    }

    [Fact]
    public void MultiTargetedProject_ReportsEachImplementationOnceAndThoseOfOneFramework()
    {
        var workspace = RenameTestWorkspace.CreateMultiTargeted(
            "Lib", [("net9.0", ["NET9"]), ("net10.0", ["NET10"])], ("Code.cs", """
                namespace Demo;
                public interface IW { void Run(); }
                public class Always : IW { public void Run() { } }
                public class Nine
                #if NET9
                    : IW
                #endif
                { public void Run() { } }
                public class Ten
                #if NET10
                    : IW
                #endif
                { public void Run() { } }
                public class Base { public virtual void V() { } }
                #if NET9
                public class NineDerived : Base { public override void V() { } }
                public class TenDerived { }
                #else
                public class NineDerived { }
                public class TenDerived : Base { public override void V() { } }
                #endif
                """));

        Assert.Equal(["Demo.Always.Run()", "Demo.Nine.Run()", "Demo.Ten.Run()"], Names(Find(workspace, "IW.Run")));
        Assert.Equal(["Demo.NineDerived.V()", "Demo.TenDerived.V()"], Names(Find(workspace, "Base.V")));
    }

    [Theory]
    [InlineData("System.IDisposable.Dispose", "Demo.Res.Dispose()")]
    [InlineData("System.Object.ToString", "Demo.Res.ToString()")]
    [InlineData("System.IO.Stream.Flush", "Demo.Null.Flush()")]
    // Stream declares it: a compiled member is also found through a type that inherits it.
    [InlineData("System.IO.UnmanagedMemoryStream.Close", "Demo.Null.Close()")]
    public void CompiledMember_ListsSourceImplementationsFirst(string symbol, string expected)
    {
        const string source = """
            namespace Demo;
            public class Res : System.IDisposable
            {
                public void Dispose() { }
                public override string ToString() => "";
            }
            public abstract class Null : System.IO.Stream { public override void Flush() { } public override void Close() { } }
            """;

        var result = Find(RenameTestWorkspace.Create(("Code.cs", source)), symbol);

        // The compiled implementations have no file and would otherwise push the source ones past the limit.
        var envelope = FindImplementationsTool.BuildResult(result, limit: 1);
        Assert.Equal(expected, Assert.Single(envelope.Items).FullName);
        Assert.True(envelope.TotalCount > 1);
        Assert.All(result.Implementations, i => Assert.False(i.IsGenerated));
    }

    [Theory]
    [InlineData("Demo.Fast.Run")]
    [InlineData("Demo.Fast.Fast")]
    public void MemberNothingImplements_IsFoundAndEmpty(string symbol)
    {
        var result = Find(RenameTestWorkspace.Create(("Code.cs", Workers)), symbol);

        Assert.Empty(Names(result));
        var summary = JsonSerializer.Serialize(FindImplementationsTool.BuildResult(result, limit: 200).Summary);
        Assert.Contains("\"status\":\"ok\"", summary, StringComparison.Ordinal);
    }
}
