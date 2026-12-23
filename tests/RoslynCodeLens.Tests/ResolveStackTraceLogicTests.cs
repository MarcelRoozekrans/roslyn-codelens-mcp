using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tests.Fixtures;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests;

public class ResolveStackTraceLogicTests
{
    private const string SourceText = """
        namespace Demo;
        public class OrderService
        {
            public OrderService(string name) { }
            public int Process(int id)
            {
                int Validate(int x) => x;
                var f = new System.Func<int, int>(y => y);
                return Validate(f(id));
            }
            public async System.Threading.Tasks.Task<int> ProcessAsync(int id)
            {
                await System.Threading.Tasks.Task.Yield();
                return id;
            }
            public System.Collections.Generic.IEnumerable<int> Numbers(int count)
            {
                for (var i = 0; i < count; i++)
                    yield return i;
            }
        }
        public class Repository<T>
        {
            public T? GetById(int key) => default;
        }
        """;

    // Global-namespace Program matching the empirical modern .NET trace fixtures.
    private const string ProgramSource = """
        public class Program
        {
            public static async System.Threading.Tasks.Task Case1_AsyncLambda()
            {
                var f = new System.Func<System.Threading.Tasks.Task>(async () =>
                {
                    await System.Threading.Tasks.Task.Yield();
                });
                await f();
            }
            public static void Case2b_CapturingLocalFunctionWithLambda()
            {
                var captured = 0;
                void Boom() => captured++;
                var f = new System.Func<int>(() => captured);
                Boom();
                f();
            }
        }
        """;

    // Line numbers in this file are asserted below — keep declarations on their lines.
    private const string OverloadSource = """
        namespace Demo;
        public class Dispatcher
        {
            public void Handle(System.Collections.Generic.Dictionary<string, int> map) { }
            public void Handle(string a, int b) { }
            public void Save(System.Collections.Generic.Dictionary<string, int> map) { }
            public void Save(string a, int b) { }
        }
        public class Config
        {
            public Config() { }
            static Config() { }
        }
        public class Repository<TKey, TValue>
        {
            public TValue? GetById(TKey key) => default!;
        }
        """;

    // Explicit interface implementations (#755). Line numbers are asserted below.
    private const string ExplicitSource = """
        namespace Demo.Data;
        public interface IStore { void Insert<T>(T item); void Save(); System.Threading.Tasks.Task SaveAsync(); void Lam(); void Loc(); int Count { get; } }
        public interface IRepo<T> { T Get(int id); System.Threading.Tasks.Task<T> GetAsync(int id); }
        public class Store : IStore, IRepo<string>
        {
            void IStore.Insert<T>(T item) => throw new System.ObjectDisposedException("x");
            void IStore.Save() => throw new System.InvalidOperationException();
            async System.Threading.Tasks.Task IStore.SaveAsync() { await System.Threading.Tasks.Task.Yield(); }
            void IStore.Lam() { System.Action a = () => throw new System.InvalidOperationException(); a(); }
            void IStore.Loc() { int n = 0; void Boom() { n++; } Boom(); }
            int IStore.Count => throw new System.InvalidOperationException();
            string IRepo<string>.Get(int id) => throw new System.InvalidOperationException();
            async System.Threading.Tasks.Task<string> IRepo<string>.GetAsync(int id) { await System.Threading.Tasks.Task.Yield(); return ""; }
            public void Run() => ((IStore)this).Insert(1);
            public class Nested : IStore
            {
                void IStore.Insert<T>(T item) => throw new System.ObjectDisposedException("x");
                void IStore.Save() { }
                System.Threading.Tasks.Task IStore.SaveAsync() => System.Threading.Tasks.Task.CompletedTask;
                void IStore.Lam() { }
                void IStore.Loc() { }
                int IStore.Count => 0;
            }
        }
        public interface IKeyed { void Save(); }
        public interface IKeyed<T> { void Save(); }
        public class Multi : IRepo<int>, IRepo<string>, IKeyed, IKeyed<int>
        {
            int IRepo<int>.Get(int id) => 0;
            string IRepo<string>.Get(int id) => "";
            System.Threading.Tasks.Task<int> IRepo<int>.GetAsync(int id) => System.Threading.Tasks.Task.FromResult(0);
            System.Threading.Tasks.Task<string> IRepo<string>.GetAsync(int id) => System.Threading.Tasks.Task.FromResult("");
            void IKeyed.Save() { }
            void IKeyed<int>.Save() { }
        }
        public class Box : IKeyed { void IKeyed.Save() { } public void Plain() { } }
        public class Box<T> : IKeyed { void IKeyed.Save() { } public void Plain() { } }
        public interface IFinder<T> { void Find<U>(U x); }
        public class Finder : IFinder<int>, IFinder<string>
        {
            void IFinder<int>.Find<U>(U x) { }
            void IFinder<string>.Find<U>(U x) { }
        }
        public class Runner
        {
            public void Run<T>(T x) { }
            public void Pick<T>(int x) { }
            public void Pick<T, U>(int x) { }
        }
        public class Outer<T> { public class Inner { public void Go() { } } }
        public class Outer<T1, T2> { public class Inner { public void Go() { } } }
        public class Host
        {
            public void Work() { void Local<T>(T x) { } Local(1); }
        }
        """;

    // A namespace that shares its name with the types it holds.
    private const string CrateSource = """
        namespace Crate;
        public class Crate { public void Plain() { } }
        public class Crate<T> { public void Plain() { } }
        """;

    private const int ExplicitInsertLine = 6;
    private const int ExplicitSaveLine = 7;
    private const int ExplicitSaveAsyncLine = 8;
    private const int ExplicitLamLine = 9;
    private const int ExplicitLocLine = 10;
    private const int ExplicitCountLine = 11;
    private const int ExplicitGetLine = 12;
    private const int ExplicitGetAsyncLine = 13;
    private const int NestedExplicitInsertLine = 17;
    private const int MultiGetIntLine = 29;
    private const int MultiGetStringLine = 30;
    private const int MultiGetAsyncStringLine = 32;
    private const int MultiKeyedLine = 33;
    private const int MultiKeyedIntLine = 34;
    private const int BoxLine = 36;
    private const int GenericBoxLine = 37;
    private const int FinderStringLine = 42;
    private const int RunnerRunLine = 46;
    private const int RunnerPickOneLine = 47;
    private const int RunnerPickTwoLine = 48;
    private const int OuterOneGoLine = 50;
    private const int OuterTwoGoLine = 51;
    private const int HostWorkLine = 54;
    // Interfaces constructed over an element type and over its array, and a type that exists only as a generic.
    private const string ArraySource = """
        namespace Demo.Data;
        public class Solo<T> { public void Plain() { } }
        public class Arrays : IRepo<int>, IRepo<int[]>
        {
            int IRepo<int>.Get(int id) => 0;
            int[] IRepo<int[]>.Get(int id) => [];
            System.Threading.Tasks.Task<int> IRepo<int>.GetAsync(int id) => System.Threading.Tasks.Task.FromResult(0);
            System.Threading.Tasks.Task<int[]> IRepo<int[]>.GetAsync(int id) => System.Threading.Tasks.Task.FromResult(new int[0]);
        }
        """;

    // An interface with overloads, implemented explicitly by one type.
    private const string OverloadedExplicitSource = """
        namespace Demo.Over;
        public interface IStore { void Insert(); void Insert(int x); void Save(); System.Threading.Tasks.Task Load(); System.Threading.Tasks.Task Load(int x); void Get(int id); void Get(string id); }
        public class Store : IStore
        {
            void IStore.Insert() { }
            void IStore.Insert(int x) { }
            void IStore.Save() { }
            async System.Threading.Tasks.Task IStore.Load() { await System.Threading.Tasks.Task.Yield(); }
            async System.Threading.Tasks.Task IStore.Load(int x) { await System.Threading.Tasks.Task.Yield(); }
            void IStore.Get(int id) { }
            void IStore.Get(string id) { }
        }
        """;

    private const int OverInsertLine = 5;
    private const int OverInsertIntLine = 6;
    private const int OverLoadLine = 8;
    private const int OverLoadIntLine = 9;
    private const int OverGetIntLine = 10;
    private const int OverGetStringLine = 11;
    private const int ArraysGetIntLine = 5;
    private const int ArraysGetIntArrayLine = 6;
    private const int CrateLine = 2;
    private const int GenericCrateLine = 3;

    private const int HandleDictionaryLine = 4;
    private const int SaveDictionaryLine = 6;
    private const int InstanceCtorLine = 11;
    private const int StaticCtorLine = 12;

    private static IReadOnlyList<StackFrameInfo> Resolve(string trace)
        => ResolveFull(trace).Frames;

    private static StackTraceResolution ResolveFull(string trace)
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(
            ("Demo.cs", SourceText), ("Program.cs", ProgramSource), ("Overloads.cs", OverloadSource),
            ("Explicit.cs", ExplicitSource), ("Crate.cs", CrateSource),
            ("Arrays.cs", ArraySource), ("Overloaded.cs", OverloadedExplicitSource));
        var metadata = new MetadataSymbolResolver(loaded, resolver);
        return ResolveStackTraceLogic.Execute(resolver, metadata, trace);
    }

    [Fact]
    public void AsyncStateMachineFrame_ResolvesToSourceMethod_KindAsync()
    {
        var frames = Resolve("at Demo.OrderService+<ProcessAsync>d__2.MoveNext()");
        var f = Assert.Single(frames);
        Assert.Equal("asyncMethod", f.Kind);
        Assert.Equal("source", f.Origin);
        Assert.Contains("ProcessAsync", f.Symbol, StringComparison.Ordinal);
        Assert.Equal("Demo.cs", f.File);
        Assert.NotNull(f.Line);
    }

    [Fact]
    public void IteratorStateMachineFrame_ResolvesToSourceMethod_KindIterator()
    {
        var f = Assert.Single(Resolve("at Demo.OrderService+<Numbers>d__3.MoveNext()"));
        Assert.Equal("iterator", f.Kind);
        Assert.Equal("source", f.Origin);
        Assert.Contains("Numbers", f.Symbol, StringComparison.Ordinal);
    }

    [Fact]
    public void LambdaFrame_ResolvesToEnclosingMethod()
    {
        var f = Assert.Single(Resolve("at Demo.OrderService+<>c.<Process>b__1_0(Int32 y)"));
        Assert.Equal("lambda", f.Kind);
        Assert.Equal("Process", f.EnclosingMethod);
        Assert.Equal("source", f.Origin);
    }

    [Fact]
    public void LambdaFrame_DisplayClassForm_ResolvesToEnclosingMethod()
    {
        var f = Assert.Single(Resolve("at Demo.OrderService+<>c__DisplayClass1_0.<Process>b__1(Int32 y)"));
        Assert.Equal("lambda", f.Kind);
        Assert.Equal("Process", f.EnclosingMethod);
        Assert.Equal("source", f.Origin);
    }

    [Fact]
    public void LocalFunctionFrame_ResolvesToEnclosingMethod()
    {
        var f = Assert.Single(Resolve("at Demo.OrderService.<Process>g__Validate|1_0(Int32 x)"));
        Assert.Equal("localFunction", f.Kind);
        Assert.Equal("Process", f.EnclosingMethod);
        Assert.Equal("source", f.Origin);
    }

    [Fact]
    public void GenericTypeFrame_ResolvesViaStrippedArity()
    {
        var f = Assert.Single(Resolve("at Demo.Repository`1.GetById(Int32 key)"));
        Assert.Equal("source", f.Origin);
        Assert.Contains("GetById", f.Symbol, StringComparison.Ordinal);
    }

    [Fact]
    public void ConstructorFrame_Resolves()
    {
        var f = Assert.Single(Resolve("at Demo.OrderService..ctor(String name)"));
        Assert.Equal("constructor", f.Kind);
        Assert.Equal("source", f.Origin);
    }

    [Fact]
    public void MetadataFrame_ResolvesWithMetadataOrigin_NoLocation()
    {
        var f = Assert.Single(Resolve("at System.String.Concat(String str0, String str1)"));
        Assert.Equal("metadata", f.Origin);
        Assert.Null(f.File);
    }

    [Fact]
    public void UnknownFrame_ComesBackUnresolved_WithParsedSymbol()
    {
        var f = Assert.Single(Resolve("at Vendor.Thing.DoIt()"));
        Assert.Equal("unresolved", f.Origin);
        Assert.Contains("Vendor.Thing.DoIt", f.Symbol, StringComparison.Ordinal);
    }

    [Fact]
    public void FrameWithExplicitFileLine_KeepsExactLocation()
    {
        var f = Assert.Single(Resolve(
            @"at Demo.OrderService.Process(Int32 id) in C:\real\Demo.cs:line 99"));
        Assert.Equal(@"C:\real\Demo.cs", f.File);
        Assert.Equal(99, f.Line);
        Assert.Equal("source", f.Origin);
    }

    [Fact]
    public void ExceptionHeaders_BecomeExceptionItems_InOrder()
    {
        var frames = Resolve("""
            System.InvalidOperationException: boom
               at Demo.OrderService.Process(Int32 id)
            """);
        Assert.Equal(2, frames.Count);
        Assert.Equal("exception", frames[0].Kind);
        Assert.Equal(0, frames[0].Index);
        Assert.Equal(1, frames[1].Index);
    }

    [Fact]
    public void EmptyOrNoiseOnlyInput_ThrowsInvalidArgument()
    {
        var ex = Assert.Throws<McpToolException>(() => Resolve("no frames here at all"));
        Assert.Equal(ToolErrorCode.InvalidArgument, ex.Code);
    }

    // ---- item 8: multi-line noise still throws (fallback is single-line only) ----

    [Fact]
    public void MultiLineNoiseOnlyInput_ThrowsInvalidArgument()
    {
        var ex = Assert.Throws<McpToolException>(() => Resolve("noise line one\nnoise line two"));
        Assert.Equal(ToolErrorCode.InvalidArgument, ex.Code);
    }

    // ---- items 1/2: empirical dot-nested modern .NET frames resolve to source ----

    [Fact]
    public void Empirical_AsyncLambdaFrame_DotNested_ResolvesToSource()
    {
        var f = Assert.Single(Resolve("at Program.<>c.<<Case1_AsyncLambda>b__8_0>d.MoveNext()"));
        Assert.Equal("lambda", f.Kind);
        Assert.Equal("Case1_AsyncLambda", f.EnclosingMethod);
        Assert.Equal("source", f.Origin);
        Assert.Equal("Program.cs", f.File);
    }

    [Fact]
    public void Empirical_LocalFunctionFrame_DotNestedDisplayClass_ResolvesToSource()
    {
        var f = Assert.Single(Resolve(
            "at Program.<>c__DisplayClass10_0.<Case2b_CapturingLocalFunctionWithLambda>g__Boom|1()"));
        Assert.Equal("localFunction", f.Kind);
        Assert.Equal("Case2b_CapturingLocalFunctionWithLambda", f.EnclosingMethod);
        Assert.Equal("source", f.Origin);
        Assert.Equal("Program.cs", f.File);
    }

    // ---- items 4/5: AOT offset frames parse; garbage frame-like lines interleave ----

    [Fact]
    public void FrameLikeGarbage_EmitsUnknownItem_InOrder_AndIsCounted()
    {
        var result = ResolveFull("""
            System.InvalidOperationException: boom
               at ???bogus
               at MyApp.Foo.Bar() + 0x39
            """);
        Assert.Equal(3, result.Frames.Count);
        Assert.Equal(1, result.SkippedFrameLike);

        var unknown = result.Frames[1];
        Assert.Equal(1, unknown.Index);
        Assert.Equal("unknown", unknown.Kind);
        Assert.Equal("unresolved", unknown.Origin);
        Assert.Equal("at ???bogus", unknown.Symbol);
        Assert.Null(unknown.File);
        Assert.Null(unknown.Line);

        // The AOT frame now parses (offset tolerated) instead of being dropped.
        var aot = result.Frames[2];
        Assert.Equal(2, aot.Index);
        Assert.Contains("MyApp.Foo", aot.Symbol, StringComparison.Ordinal);
    }

    // ---- item 9: overload pick counts only top-level commas ----

    [Fact]
    public void OverloadPick_RuntimeGenericInstantiationCommas_DoNotCountAsParameters()
    {
        var f = Assert.Single(Resolve(
            "at Demo.Dispatcher.Handle(System.Collections.Generic.Dictionary`2[System.String,System.Int32] map)"));
        Assert.Equal("source", f.Origin);
        Assert.Equal(HandleDictionaryLine, f.Line); // 1-arg Dictionary overload, not Handle(string, int)
    }

    [Fact]
    public void OverloadPick_DemystifiedGenericAngleCommas_DoNotCountAsParameters()
    {
        var f = Assert.Single(Resolve("at void Demo.Dispatcher.Save(Dictionary<string, int> map)"));
        Assert.Equal("source", f.Origin);
        Assert.Equal(SaveDictionaryLine, f.Line); // 1-arg Dictionary overload, not Save(string, int)
    }

    // ---- item 10: '.cctor' resolves to the static constructor ----

    [Fact]
    public void StaticConstructorFrame_ResolvesToStaticCtorDeclaration()
    {
        var f = Assert.Single(Resolve("at Demo.Config..cctor()"));
        Assert.Equal("constructor", f.Kind);
        Assert.Equal("source", f.Origin);
        Assert.Equal(StaticCtorLine, f.Line);
    }

    [Fact]
    public void InstanceConstructorFrame_StillResolvesToInstanceCtorDeclaration()
    {
        var f = Assert.Single(Resolve("at Demo.Config..ctor()"));
        Assert.Equal("constructor", f.Kind);
        Assert.Equal("source", f.Origin);
        Assert.Equal(InstanceCtorLine, f.Line);
    }

    // ---- item 11: metadata/source name forms for generic types ----

    [Fact]
    public void DemystifiedGenericTypeFrame_WithSpacedTypeArgs_ResolvesToSource()
    {
        var f = Assert.Single(Resolve("at TValue Demo.Repository<TKey, TValue>.GetById(TKey key)"));
        Assert.Equal("source", f.Origin);
        Assert.Contains("GetById", f.Symbol, StringComparison.Ordinal);
    }

    [Fact]
    public void DemystifiedGenericTypeFrame_WithoutSpaces_ResolvesViaAngleStrippedLookup()
    {
        var f = Assert.Single(Resolve("at TValue Demo.Repository<TKey,TValue>.GetById(TKey key)"));
        Assert.Equal("source", f.Origin);
        Assert.Contains("GetById", f.Symbol, StringComparison.Ordinal);
    }

    [Fact]
    public void RuntimeGenericMetadataFrame_BacktickForm_ResolvesToMetadata()
    {
        var f = Assert.Single(Resolve("at System.Collections.Generic.List`1.Add(T item)"));
        Assert.Equal("metadata", f.Origin);
        Assert.Contains("Add", f.Symbol, StringComparison.Ordinal);
        Assert.Null(f.File);
    }

    // ---- #755: explicit interface implementations ----
    // Frame texts are verbatim runtime output (.NET 10) or compiler-generated names of the same members.

    [Theory]
    [InlineData("at Demo.Data.Store.Demo.Data.IStore.Insert[T](T item)", ExplicitInsertLine)]
    [InlineData("at Demo.Data.Store.Demo.Data.IStore.Save()", ExplicitSaveLine)]
    [InlineData("at Demo.Data.Store.Demo.Data.IStore.SaveAsync()", ExplicitSaveAsyncLine)]
    [InlineData("at Demo.Data.Store.Demo.Data.IRepo<System.String>.Get(Int32 id)", ExplicitGetLine)]
    [InlineData("at Demo.Data.Store.Demo.Data.IStore.get_Count()", ExplicitCountLine)]
    [InlineData("at Demo.Data.Store.Nested.Demo.Data.IStore.Insert[T](T item)", NestedExplicitInsertLine)]
    [InlineData("at Demo.Data.Store+Nested.Demo.Data.IStore.Insert[T](T item)", NestedExplicitInsertLine)]
    public void ExplicitImplementationFrame_ResolvesToSource(string trace, int expectedLine)
    {
        var f = Assert.Single(Resolve(trace));
        Assert.Equal("source", f.Origin);
        Assert.Equal("method", f.Kind);
        Assert.Equal("Explicit.cs", f.File);
        Assert.Equal(expectedLine, f.Line);
    }

    [Fact]
    public void ExplicitImplementationFrame_SymbolNamesTheImplementation()
    {
        var f = Assert.Single(Resolve("at Demo.Data.Store.Demo.Data.IStore.Insert[T](T item)"));
        Assert.Contains("Store", f.Symbol, StringComparison.Ordinal);
        Assert.Contains("IStore.Insert", f.Symbol, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("at Demo.Data.Store.<Demo-Data-IStore-SaveAsync>d__2.MoveNext()", ExplicitSaveAsyncLine)]
    [InlineData("at Demo.Data.Store+<Demo-Data-IRepo<System-String>-GetAsync>d__0.MoveNext()", ExplicitGetAsyncLine)]
    public void ExplicitImplementationStateMachineFrame_ResolvesToSource(string trace, int expectedLine)
    {
        var f = Assert.Single(Resolve(trace));
        Assert.Equal("asyncMethod", f.Kind);
        Assert.Equal("source", f.Origin);
        Assert.Equal(expectedLine, f.Line);
    }

    [Fact]
    public void LambdaInExplicitImplementation_ResolvesToEnclosingImplementation()
    {
        var f = Assert.Single(Resolve("at Demo.Data.Store.<>c.<Demo.Data.IStore.Lam>b__3_0()"));
        Assert.Equal("lambda", f.Kind);
        Assert.Equal("source", f.Origin);
        Assert.Equal(ExplicitLamLine, f.Line);
    }

    [Fact]
    public void LocalFunctionInExplicitImplementation_ResolvesToEnclosingImplementation()
    {
        var f = Assert.Single(Resolve(
            "at Demo.Data.Store.<Demo.Data.IStore.Loc>g__Boom|4_0(<>c__DisplayClass4_0&)"));
        Assert.Equal("localFunction", f.Kind);
        Assert.Equal("source", f.Origin);
        Assert.Equal(ExplicitLocLine, f.Line);
    }

    [Fact]
    public void ExplicitImplementationFrame_InMetadata_ResolvesToMetadata()
    {
        var f = Assert.Single(Resolve("at System.Collections.Generic.List`1.System.Collections.IList.Add(Object item)"));
        Assert.Equal("metadata", f.Origin);
        Assert.Equal("method", f.Kind);
        // The full name, which peek_il reads: a short one could be the full name of another type's member.
        Assert.Equal("System.Collections.Generic.List<T>.System.Collections.IList.Add(object)", f.Symbol);
    }

    // One type can implement several constructions or arities of an interface; the frame's
    // interface type arguments pick the implementation.
    [Theory]
    [InlineData("at Demo.Data.Multi.Demo.Data.IRepo<System.Int32>.Get(Int32 id)", MultiGetIntLine)]
    [InlineData("at Demo.Data.Multi.Demo.Data.IRepo<System.String>.Get(Int32 id)", MultiGetStringLine)]
    [InlineData("at Demo.Data.Multi.Demo.Data.IKeyed.Save()", MultiKeyedLine)]
    [InlineData("at Demo.Data.Multi.Demo.Data.IKeyed<System.Int32>.Save()", MultiKeyedIntLine)]
    [InlineData("at Demo.Data.Multi+<Demo-Data-IRepo<System-String>-GetAsync>d__3.MoveNext()", MultiGetAsyncStringLine)]
    public void ExplicitImplementationFrame_OfOneOfSeveralConstructions_ResolvesToThatConstruction(
        string trace, int expectedLine)
    {
        var f = Assert.Single(Resolve(trace));
        Assert.Equal("source", f.Origin);
        Assert.Equal(expectedLine, f.Line);
    }

    // Demystified frames keep the interface's type arguments, written as C# keywords.
    [Theory]
    [InlineData("at int Demo.Data.Multi.Demo.Data.IRepo<int>.Get(int id)", MultiGetIntLine)]
    [InlineData("at string Demo.Data.Multi.Demo.Data.IRepo<string>.Get(int id)", MultiGetStringLine)]
    [InlineData("at void Demo.Data.Multi.Demo.Data.IKeyed.Save()", MultiKeyedLine)]
    [InlineData("at void Demo.Data.Multi.Demo.Data.IKeyed<int>.Save()", MultiKeyedIntLine)]
    public void DemystifiedExplicitImplementationFrame_OfOneOfSeveralConstructions_ResolvesToThatConstruction(
        string trace, int expectedLine)
    {
        var f = Assert.Single(Resolve(trace));
        Assert.Equal("source", f.Origin);
        Assert.Equal(expectedLine, f.Line);
    }

    // An interface constructed over an array is told apart from the one over its element type.
    [Theory]
    [InlineData("at int Demo.Data.Arrays.Demo.Data.IRepo<int>.Get(int id)", ArraysGetIntLine)]
    [InlineData("at int[] Demo.Data.Arrays.Demo.Data.IRepo<int[]>.Get(int id)", ArraysGetIntArrayLine)]
    [InlineData("at Demo.Data.Arrays.Demo.Data.IRepo<System.Int32>.Get(Int32 id)", ArraysGetIntLine)]
    [InlineData("at Demo.Data.Arrays.Demo.Data.IRepo<System.Int32[]>.Get(Int32 id)", ArraysGetIntArrayLine)]
    public void ExplicitImplementationFrame_OfAnArrayConstruction_ResolvesToThatConstruction(string trace, int expectedLine)
    {
        var f = Assert.Single(Resolve(trace));
        Assert.Equal("source", f.Origin);
        Assert.Equal(expectedLine, f.Line);
    }

    [Fact]
    public void ExplicitImplementationFrame_DeclaredInTwoAssemblies_StaysUnresolved()
    {
        // Each project declares its own Ns.Store : Ns.IStore, so the frame fits two declarations: no guess.
        const string StoreSource = """
            namespace Ns;
            public interface IStore { void Insert(); }
            public class Store : IStore { void IStore.Insert() { } }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(
            ("First", [("First/Store.cs", StoreSource)]), ("Second", [("Second/Store.cs", StoreSource)]));
        var metadata = new MetadataSymbolResolver(loaded, resolver);

        var f = Assert.Single(ResolveStackTraceLogic.Execute(resolver, metadata, "at Ns.Store.Ns.IStore.Insert()").Frames);

        Assert.Equal("unresolved", f.Origin);
        Assert.Null(f.Line);
    }

    [Fact]
    public void RuntimeFrame_OfANonGenericTypeThatOnlyExistsAsGeneric_DoesNotResolveToTheGenericType()
    {
        // "Solo" states arity 0; only Solo<T> exists, so neither its method nor the type itself is the frame's.
        var f = Assert.Single(Resolve("at Demo.Data.Solo.Plain()"));
        Assert.NotEqual("source", f.Origin);
        Assert.Null(f.Line);
    }

    [Fact]
    public void RuntimeFrame_OfAGenericTypeThatOnlyExistsAsGeneric_StillResolves()
    {
        var f = Assert.Single(Resolve("at Demo.Data.Solo`1.Plain()"));
        Assert.Equal("source", f.Origin);
        Assert.Equal(2, f.Line);
    }

    [Fact]
    public void ExplicitImplementationFrame_ThatCannotPickAConstruction_StaysUnresolved()
    {
        // Two implementations fit the stripped name and neither matches the frame's
        // type arguments: no guess.
        var f = Assert.Single(Resolve("at Demo.Data.Multi.Demo.Data.IRepo<Demo.Data.Unknown>.Get(Int32 id)"));
        Assert.Equal("unresolved", f.Origin);
        Assert.Null(f.Line);
    }

    // A runtime frame spells a generic type's arity ("Box`1"); the lookup must not settle for
    // the non-generic type of the same name.
    [Theory]
    [InlineData("at Demo.Data.Box`1.Demo.Data.IKeyed.Save()", GenericBoxLine)]
    [InlineData("at Demo.Data.Box.Demo.Data.IKeyed.Save()", BoxLine)]
    [InlineData("at Demo.Data.Box`1.Plain()", GenericBoxLine)]
    [InlineData("at Demo.Data.Box.Plain()", BoxLine)]
    [InlineData("at void Demo.Data.Box<T>.Demo.Data.IKeyed.Save()", GenericBoxLine)]
    [InlineData("at void Demo.Data.Box.Demo.Data.IKeyed.Save()", BoxLine)]
    public void Frame_OfGenericAndNonGenericTypeOfOneName_ResolvesToTheArityItNames(string trace, int expectedLine)
    {
        var f = Assert.Single(Resolve(trace));
        Assert.Equal("source", f.Origin);
        Assert.Equal(expectedLine, f.Line);
    }

    // Demystified frames write method type parameters as "<U>", runtime frames as "[U]".
    [Theory]
    [InlineData("at void Demo.Data.Finder.Demo.Data.IFinder<string>.Find<U>(U x)", FinderStringLine)]
    [InlineData("at Demo.Data.Finder.Demo.Data.IFinder<System.String>.Find[U](U x)", FinderStringLine)]
    [InlineData("at void Demo.Data.Runner.Run<T>(T x)", RunnerRunLine)]
    public void GenericMethodFrame_ResolvesToTheMethod(string trace, int expectedLine)
    {
        var f = Assert.Single(Resolve(trace));
        Assert.Equal("source", f.Origin);
        Assert.Equal(expectedLine, f.Line);
        Assert.Contains("(", f.Symbol, StringComparison.Ordinal); // a method, not its containing type
    }

    // Method overloads that differ only in their number of type parameters.
    [Theory]
    [InlineData("at Demo.Data.Runner.Pick[T](Int32 x)", RunnerPickOneLine)]
    [InlineData("at Demo.Data.Runner.Pick[T,U](Int32 x)", RunnerPickTwoLine)]
    [InlineData("at void Demo.Data.Runner.Pick<T>(int x)", RunnerPickOneLine)]
    [InlineData("at void Demo.Data.Runner.Pick<T, U>(int x)", RunnerPickTwoLine)]
    public void GenericMethodFrame_ResolvesToTheOverloadOfItsArity(string trace, int expectedLine)
    {
        var f = Assert.Single(Resolve(trace));
        Assert.Equal("source", f.Origin);
        Assert.Equal(expectedLine, f.Line);
    }

    // Every segment's arity counts, not only the last one's: Inner is non-generic in both outers.
    [Theory]
    [InlineData("at Demo.Data.Outer`1.Inner.Go()", OuterOneGoLine)]
    [InlineData("at Demo.Data.Outer`2.Inner.Go()", OuterTwoGoLine)]
    [InlineData("at Demo.Data.Outer`1+Inner.Go()", OuterOneGoLine)]
    [InlineData("at Demo.Data.Outer`2+Inner.Go()", OuterTwoGoLine)]
    public void NestedTypeFrame_ResolvesToTheOuterTypeOfTheArityItNames(string trace, int expectedLine)
    {
        var f = Assert.Single(Resolve(trace));
        Assert.Equal("source", f.Origin);
        Assert.Equal(expectedLine, f.Line);
    }

    // The arity is read from the type segment, not from a namespace segment of the same name.
    [Theory]
    [InlineData("at Crate.Crate`1.Plain()", GenericCrateLine)]
    [InlineData("at Crate.Crate.Plain()", CrateLine)]
    public void Frame_InNamespaceOfTheTypesName_ResolvesToTheArityItNames(string trace, int expectedLine)
    {
        var f = Assert.Single(Resolve(trace));
        Assert.Equal("source", f.Origin);
        Assert.Equal(expectedLine, f.Line);
    }

    [Fact]
    public void Frame_WithAnArityTooLargeForInt_StaysUnresolvedAndTheOthersResolve()
    {
        var frames = Resolve("""
               at Demo.Data.Box`2147483648.Plain()
               at Demo.Data.Box`1.Plain()
            """);
        Assert.Equal(["unresolved", "source"], frames.Select(f => f.Origin), StringComparer.Ordinal);
        Assert.Equal(GenericBoxLine, frames[1].Line);
    }

    [Fact]
    public void IssueTrace_AllSourceFramesResolve()
    {
        var frames = Resolve("""
            System.ObjectDisposedException: Cannot access a disposed object.
               at Demo.Data.Store.Demo.Data.IStore.Insert[T](T item)
               at Demo.Data.Store.Demo.Data.IStore.Save()
               at Demo.Data.Store.Run()
            """);
        Assert.Equal(["metadata", "source", "source", "source"], frames.Select(f => f.Origin), StringComparer.Ordinal);
    }

    // A frame that names no type parameters on a method names a non-generic one; the metadata
    // fallback must not hand back the generic method the arity filter rejected.
    [Theory]
    [InlineData("at Demo.Data.Runner.Run(T x)")]
    [InlineData("at void Demo.Data.Runner.Run(T x)")]
    public void NonGenericMethodFrame_DoesNotResolveToTheGenericMethod(string trace)
    {
        var f = Assert.Single(Resolve(trace));
        Assert.Equal("unresolved", f.Origin);
        Assert.Null(f.Line);
    }

    // A runtime local-function frame writes the generated method's type parameters, not the
    // enclosing method's: "[T]" belongs to Local<T>, and Work is not generic.
    [Fact]
    public void GenericLocalFunctionFrame_ResolvesToTheNonGenericEnclosingMethod()
    {
        var f = Assert.Single(Resolve("at Demo.Data.Host.<Work>g__Local|0_0[T](T x)"));
        Assert.Equal("localFunction", f.Kind);
        Assert.Equal("source", f.Origin);
        Assert.Equal(HostWorkLine, f.Line);
        Assert.Contains("Work(", f.Symbol, StringComparison.Ordinal);
    }

    // The type index keeps one instance of a multi-targeted type; a member that only another target
    // framework declares must still be found, on the arity-corrected path and for explicit
    // implementations alike.
    private const string MultiTargetSource = """
        namespace Mt;
        public interface IKeyed { void Save(); }
        public class Outer<T>
        {
            public class Inner
            {
        #if LATER
                public void Go() { }
        #endif
            }
        }
        public class Outer<T1, T2> { public class Inner { } }
        #if LATER
        public class Box : IKeyed { void IKeyed.Save() { } }
        #else
        public class Box { }
        #endif
        """;

    [Theory]
    [InlineData("at Mt.Outer`1.Inner.Go()", 8)]
    [InlineData("at Mt.Box.Mt.IKeyed.Save()", 14)]
    public void Frame_OfMemberDeclaredInOneTargetFrameworkOnly_Resolves(string trace, int expectedLine)
    {
        var (loaded, resolver) = RenameTestWorkspace.CreateMultiTargeted(
            "Mt", [("net8.0", []), ("net9.0", ["LATER"])], ("Mt/Mt.cs", MultiTargetSource));
        var metadata = new MetadataSymbolResolver(loaded, resolver);

        var f = Assert.Single(ResolveStackTraceLogic.Execute(resolver, metadata, trace).Frames);

        Assert.Equal("source", f.Origin);
        Assert.Equal(expectedLine, f.Line);
    }

    // A metadata type inherits overloads that differ in type parameters or in parameters alone. The lookup through the
    // base chain must pick the overload of the frame's arity and parameter count, not the first of that name.
    [Theory]
    [InlineData("at Lib.Derived.Convert[T](T x)", "Convert<T>(T)")]
    [InlineData("at Lib.Derived.Convert[T](T x, T y)", "Convert<T>(T, T)")]
    [InlineData("at Lib.Derived.Convert(Int32 x)", "Convert(int)")]
    public void FrameOfInheritedMetadataOverload_ResolvesToTheOverloadOfItsArity(string trace, string expected)
    {
        var f = ResolveAgainstLibrary("""
            namespace Lib;
            public class Base
            {
                public int Convert(int x) => x;
                public T Convert<T>(T x) => x;
                public T Convert<T>(T x, T y) => y;
            }
            public class Derived : Base { }
            """, trace);

        Assert.Equal("metadata", f.Origin);
        Assert.Contains(expected, f.Symbol, StringComparison.Ordinal);
    }

    // The member of a non-generic metadata type can be declared on a generic base: the arity the frame states is the
    // derived type's, not the base's.
    [Theory]
    [InlineData("at Lib.Derived.Plain()", "Base<int>.Plain()")]
    [InlineData("at Lib.Wrapper`1.Plain()", "Base<T>.Plain()")]
    public void FrameOfMemberInheritedFromAGenericMetadataBase_Resolves(string trace, string expected)
    {
        var f = ResolveAgainstLibrary("""
            namespace Lib;
            public class Base<T> { public void Plain() { } }
            public class Derived : Base<int> { }
            public class Wrapper<T> : Base<T> { }
            """, trace);

        Assert.Equal("metadata", f.Origin);
        Assert.Contains(expected, f.Symbol, StringComparison.Ordinal);
    }

    // The frame's parameters pick among overloads of one interface member before the
    // one-declaration check, which guards against copies of the type in two assemblies.
    [Theory]
    [InlineData("at Demo.Over.Store.Demo.Over.IStore.Insert()", OverInsertLine)]
    [InlineData("at Demo.Over.Store.Demo.Over.IStore.Insert(Int32 x)", OverInsertIntLine)]
    [InlineData("at void Demo.Over.Store.Demo.Over.IStore.Insert()", OverInsertLine)]
    [InlineData("at void Demo.Over.Store.Demo.Over.IStore.Insert(int x)", OverInsertIntLine)]
    public void ExplicitImplementationFrame_OfAnOverload_ResolvesToThatOverload(string trace, int expectedLine)
    {
        var f = Assert.Single(Resolve(trace));
        Assert.Equal("source", f.Origin);
        Assert.Equal(expectedLine, f.Line);
    }

    // A frame names its type in full: a global-namespace Store is not Demo.Over.Store.
    [Fact]
    public void ExplicitImplementationFrame_OfAGlobalTypeOutsideTheSolution_StaysUnresolved()
    {
        var f = Assert.Single(Resolve("at Store.Demo.Over.IStore.Save()"));
        Assert.Equal("unresolved", f.Origin);
    }

    // A runtime state machine frame's parameters are MoveNext's, so they cannot pick between overloads.
    [Fact]
    public void StateMachineFrame_OfAnExplicitOverload_DoesNotGuessTheOverload()
    {
        var f = Assert.Single(Resolve("at Demo.Over.Store.<Demo-Over-IStore-Load>d__4.MoveNext()"));
        Assert.Equal("unresolved", f.Origin);
        Assert.Null(f.Line);
    }

    // The ordinary path holds a frame to its full type name too.
    [Theory]
    [InlineData("at Store.Run()")]
    [InlineData("at Store..ctor()")]
    public void Frame_OfAGlobalTypeOutsideTheSolution_DoesNotResolveToANamespacedNamesake(string trace)
    {
        var f = Assert.Single(Resolve(trace));
        Assert.Equal("unresolved", f.Origin);
    }

    // Each project declares its own Ns.Util.Run, so the frame fits two declarations: no guess.
    [Fact]
    public void Frame_DeclaredInTwoAssemblies_StaysUnresolved()
    {
        const string UtilSource = "namespace Ns; public class Util { public void Run() { } }";
        var (loaded, resolver) = RenameTestWorkspace.Create(
            ("First", [("First/Util.cs", UtilSource)]), ("Second", [("Second/Util.cs", UtilSource)]));
        var metadata = new MetadataSymbolResolver(loaded, resolver);

        var f = Assert.Single(ResolveStackTraceLogic.Execute(resolver, metadata, "at Ns.Util.Run()").Frames);

        Assert.Equal("unresolved", f.Origin);
        Assert.Null(f.Line);
    }

    // Overloads of one parameter count are told apart by the parameter types the frame lists.
    [Theory]
    [InlineData("at Demo.Over.Store.Demo.Over.IStore.Get(Int32 id)", OverGetIntLine)]
    [InlineData("at Demo.Over.Store.Demo.Over.IStore.Get(String id)", OverGetStringLine)]
    [InlineData("at void Demo.Over.Store.Demo.Over.IStore.Get(int id)", OverGetIntLine)]
    [InlineData("at void Demo.Over.Store.Demo.Over.IStore.Get(string id)", OverGetStringLine)]
    public void ExplicitImplementationFrame_OfOverloadsOfOneCount_ResolvesByParameterTypes(string trace, int expectedLine)
    {
        var f = Assert.Single(Resolve(trace));
        Assert.Equal("source", f.Origin);
        Assert.Equal(expectedLine, f.Line);
    }

    // No overload takes the frame's parameter count, so none is the method that ran.
    [Fact]
    public void Frame_WithAParameterCountNoOverloadHas_StaysUnresolved()
    {
        var f = Assert.Single(Resolve("at Demo.Over.Store.Demo.Over.IStore.Insert(Int32 a, Int32 b)"));
        Assert.Null(f.Line);
        Assert.DoesNotContain("Insert(", f.Symbol, StringComparison.Ordinal);
    }

    private const string OverloadLibrary = """
        namespace Lib;
        public class Svc
        {
            public System.Threading.Tasks.Task Load() => null;
            public System.Threading.Tasks.Task Load(int x) => null;
            public void Put(int x) { }
            public void Put(string x) { }
            public void Opt(int x) { }
            public void Opt(int? x) { }
        }
        """;

    // In metadata too, a state machine frame cannot pick an overload, and parameter types pick among one count.
    [Theory]
    [InlineData("at Lib.Svc.<Load>d__0.MoveNext()", null)]
    [InlineData("at Lib.Svc.Put(String x)", "Put(string)")]
    [InlineData("at Lib.Svc.Put(Int32 x)", "Put(int)")]
    [InlineData("at Lib.Svc.Opt(Int32 x)", "Opt(int)")]
    [InlineData("at Lib.Svc.Opt(Nullable`1 x)", "Opt(int?)")]
    [InlineData("at void Lib.Svc.Opt(int? x)", "Opt(int?)")]
    public void MetadataFrame_OfOverloads_ResolvesOnlyTheOverloadTheFrameNames(string trace, string? expected)
    {
        var f = ResolveAgainstLibrary(OverloadLibrary, trace);
        if (expected == null)
        {
            Assert.DoesNotContain("Load(", f.Symbol, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal("metadata", f.Origin);
            Assert.Contains(expected, f.Symbol, StringComparison.Ordinal);
        }
    }

    // A constructor of a type declared in two assemblies fits two declarations too: no guess.
    [Theory]
    [InlineData("at Ns.Util..ctor(Int32 x)")]
    [InlineData("at Ns.Util..cctor()")]
    public void ConstructorFrame_OfATypeDeclaredInTwoAssemblies_StaysUnresolved(string trace)
    {
        const string UtilSource = "namespace Ns; public class Util { static Util() { } public Util(int x) { } }";
        var (loaded, resolver) = RenameTestWorkspace.Create(
            ("First", [("First/Util.cs", UtilSource)]), ("Second", [("Second/Util.cs", UtilSource)]));
        var metadata = new MetadataSymbolResolver(loaded, resolver);

        var f = Assert.Single(ResolveStackTraceLogic.Execute(resolver, metadata, trace).Frames);

        Assert.Null(f.Line);
    }

    // A lambda frame's runtime type is the closure ("Q.S.<>c"), so it does not spell a split point such as "Q.S.Q":
    // that split states no arities, and the nested type it names holds no implementation, so the next split is tried.
    [Fact]
    public void LambdaInExplicitImplementation_BesideANestedTypeNamedLikeTheNamespace_ResolvesToTheImplementation()
    {
        const string Source = """
            namespace Q;
            public interface I { void Lam(); }
            public class S : I
            {
                void I.Lam() { System.Action a = () => { }; a(); }
                public class Q { }
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(("Q.cs", Source));
        var metadata = new MetadataSymbolResolver(loaded, resolver);

        var f = Assert.Single(ResolveStackTraceLogic.Execute(resolver, metadata, "at Q.S.<>c.<Q.I.Lam>b__0_0()").Frames);

        Assert.Equal("source", f.Origin);
        Assert.Equal(5, f.Line);
    }

    // A backtick without a number states no arity, so the frame is not taken for the non-generic Box.
    [Fact]
    public void RuntimeFrame_WithANonNumericBacktick_DoesNotResolveToTheTypeWithoutIt()
    {
        var f = Assert.Single(Resolve("at Demo.Data.Box`x.Plain()"));
        Assert.Equal("unresolved", f.Origin);
        Assert.Null(f.Line);
    }

    // A member reached through a base interface, or through more than one base class, is the frame's member.
    [Theory]
    [InlineData("at Lib.IChild.Do()", "IParent.Do()")]
    [InlineData("at Lib.Derived.Plain()", "Root.Plain()")]
    public void MetadataFrame_OfAMemberDeclaredFurtherUp_Resolves(string trace, string expected)
    {
        var f = ResolveAgainstLibrary(
            """
            namespace Lib;
            public interface IParent { void Do() { } }
            public interface IChild : IParent { }
            public class Root { public void Plain() { } }
            public class Mid : Root { }
            public class Derived : Mid { }
            """,
            trace);
        Assert.Equal("metadata", f.Origin);
        Assert.Contains(expected, f.Symbol, StringComparison.Ordinal);
    }

    // A member access on IChild sees the overloads of both base interfaces. A line without parameters names neither;
    // one with them names its overload. An override or a hiding member is one method with the member it replaces,
    // and a member of the frame's own type keeps to that type's overloads.
    [Theory]
    [InlineData("Lib.IChild.Do", null)]
    [InlineData("at Lib.IChild.Do(Int32 x)", "ILeft.Do(int)")]
    [InlineData("at Lib.IChild.Do(String s)", "IRight.Do(string)")]
    [InlineData("Lib.Derived.Run", "Derived.Run()")]
    [InlineData("Lib.Leaf.Run", "Derived.Run()")]
    [InlineData("at Lib.Leaf.Map[T](T item)", "Derived.Map<T>(T)")]
    [InlineData("Lib.Derived.Map", "Derived.Map<T>(T)")]
    [InlineData("Lib.Leaf.Map", "Derived.Map<T>(T)")]
    [InlineData("Lib.Leaf.Hide", "Derived.Hide(int)")]
    [InlineData("at Lib.Leaf.Keep(Int32 x)", "Base.Keep(int)")]
    [InlineData("at Lib.Leaf.Keep(String s)", "Derived.Keep(string)")]
    [InlineData("Lib.Leaf.Keep", null)]
    [InlineData("at Lib.IGrandChild.Gen[T](System.Collections.Generic.List`1[T] items)", "IChild.Gen<T>(List<T>)")]
    public void MetadataFrame_SeesTheOverloadsOfEveryBase(string trace, string? expected)
    {
        var f = ResolveAgainstLibrary(
            """
            namespace Lib;
            public interface ILeft { void Do(int x); void Gen<T>(System.Collections.Generic.List<T> items); }
            public interface IRight { void Do(string s); }
            public interface IChild : ILeft, IRight { new void Gen<T>(System.Collections.Generic.List<T> items); }
            public interface IGrandChild : IChild { }
            public class Base
            {
                public virtual void Run() { }
                public virtual void Map<T>(T item) { }
                public void Hide(int x) { }
                public void Keep(int x) { }
            }
            public class Derived : Base
            {
                public override void Run() { }
                public override void Map<T>(T item) { }
                public new void Hide(int x) { }
                public void Keep(string s) { }
            }
            public class Leaf : Derived { }
            """,
            trace);
        if (expected == null)
        {
            Assert.Equal("unresolved", f.Origin);
            Assert.Null(f.Line);
        }
        else
        {
            Assert.Contains(expected, f.Symbol, StringComparison.Ordinal);
        }
    }

    // A frame that readably names another construction or other parameter types than any declaration has is no
    // frame of that declaration: Store implements IRepo<string> with Get(int) only.
    [Theory]
    [InlineData("at Demo.Data.Store.Demo.Data.IRepo<System.Int32>.Get(Int32 id)")]
    [InlineData("at Demo.Data.Store.Demo.Data.IRepo<System.String>.Get(String id)")]
    [InlineData("at string Demo.Data.Store.Demo.Data.IRepo<int>.Get(int id)")]
    public void ExplicitImplementationFrame_ThatContradictsTheDeclaration_DoesNotResolveToIt(string trace)
    {
        var f = Assert.Single(Resolve(trace));
        Assert.Equal("unresolved", f.Origin);
        Assert.Null(f.Line);
    }

    // An interface nested in a generic type takes no type arguments of its own: the outer type's are not held to it.
    [Theory]
    [InlineData("at Nn.NBox.Nn.Outer<System.Nullable<System.Int32>>.IInner.Get()")]
    [InlineData("at int Nn.NBox.Nn.Outer<int?>.IInner.Get()")]
    public void ExplicitImplementationFrame_OfAnInterfaceNestedInAGenericType_Resolves(string trace)
    {
        const string Source = """
            namespace Nn;
            public class Outer<T> { public interface IInner { int Get(); } }
            public class NBox : Outer<int?>.IInner
            {
                int Outer<int?>.IInner.Get() => 0;
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(("Nn.cs", Source));
        var metadata = new MetadataSymbolResolver(loaded, resolver);

        var f = Assert.Single(ResolveStackTraceLogic.Execute(resolver, metadata, trace).Frames);

        Assert.Equal("source", f.Origin);
        Assert.Equal(5, f.Line);
    }

    // A frame of an instantiated generic method writes the concrete types; a type parameter takes any of them.
    [Theory]
    [InlineData("at Demo.Data.Runner.Run[Int32](Int32 x)")]
    [InlineData("at void Demo.Data.Runner.Run<int>(int x)")]
    public void Frame_OfAnInstantiatedGenericMethod_ResolvesToItsDeclaration(string trace)
    {
        var f = Assert.Single(Resolve(trace));
        Assert.Equal("source", f.Origin);
        Assert.Equal(RunnerRunLine, f.Line);
    }

    // Demystifier writes a generic method's type arguments, so a demystified frame without them names the
    // non-generic overload, whatever kind of frame it is.
    [Theory]
    [InlineData("at async Task Ns.C.Put(string x)", 4)]
    [InlineData("at async Task Ns.C.Put<string>(string x)", 5)]
    public void DemystifiedAsyncFrame_NamesTheOverloadOfItsMethodArity(string trace, int expectedLine)
    {
        const string Source = """
            namespace Ns;
            public class C
            {
                public async System.Threading.Tasks.Task Put(string x) { await System.Threading.Tasks.Task.Yield(); }
                public async System.Threading.Tasks.Task Put<T>(T x) { await System.Threading.Tasks.Task.Yield(); }
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(("C.cs", Source));
        var metadata = new MetadataSymbolResolver(loaded, resolver);

        var f = Assert.Single(ResolveStackTraceLogic.Execute(resolver, metadata, trace).Frames);

        Assert.Equal(expectedLine, f.Line);
    }

    private const string GenericOverloadSource = """
        namespace Gm;
        public class R
        {
            public void Run<T>(int x) { }
            public void Run<T>(T x) { }
            public void Take(System.Collections.Generic.List<string> x) { }
        }
        public interface ITake { void Take(System.Collections.Generic.List<string> x); }
        public class Impl : ITake { void ITake.Take(System.Collections.Generic.List<string> x) { } }
        public interface IRef { void Set(ref int x); }
        public class RefImpl : IRef { void IRef.Set(ref int x) { } }
        """;

    // A frame keeps every type it writes: its method's type arguments stand in for the method's type parameters, and
    // a constructed parameter type is held to its type arguments when the frame writes them (#782).
    [Theory]
    [InlineData("at Gm.R.Run[Boolean](Int32 x)", 4)]
    [InlineData("at void Gm.R.Run<bool>(int x)", 4)]
    [InlineData("at Gm.R.Run[Boolean](Boolean x)", 5)]
    [InlineData("at void Gm.R.Run<int>(int x)", null)]
    [InlineData("at void Gm.R.Take(List<string> x)", 6)]
    [InlineData("at Gm.R.Take(List`1 x)", 6)]
    [InlineData("at Gm.R.Take(List`1[System.String] x)", 6)]
    [InlineData("at void Gm.R.Take(List<int> x)", null)]
    [InlineData("at Gm.R.Take(List`1[System.Int32] x)", null)]
    [InlineData("at void Gm.Impl.Gm.ITake.Take(List<string> x)", 9)]
    [InlineData("at Gm.Impl.Gm.ITake.Take(List`1 x)", 9)]
    [InlineData("at void Gm.Impl.Gm.ITake.Take(List<int> x)", null)]
    [InlineData("at Gm.RefImpl.Gm.IRef.Set(Int32& x)", 11)]
    [InlineData("at void Gm.RefImpl.Gm.IRef.Set(ref int x)", 11)]
    [InlineData("at Gm.RefImpl.Gm.IRef.Set(Int32 x)", null)]
    public void Frame_IsHeldToTheTypeArgumentsItWrites(string trace, int? expectedLine)
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Gm.cs", GenericOverloadSource));
        var metadata = new MetadataSymbolResolver(loaded, resolver);

        var f = Assert.Single(ResolveStackTraceLogic.Execute(resolver, metadata, trace).Frames);

        Assert.Equal(expectedLine == null ? "unresolved" : "source", f.Origin);
        Assert.Equal(expectedLine, f.Line);
    }

    // A trace repeats frames, as a recursion does: one Execute call works each out once, and each keeps its own location.
    [Fact]
    public void RepeatedFrame_IsResolvedOnce()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Gm.cs", GenericOverloadSource));
        var metadata = new MetadataSymbolResolver(loaded, resolver);
        var cache = new ResolveStackTraceLogic.ResolutionCache();
        const string Trace = """
            at Gm.RefImpl.Gm.IRef.Set(Int32& x) in /src/a.cs:line 3
            at Gm.RefImpl.Gm.IRef.Set(Int32& x) in /src/b.cs:line 4
            at Gm.RefImpl.Gm.IRef.Set(Int32& x)
            """;

        var frames = ResolveStackTraceLogic.Execute(resolver, metadata, Trace, cache).Frames;

        Assert.Single(cache.Methods);
        Assert.Contains(cache.ExplicitImplementations, e => e.Key.TypeName == "Gm.RefImpl" && e.Value.Count == 1);
        Assert.All(frames, f => Assert.Contains("IRef.Set", f.Symbol, StringComparison.Ordinal));
        Assert.Equal([3, 4, 11], frames.Select(f => f.Line ?? 0));
        Assert.Equal(["/src/a.cs", "/src/b.cs"], frames.Take(2).Select(f => f.File));
    }

    // The same holds for a method only metadata declares.
    [Theory]
    [InlineData("at Gm.R.Run[Boolean](Int32 x)", "Run<T>(int)")]
    [InlineData("at Gm.R.Run[Boolean](Boolean x)", "Run<T>(T)")]
    [InlineData("at Gm.R.Run[Int32](Int32 x)", null)]
    [InlineData("at Gm.R.Take(List`1[System.Int32] x)", null)]
    [InlineData("at Gm.R.Take(List`1[System.String] x)", "Take(List<string>)")]
    public void MetadataFrame_IsHeldToTheTypeArgumentsItWrites(string trace, string? expected)
    {
        var f = ResolveAgainstLibrary(GenericOverloadSource, trace);

        if (expected == null)
        {
            Assert.Equal("unresolved", f.Origin);
        }
        else
        {
            Assert.Equal("metadata", f.Origin);
            Assert.Contains(expected, f.Symbol, StringComparison.Ordinal);
        }
    }

    // A bare method name pasted without parentheses states no parameters, so it is not held to zero of them.
    [Fact]
    public void BareMethodNameWithoutParentheses_ResolvesToTheMethod()
    {
        var f = Assert.Single(Resolve("Demo.OrderService.Process"));
        Assert.Equal("source", f.Origin);
        Assert.Equal(5, f.Line);
    }

    // A frame name with more segments than any real one is not split point by point.
    [Fact]
    public void FrameWithAnUnreasonableNumberOfSegments_StaysUnresolved()
    {
        var name = string.Join('.', Enumerable.Range(0, 200).Select(i => $"N{i}"));
        var f = Assert.Single(Resolve($"at {name}.Run()"));
        Assert.Equal("unresolved", f.Origin);
    }

    // The outer type's construction is compared too: NBox implements Outer<string>.IInner only.
    [Theory]
    [InlineData("at Nn.NBox.Nn.Outer<System.Int32>.IInner.Get()")]
    [InlineData("at int Nn.NBox.Nn.Outer<int>.IInner.Get()")]
    public void ExplicitImplementationFrame_OfAnotherOuterConstruction_DoesNotResolveToIt(string trace)
    {
        const string Source = """
            namespace Nn;
            public class Outer<T> { public interface IInner { int Get(); } }
            public class NBox : Outer<string>.IInner
            {
                int Outer<string>.IInner.Get() => 0;
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(("Nn.cs", Source));
        var metadata = new MetadataSymbolResolver(loaded, resolver);

        var f = Assert.Single(ResolveStackTraceLogic.Execute(resolver, metadata, trace).Frames);

        Assert.Equal("unresolved", f.Origin);
        Assert.Null(f.Line);
    }

    // The type a runtime frame names by its arity ("Wrapper`1") is the one whose bases are searched.
    [Fact]
    public void MetadataFrame_OfAMemberInheritedByTheGenericNamesake_Resolves()
    {
        var f = ResolveAgainstLibrary(
            """
            namespace Lib;
            public class OtherBase { }
            public class Base { public void Plain() { } }
            public class Wrapper : OtherBase { }
            public class Wrapper<T> : Base { }
            """,
            "at Lib.Wrapper`1.Plain()");
        Assert.Equal("metadata", f.Origin);
        Assert.Contains("Base.Plain()", f.Symbol, StringComparison.Ordinal);
    }

    // Each target framework's instance of a type is searched for an inherited member: a base can differ per target.
    [Fact]
    public void GetAllInstances_OfAMultiTargetedType_HoldsEachTargetFrameworksInstance()
    {
        const string Source = """
            namespace Ns;
            public class BaseA { }
            public class BaseB { }
            #if FIRST
            public class Derived : BaseB { }
            #else
            public class Derived : BaseA { }
            #endif
            """;
        var (_, resolver) = RenameTestWorkspace.CreateMultiTargeted(
            "Multi", [("net10.0", ["FIRST"]), ("net11.0", [])], ("Multi/Derived.cs", Source));

        var instances = resolver.GetAllInstances(resolver.FindNamedTypes("Ns.Derived").Single());

        Assert.Equal(["Ns.BaseA", "Ns.BaseB"], instances.Select(i => i.BaseType!.ToDisplayString()).Order(StringComparer.Ordinal));
    }

    // The frame's arity applies to the type it names, not to a base of the same simple name.
    [Fact]
    public void FrameOfMemberInheritedFromAGenericBaseOfTheSameName_Resolves()
    {
        var f = ResolveAgainstLibrary(
            "namespace A { public class Box<T> { public void Plain() { } } } namespace B { public class Box : A.Box<int> { } }",
            "at B.Box.Plain()");
        Assert.Equal("metadata", f.Origin);
        Assert.Contains("Box<int>.Plain()", f.Symbol, StringComparison.Ordinal);
    }

    // Two assemblies each declare Lib.Child, on other bases. A member found on either base is read with the overloads of
    // the bases of both, whichever Child a lookup of the frame's type returns.
    [Theory]
    [InlineData("at Lib.Child.Do(Int32 x)", "BBase.Do(int)")]
    [InlineData("at Lib.Child.Do(String s)", "ABase.Do(string)")]
    public void MetadataFrame_OfATypeTwoAssembliesDeclare_SeesTheBasesOfBoth(string trace, string expected)
    {
        var f = ResolveAgainstLibraries(
            trace,
            ("LibA", "namespace Lib; public class ABase { public void Do(string s) { } } public class Child : ABase { }"),
            ("LibB", "namespace Lib; public class BBase { public void Do(int x) { } } public class Child : BBase { }"));
        Assert.Equal("metadata", f.Origin);
        Assert.Contains(expected, f.Symbol, StringComparison.Ordinal);
    }

    // One Lib.Child declares Do itself, the other inherits it. A frame names the type that declares its method, so the
    // declaration of a type of that name is the method, whichever Child the resolver reads first.
    [Theory]
    [InlineData("Lib.Child.Do", false)]
    [InlineData("Lib.Child.Do", true)]
    [InlineData("at Lib.Child.Do(String s)", false)]
    [InlineData("at Lib.Child.Do(String s)", true)]
    public void MetadataFrame_OfATypeTwoAssembliesDeclare_PrefersTheOwnDeclaration(string trace, bool inheritingFirst)
    {
        var declaring = ("LibA", "namespace Lib; public class Child { public void Do(string s) { } }");
        var inheriting = ("LibB", "namespace Lib; public class BBase { public void Do(int x) { } } public class Child : BBase { }");
        var f = ResolveAgainstLibraries(trace, inheritingFirst ? [inheriting, declaring] : [declaring, inheriting]);
        Assert.Contains("Child.Do(string)", f.Symbol, StringComparison.Ordinal);
    }

    // ICombined hides the M of its two bases, but only for the Lib.IChild that extends it; the other Lib.IChild still sees
    // both, so a frame naming Lib.IChild fits more than one method.
    [Fact]
    public void MetadataFrame_OfATypeTwoAssembliesDeclare_HidesPerType()
    {
        var f = ResolveAgainstLibrariesOver(
            "namespace Lib; public interface ILeft { void M(); } public interface IRight { void M(); }",
            "Lib.IChild.M",
            ("LibA", "namespace Lib; public interface IChild : ILeft, IRight { }"),
            ("LibB", "namespace Lib; public interface ICombined : ILeft, IRight { new void M(); } public interface IChild : ICombined { }"));
        Assert.Equal("unresolved", f.Origin);
        Assert.Null(f.Line);
    }

    // One project per library, so each compilation sees one Lib.Child.
    private static StackFrameInfo ResolveAgainstLibraries(string trace, params (string Name, string Source)[] libraries)
        => ResolveAgainstLibrariesOver(null, trace, libraries);

    // As ResolveAgainstLibraries, with every library and project also referencing one shared base library.
    private static StackFrameInfo ResolveAgainstLibrariesOver(
        string? sharedSource, string trace, params (string Name, string Source)[] libraries)
    {
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary);
        MetadataReference[] common = [TestReferences.CoreLib];
        if (sharedSource != null)
        {
            var shared = CSharpCompilation.Create("Shared", [CSharpSyntaxTree.ParseText(sharedSource)], common, options);
            using var sharedStream = new MemoryStream();
            Assert.True(shared.Emit(sharedStream).Success);
            common = [TestReferences.CoreLib, MetadataReference.CreateFromImage(sharedStream.ToArray())];
        }
        var solution = new AdhocWorkspace().CurrentSolution;
        var ids = new List<ProjectId>();
        foreach (var (name, source) in libraries)
        {
            var lib = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source)], common, options);
            using var stream = new MemoryStream();
            Assert.True(lib.Emit(stream).Success);
            var id = ProjectId.CreateNewId();
            ids.Add(id);
            solution = solution
                .AddProject(ProjectInfo.Create(id, VersionStamp.Create(), $"App{name}", $"App{name}", LanguageNames.CSharp, compilationOptions: options)
                    .WithMetadataReferences([.. common, MetadataReference.CreateFromImage(stream.ToArray())]))
                .AddDocument(DocumentId.CreateNewId(id), "App.cs", $"public class App{name} {{ }}", filePath: $"App{name}/App.cs");
        }
        var loaded = new LoadedSolution
        {
            Solution = solution,
            Compilations = new ConcurrentDictionary<ProjectId, Compilation>(ids.Select(id =>
                KeyValuePair.Create(id, solution.GetProject(id)!.GetCompilationAsync().GetAwaiter().GetResult()!))),
        };
        var resolver = new SymbolResolver(loaded);

        return Assert.Single(ResolveStackTraceLogic.Execute(resolver, new MetadataSymbolResolver(loaded, resolver), trace).Frames);
    }

    private static StackFrameInfo ResolveAgainstLibrary(string librarySource, string trace)
    {
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary);
        var lib = CSharpCompilation.Create("Lib", [CSharpSyntaxTree.ParseText(librarySource)], [TestReferences.CoreLib], options);
        using var stream = new MemoryStream();
        Assert.True(lib.Emit(stream).Success);

        var id = ProjectId.CreateNewId();
        var solution = new AdhocWorkspace().CurrentSolution
            .AddProject(ProjectInfo.Create(id, VersionStamp.Create(), "App", "App", LanguageNames.CSharp, compilationOptions: options)
                .WithMetadataReferences([TestReferences.CoreLib, MetadataReference.CreateFromImage(stream.ToArray())]))
            .AddDocument(DocumentId.CreateNewId(id), "App.cs", "public class App { }", filePath: "App/App.cs");
        var loaded = new LoadedSolution
        {
            Solution = solution,
            Compilations = new ConcurrentDictionary<ProjectId, Compilation>(
                [KeyValuePair.Create(id, solution.GetProject(id)!.GetCompilationAsync().GetAwaiter().GetResult()!)]),
        };
        var resolver = new SymbolResolver(loaded);

        return Assert.Single(ResolveStackTraceLogic.Execute(resolver, new MetadataSymbolResolver(loaded, resolver), trace).Frames);
    }
}
