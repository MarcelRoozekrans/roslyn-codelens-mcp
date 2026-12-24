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
        var workspace = WithAppOnCompiled(lib.Compilations.Values.Single(), lib.Solution,
            "namespace App; public class Refast : Demo.Fast, Demo.IWorker { } public class Relisted : Demo.Plain, Demo.IWorker { }");

        var result = Find(workspace, "Demo.IWorker.Run");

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

    private const string Inherited = """
        namespace Demo;
        public class A
        {
            public virtual void Run(int a) { }
            public virtual void Run(string a) { }
            private void Hidden() { }
        }
        public class B : A { public override void Run(int a) { } }
        public class C : B { }
        public class D : C { public override void Run(int a) { } public override void Run(string a) { } }
        public class Sibling : A { public override void Run(int a) { } }
        public class Renewed : A { public new virtual void Run(int a) { } }
        public class Plain : Renewed { }
        public class Last : Plain { public override void Run(int a) { } }
        public class Open<T> { public virtual void Get(T key) { } }
        public class Closed : Open<long> { }
        public class Closer : Closed { public override void Get(long key) { } }
        """;

    [Theory]
    // C.Run is B.Run(int), so the override in Sibling is none of it, and A.Run(string).
    [InlineData("C.Run", "Demo.D.Run(int)", "Demo.D.Run(string)")]
    [InlineData("Demo.C.Run(string)", "Demo.D.Run(string)")]
    // B declares Run(int) and inherits Run(string).
    [InlineData("B.Run", "Demo.D.Run(int)", "Demo.D.Run(string)")]
    // B declares another overload, and inherits this one.
    [InlineData("B.Run(string)", "Demo.D.Run(string)")]
    // A.Run(int) is hidden.
    [InlineData("Plain.Run(int)", "Demo.Last.Run(int)")]
    [InlineData("Closed.Get(long)", "Demo.Closer.Get(long)")]
    public void InheritedMember_IsFoundThroughTheTypeThatInheritsIt(string symbol, params string[] expected)
        => Assert.Equal(expected, Names(Inherited, symbol));

    /// <summary>
    /// The override in Middle spells the signature in another way, and is still the member that Leaf inherits, so Other,
    /// which overrides only the one in Top, is no answer.
    /// </summary>
    [Theory]
    [InlineData("Leaf.Generic", "Demo.Last.Generic<T>(Demo.Box<T>)")]
    [InlineData("Leaf.Array", "Demo.Last.Array<T>(T[])")]
    [InlineData("Leaf.Tuple", "Demo.Last.Tuple((int a, int b))")]
    [InlineData("Leaf.Dynamic", "Demo.Last.Dynamic(object)")]
    [InlineData("Leaf.Renewed", "Demo.Last.Renewed<T>(Demo.Box<T>)")]
    public void InheritedMember_RespelledByANearerType_IsNotTakenFromTheFartherOne(string symbol, string expected)
    {
        const string source = """
            namespace Demo;
            public class Box<T> { }
            public class Top
            {
                public virtual void Generic<T>(Box<T> x) { }
                public virtual void Array<T>(T[] x) { }
                public virtual void Tuple((int a, int b) x) { }
                public virtual void Dynamic(object x) { }
                public virtual void Renewed<T>(Box<T> x) { }
            }
            public class Middle : Top
            {
                public override void Generic<U>(Box<U> x) { }
                public override void Array<U>(U[] x) { }
                public override void Tuple((int a, int b) x) { }
                public override void Dynamic(dynamic x) { }
                public new virtual void Renewed<U>(Box<U> x) { }
            }
            public class Leaf : Middle { }
            public class Last : Leaf
            {
                public override void Generic<T>(Box<T> x) { }
                public override void Array<T>(T[] x) { }
                public override void Tuple((int a, int b) x) { }
                public override void Dynamic(object x) { }
                public override void Renewed<T>(Box<T> x) { }
            }
            public class Other : Top
            {
                public override void Generic<T>(Box<T> x) { }
                public override void Array<T>(T[] x) { }
                public override void Tuple((int a, int b) x) { }
                public override void Dynamic(object x) { }
                public override void Renewed<T>(Box<T> x) { }
            }
            """;

        Assert.Equal([expected], Names(source, symbol));
    }

    [Fact]
    public void MemberDeclaredOnOneTargetFramework_IsInheritedOnTheOther()
    {
        var workspace = RenameTestWorkspace.CreateMultiTargeted(
            "Lib", [("net9.0", ["NET9"]), ("net10.0", ["NET10"])], ("Code.cs", """
                namespace Demo;
                public class Base { public virtual void Run() { } }
                public class Der : Base
                {
                #if NET9
                    public new virtual void Run() { }
                #endif
                }
                public class Sub : Der
                {
                #if NET9
                    public override void Run() { }
                #else
                    public override void Run() { }
                #endif
                }
                """));

        // Line 12 overrides Der.Run, line 14 the inherited Base.Run.
        Assert.Equal([12, 14], Find(workspace, "Der.Run").Implementations.Select(i => i.Line).Order());
    }

    [Theory]
    [InlineData("C.Hidden")]
    [InlineData("C.Nope")]
    [InlineData("M:Demo.C.Run(System.Int32)")]
    public void NameThatIsNotInherited_IsNotFound(string symbol)
        => Assert.False(Find(RenameTestWorkspace.Create(("Code.cs", Inherited)), symbol).Found);

    [Fact]
    public void InheritedInterfaceMember_ReturnsImplementationsOfEveryOverload()
    {
        const string source = """
            namespace Demo;
            public interface IBase { void Run(int a); void Run(string a); void Other(); }
            public interface IDerived : IBase { new void Other(); }
            public interface ILast : IDerived { }
            public class W : ILast
            {
                public void Run(int a) { }
                public void Run(string a) { }
                void IBase.Other() { }
                void IDerived.Other() { }
            }
            """;

        Assert.Equal(["Demo.W.Run(int)", "Demo.W.Run(string)"], Names(source, "ILast.Run"));
        Assert.Equal(["Demo.W.Demo.IDerived.Other()"], Names(source, "ILast.Other"));
    }

    /// <summary>A compiled generic type is also known by its metadata name, which the type index does not hold.</summary>
    [Fact]
    public void CompiledTypeByMetadataName_ReturnsImplementationsOfEveryOverload()
    {
        const string source = """
            namespace Demo;
            public class E : System.Collections.Generic.EqualityComparer<int>
            {
                public override bool Equals(int x, int y) => true;
                public override bool Equals(object? o) => true;
                public override int GetHashCode(int x) => 0;
                public override int GetHashCode() => 0;
            }
            """;
        var workspace = RenameTestWorkspace.Create(RenameTestWorkspaceOptions.FrameworkReferences, ("Code.cs", source));

        // The type declares the first one and inherits the second one from System.Object.
        Assert.Contains(
            "Demo.E.GetHashCode(int)", Names(Find(workspace, "System.Collections.Generic.EqualityComparer`1.GetHashCode")));
        Assert.Contains(
            "Demo.E.GetHashCode()", Names(Find(workspace, "System.Collections.Generic.EqualityComparer`1.GetHashCode()")));
    }

    [Theory]
    [InlineData("Lib.Shell.Run", "App.Own.Run(int)", "App.Own.Run(string)")]
    [InlineData("Lib.Shell.Run(string)", "App.Own.Run(string)")]
    [InlineData("Lib.Box`1.Put", "App.Own.Inner.Put(int)", "App.Own.Inner.Put(string)")]
    public void CompiledMember_ReturnsOverridesOfEveryOverload(string symbol, params string[] expected)
    {
        var (lib, _) = RenameTestWorkspace.Create(("Lib", [("Lib.cs", """
            namespace Lib;
            public class Base { public virtual void Run(int a) { } public virtual void Run(string a) { } }
            public class Shell : Base { }
            public class Box<T> { public virtual void Put(int a) { } public virtual void Put(string a) { } }
            """)]));
        var workspace = WithAppOnCompiled(lib.Compilations.Values.Single(), new AdhocWorkspace().CurrentSolution, """
            namespace App;
            public class Own : Lib.Shell
            {
                public override void Run(int a) { }
                public override void Run(string a) { }
                public class Inner : Lib.Box<int> { public override void Put(int a) { } public override void Put(string a) { } }
            }
            """);

        Assert.Equal(expected, Names(Find(workspace, symbol)));
    }

    [Fact]
    public void ImplementationDeclaredPerTargetFramework_ReportsEveryDeclaration()
    {
        var workspace = RenameTestWorkspace.CreateMultiTargeted(
            "Lib", [("net9.0", ["NET9"]), ("net10.0", ["NET10"])], ("Code.cs", """
                namespace Demo;
                public interface IW { void Run(); void Same(); }
                public class W : IW
                {
                    public void Same() { }
                #if NET9
                    public void Run() { }
                #else
                    public void Run() { }
                #endif
                }
                """));

        Assert.Equal([7, 9], Find(workspace, "IW.Run").Implementations.Select(i => i.Line).Order());
        Assert.Equal([5], Find(workspace, "IW.Same").Implementations.Select(i => i.Line));
    }

    [Fact]
    public void Implementation_CarriesItsOrigin()
    {
        var workspace = RenameTestWorkspace.Create(
            ("Code.cs", "namespace Demo; public class Res : System.IDisposable { public void Dispose() { } }"));

        var result = Find(workspace, "System.IDisposable.Dispose").Implementations;

        Assert.Equal(MetadataSymbolResolver.SourceOrigin, Assert.Single(result, i => i.File.Length > 0).Origin);
        var compiled = result.Where(i => i.File.Length == 0).ToList();
        Assert.NotEmpty(compiled);
        Assert.All(compiled, i => Assert.Equal("System.Private.CoreLib", i.Origin?.AssemblyName));
    }

    [Fact]
    public void ImplementationSeenThroughACompiledCopy_ReportsTheDeclarationOfEveryTargetFramework()
    {
        // Plain is no IW itself, so only the compiled copy that App.Relisted derives from leads to Plain.Run.
        var (lib, _) = RenameTestWorkspace.CreateMultiTargeted(
            "Lib", [("net9.0", ["NET9"]), ("net10.0", ["NET10"])], ("Lib.cs", """
                namespace Demo;
                public interface IW { void Run(); }
                public class Plain
                {
                #if NET9
                    public void Run() { }
                #else
                    public void Run() { }
                #endif
                }
                """));
        var workspace = WithAppOnCompiled(
            lib.Compilations.Values.First(), lib.Solution, "namespace App; public class Relisted : Demo.Plain, Demo.IW { }");

        Assert.Equal([6, 8], Find(workspace, "Demo.IW.Run").Implementations.Select(i => i.Line).Order());
    }

    [Theory]
    [InlineData("Derived.Put(int)", "Demo.W.Put(int)")]
    [InlineData("Derived.Put(ref int)", "Demo.W.Put(ref int)")]
    [InlineData("Derived.Put", "Demo.W.Put(int)", "Demo.W.Put(ref int)")]
    [InlineData("IDerived.Put(int)", "Demo.X.Put(int)")]
    public void ByValueOverload_IsPreferredOverAnInheritedByRefOne(string symbol, params string[] expected)
    {
        const string source = """
            namespace Demo;
            public class Base { public virtual void Put(ref int a) { } }
            public class Derived : Base { public virtual void Put(int a) { } }
            public class W : Derived { public override void Put(int a) { } public override void Put(ref int a) { } }
            public interface IBase { void Put(ref int a); }
            public interface IDerived : IBase { void Put(int a); }
            public class X : IDerived { public void Put(int a) { } public void Put(ref int a) { } }
            """;

        Assert.Equal(expected, Names(source, symbol));
    }

    /// <summary>
    /// As the compiler has it: a method hides one of the same ref kind only, with in and ref readonly taken as one.
    /// </summary>
    [Theory]
    [InlineData("ref int a", "out int a", true)]
    [InlineData("out int a", "ref int a", true)]
    [InlineData("ref int a", "in int a", true)]
    [InlineData("ref int a", "int a", true)]
    [InlineData("ref int a", "ref int a", false)]
    [InlineData("in int a", "ref readonly int a", false)]
    [InlineData("ref readonly int a", "in int a", false)]
    public void InheritedMethod_IsHiddenByOneOfTheSameRefKindOnly(string inherited, string declared, bool found)
    {
        var source = $$"""
            namespace Demo;
            public abstract class Base { public abstract void Run({{inherited}}); }
            public abstract class Middle : Base { public override void Run({{inherited}}) => throw null!; }
            public abstract class Derived : Middle { public new abstract void Run({{declared}}); }
            public abstract class Other : Middle { public override void Run({{inherited}}) => throw null!; }
            """;

        // Other overrides the inherited method, so it is an answer only when Derived does not hide that method.
        var names = Names(source, "Derived.Run");
        Assert.Equal(found, names.Any(n => n.StartsWith("Demo.Other.", StringComparison.Ordinal)));
    }

    [Fact]
    public void InheritedByValueOverload_SettlesAnAmbiguityBetweenDeclaredByRefOnes()
    {
        const string source = """
            namespace Demo;
            public class Base { public virtual void Pair(int a, int b) { } }
            public class Derived : Base
            {
                public virtual void Pair(ref int a, int b) { }
                public virtual void Pair(int a, ref int b) { }
            }
            public class W : Derived { public override void Pair(int a, int b) { } }
            """;

        Assert.Equal(["Demo.W.Pair(int, int)"], Names(source, "Derived.Pair(int, int)"));
    }

    [Fact]
    public void PrivateMemberOfACompiledBaseType_IsNotFound()
    {
        var (lib, _) = RenameTestWorkspace.Create(
            ("Lib", [("Lib.cs", "namespace Lib; public class Base { private void Secret() { } } public class Shell : Base { }")]));
        var workspace = WithAppOnCompiled(
            lib.Compilations.Values.Single(), new AdhocWorkspace().CurrentSolution, "namespace App; public class Own : Lib.Shell { }",
            MetadataImportOptions.All);

        Assert.False(Find(workspace, "Lib.Shell.Secret").Found);
        Assert.True(Find(workspace, "Lib.Base.Secret").Found);
    }

    /// <summary>
    /// Names that only the metadata name of the type reaches. Without its arity, ValueTuple`2 is the name of another type.
    /// </summary>
    [Theory]
    [InlineData("System.Collections.Generic.List`1..ctor")]
    [InlineData("M:System.ValueTuple`2.ToString")]
    [InlineData("F:System.ValueTuple`2.Item1")]
    public void CompiledMemberByMetadataName_IsFoundAndEmpty(string symbol)
        => Assert.Empty(Names(Find(RenameTestWorkspace.Create(("Code.cs", Workers)), symbol)));

    /// <summary>
    /// A type can inherit a method of its own name, though it cannot declare one. The name is then the constructor's, and
    /// the inherited method's only where no constructor matches.
    /// </summary>
    [Theory]
    [InlineData("Widget.Widget(int)", new string[0])]
    [InlineData("Widget.Widget", new string[0])]
    [InlineData("Base.Widget(int)", new[] { "Demo.Child.Widget(int)" })]
    [InlineData("Widget.Widget(string)", new[] { "Demo.Child.Widget(string)" })]
    public void ConstructorName_IsNotTakenForAnInheritedMethod(string symbol, string[] expected)
    {
        const string source = """
            namespace Demo;
            public class Base { public virtual void Widget(int a) { } public virtual void Widget(string a) { } }
            public class Widget : Base { public Widget(int a) { } }
            public class Child : Widget
            {
                public Child() : base(1) { }
                public override void Widget(int a) { }
                public override void Widget(string a) { }
            }
            """;

        Assert.Equal(expected, Names(source, symbol));
    }

    /// <summary>Adds a project App to the solution that references a compiled copy of <paramref name="lib"/>.</summary>
    private static (LoadedSolution Loaded, SymbolResolver Resolver) WithAppOnCompiled(
        Compilation lib, Solution solution, string source, MetadataImportOptions import = MetadataImportOptions.Public)
    {
        using var image = new MemoryStream();
        Assert.True(lib.Emit(image).Success);

        var appId = ProjectId.CreateNewId();
        solution = solution
            .AddProject(ProjectInfo.Create(
                    appId, VersionStamp.Create(), "App", "App", LanguageNames.CSharp,
                    compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, metadataImportOptions: import))
                .WithMetadataReferences([TestReferences.CoreLib, MetadataReference.CreateFromImage(image.ToArray())]))
            .AddDocument(DocumentId.CreateNewId(appId), "App.cs", source, filePath: "App.cs");
        var loaded = new LoadedSolution
        {
            Solution = solution,
            Compilations = new ConcurrentDictionary<ProjectId, Compilation>(solution.ProjectIds.Select(
                id => KeyValuePair.Create(id, solution.GetProject(id)!.GetCompilationAsync().GetAwaiter().GetResult()!))),
        };
        return (loaded, new SymbolResolver(loaded));
    }
}
