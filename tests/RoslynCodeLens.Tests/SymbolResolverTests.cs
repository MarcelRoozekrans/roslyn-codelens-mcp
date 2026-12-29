using Microsoft.CodeAnalysis;
using RoslynCodeLens;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests;

public class SymbolResolverTests : IAsyncLifetime
{
    private LoadedSolution _loaded = null!;

    public async Task InitializeAsync()
    {
        var fixturePath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "Fixtures", "TestSolution", "TestSolution.slnx"));
        _loaded = await new SolutionLoader().LoadAsync(fixturePath).ConfigureAwait(false);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public void FindBySimpleName_ReturnsMatches()
    {
        var resolver = new SymbolResolver(_loaded);
        var results = resolver.FindNamedTypes("Greeter");

        Assert.Contains(results, s => string.Equals(s.Name, "Greeter", StringComparison.Ordinal));
    }

    [Fact]
    public void FindByFullName_ReturnsExactMatch()
    {
        var resolver = new SymbolResolver(_loaded);
        var results = resolver.FindNamedTypes("TestLib.Greeter");

        Assert.Single(results);
        Assert.Equal("TestLib.Greeter", results[0].ToDisplayString());
    }

    [Fact]
    public void FindMethods_ReturnsBySymbolName()
    {
        var resolver = new SymbolResolver(_loaded);
        var results = resolver.FindMethods("Greeter.Greet");

        Assert.NotEmpty(results);
    }

    private const string GenericRepositorySource = """
        namespace Data;

        public class Repository<T>
        {
            public T? GetById(int id) => default;
        }
        """;

    [Fact]
    public void FindSymbols_QualifiedNameWithoutTypeParameters_FindsGenericType()
    {
        var (_, resolver) = RenameTestWorkspace.Create(("Repository.cs", GenericRepositorySource));

        var results = resolver.FindSymbols("Data.Repository");

        var symbol = Assert.Single(results);
        Assert.Equal("Data.Repository<T>", symbol.ToDisplayString());
    }

    [Fact]
    public void FindNamedTypes_StrippedName_ReturnsAllArities()
    {
        var (_, resolver) = RenameTestWorkspace.Create(
            ("Repository1.cs", GenericRepositorySource),
            ("Repository2.cs", """
                namespace Data;

                public class Repository<T1, T2>
                {
                    public T1? GetById(T2 key) => default;
                }
                """));

        var results = resolver.FindNamedTypes("Data.Repository");

        Assert.Equal(2, results.Count);
        Assert.Contains(results, t => t.ToDisplayString() == "Data.Repository<T>");
        Assert.Contains(results, t => t.ToDisplayString() == "Data.Repository<T1, T2>");
    }

    [Fact]
    public void FindSymbols_MemberOfGenericType_ResolvesViaStrippedTypeName()
    {
        var (_, resolver) = RenameTestWorkspace.Create(("Repository.cs", GenericRepositorySource));

        var results = resolver.FindSymbols("Data.Repository.GetById");

        var symbol = Assert.Single(results);
        Assert.Equal("GetById", symbol.Name);
        Assert.Equal("Data.Repository<T>", symbol.ContainingType.ToDisplayString());
    }

    [Fact]
    public void FindNamedTypes_ExactGenericDisplayName_StillWorks()
    {
        var (_, resolver) = RenameTestWorkspace.Create(("Repository.cs", GenericRepositorySource));

        var results = resolver.FindNamedTypes("Data.Repository<T>");

        var type = Assert.Single(results);
        Assert.Equal("Data.Repository<T>", type.ToDisplayString());
    }

    [Fact]
    public void FindNamedTypes_StrippedName_FindsNestedTypeInGenericOuter()
    {
        var (_, resolver) = RenameTestWorkspace.Create(("Outer.cs", """
            namespace Ns;

            public class Outer<T>
            {
                public class Inner
                {
                    public int Value;
                }
            }
            """));

        var results = resolver.FindNamedTypes("Ns.Outer.Inner");

        var type = Assert.Single(results);
        Assert.Equal("Ns.Outer<T>.Inner", type.ToDisplayString());
    }

    private const string NestedSource = """
        namespace N
        {
            public class Outer
            {
                public class Inner
                {
                    public Inner(int value) { }
                    public event System.Action? Changed;
                    public void Go() { }
                    public class Deep { public void Dive() { } }
                }
                public class Box<T> { public Box(T value) { } public void Put() { } }
            }
            public class Generic<K> { public class Item<V> { public void Take() { } } }
            public class Other { public class Inner { public void Go() { } } }
            public class Map<@in, V> { public Map(V value) { } public class Entry<@out> { } }
            public class @class { public class @event { public void Go() { } } }
        }
        public class Global { public class Part<P> { } }
        """;

    // Two types are called Inner, so a request that lost its outer type would find both (#821).
    [Theory]
    [InlineData("Outer.Inner", "N.Outer.Inner")]
    [InlineData("Outer.Inner.Deep", "N.Outer.Inner.Deep")]
    [InlineData("Inner.Deep", "N.Outer.Inner.Deep")]
    [InlineData("Outer.Box", "N.Outer.Box<T>")]
    [InlineData("Outer.Box<T>", "N.Outer.Box<T>")]
    [InlineData("Box<T>", "N.Outer.Box<T>")]
    [InlineData("Generic<K>", "N.Generic<K>")]
    [InlineData("Map<in,V>", "N.Map<@in, V>")]
    [InlineData("Generic<K>.Item<V>", "N.Generic<K>.Item<V>")]
    [InlineData("Generic.Item", "N.Generic<K>.Item<V>")]
    [InlineData("Generic<K>.Item", "N.Generic<K>.Item<V>")]
    [InlineData("Generic.Item<V>", "N.Generic<K>.Item<V>")]
    [InlineData("N.Generic<K>.Item", "N.Generic<K>.Item<V>")]
    [InlineData("Map<@in, V>.Entry<@out>", "N.Map<@in, V>.Entry<@out>")]
    [InlineData("Map<in,V>.Entry<out>", "N.Map<@in, V>.Entry<@out>")]
    [InlineData("@class.@event", "N.@class.@event")]
    [InlineData("class.event", "N.@class.@event")]
    [InlineData("@class.event", "N.@class.@event")]
    [InlineData("@event", "N.@class.@event")]
    [InlineData("Global.Part", "Global.Part<P>")]
    [InlineData("Other.Inner", "N.Other.Inner")]
    public void FindNamedTypes_NestedTypeWithoutTheNamespace_IsFound(string name, string expected)
    {
        var (_, resolver) = RenameTestWorkspace.Create(("Outer.cs", NestedSource));

        Assert.Equal(expected, Assert.Single(resolver.FindNamedTypes(name)).ToDisplayString());
    }

    [Theory]
    [InlineData("Outer.Deep")]
    [InlineData("Other.Box")]
    [InlineData("Missing.Inner")]
    [InlineData("Outer.Missing")]
    [InlineData("Outer.Box<int>")]
    [InlineData("Box<int>")]
    [InlineData("Other<T>")]
    [InlineData(".Outer")]
    [InlineData("Outer.Box<T, U>")]
    [InlineData("Outer.Box<>")]
    [InlineData("Outer.Box>")]
    [InlineData("Map<V, @in>.Entry")]
    [InlineData("uter.Inner")]
    [InlineData("XOuter.Inner")]
    [InlineData("@@class.@event")]
    [InlineData("N.Global.Part")]
    [InlineData("M.Outer.Inner")]
    [InlineData("N.N.Generic<K>.Item")]
    [InlineData(".Generic<K>.Item")]
    [InlineData("Outer.")]
    [InlineData(".Inner")]
    [InlineData(".Inner.Deep")]
    public void FindNamedTypes_TypeThatIsNotNestedInTheNamedOne_IsNotFound(string name)
    {
        var (_, resolver) = RenameTestWorkspace.Create(("Outer.cs", NestedSource));

        Assert.Empty(resolver.FindNamedTypes(name));
    }

    // The index and a request each write a name in one way, so every way to write it finds the same symbol.
    [Theory]
    [InlineData("N.@event.Outer.Inner")]
    [InlineData("N.event.Outer.Inner")]
    [InlineData("N.event.@Outer.Inner")]
    [InlineData("N.@event.Outer.Inner.@do")]
    [InlineData("N.event.Outer.Inner.do")]
    [InlineData("Outer.Inner.@do")]
    [InlineData("Outer.Inner.@do(int)")]
    [InlineData("N.event.Pair<K,@in>")]
    [InlineData("N.event.Pair<K, in>")]
    [InlineData("N.@event.Pair< K , @in >")]
    [InlineData("N.event.Pair<K,in>.Put")]
    [InlineData("N.event.Pair.Put")]
    [InlineData("@event.@event")]
    public void FindSymbols_EscapedNameOrOtherSpacing_IsFound(string name)
    {
        var (_, resolver) = RenameTestWorkspace.Create(("Names.cs", """
            namespace N.@event
            {
                public class Outer { public class Inner { public void @do(int value) { } } }
                public class Pair<K, @in> { public void Put() { } }
                public class @event { public int Size; public @event() { } public class Part { } }
            }
            """));

        if (string.Equals(name, "@event.@event", StringComparison.Ordinal))
            Assert.Single(resolver.FindConstructors(SignatureQuery.Parse(name)));
        else
            Assert.Single(resolver.FindSymbols(name));
    }

    [Theory]
    [InlineData("N.@@event.Outer")]
    [InlineData("N.event@.Outer")]
    [InlineData("N.event.Pa ir")]
    [InlineData("N.event.Pair<K in>")]
    public void FindSymbols_NameThatIsNoIdentifier_IsNotFound(string name)
    {
        var (_, resolver) = RenameTestWorkspace.Create(
            ("Names.cs", "namespace N.@event { public class Outer { } public class Pair<K, @in> { } }"));

        Assert.Empty(resolver.FindSymbols(name));
    }

    [Theory]
    [InlineData("Outer.Inner.Go", "N.Outer.Inner.Go()")]
    [InlineData("Outer.Inner.Go()", "N.Outer.Inner.Go()")]
    [InlineData("Outer.Inner.Deep.Dive", "N.Outer.Inner.Deep.Dive()")]
    [InlineData("Outer.Box.Put", "N.Outer.Box<T>.Put()")]
    [InlineData("Outer.Box<T>.Put", "N.Outer.Box<T>.Put()")]
    [InlineData("Generic<K>.Item<V>.Take", "N.Generic<K>.Item<V>.Take()")]
    [InlineData("Box<T>.Put", "N.Outer.Box<T>.Put()")]
    public void FindMembers_OfANestedTypeWithoutTheNamespace_AreFound(string name, string expected)
    {
        var (_, resolver) = RenameTestWorkspace.Create(("Outer.cs", NestedSource));

        Assert.Equal(expected, Assert.Single(resolver.FindMembers(name)).ToDisplayString());
        Assert.Equal(expected, Assert.Single(resolver.FindMethods(name)).ToDisplayString());
        Assert.Equal(expected, Assert.Single(resolver.FindSymbols(name)).ToDisplayString());
    }

    [Theory]
    [InlineData("Outer.Inner", "N.Outer.Inner")]
    [InlineData("Outer.Box", "N.Outer.Box<T>")]
    [InlineData("Outer.Box<T>", "N.Outer.Box<T>")]
    public void FindSymbols_NestedTypeWithoutTheNamespace_IsFound(string name, string expected)
    {
        var (_, resolver) = RenameTestWorkspace.Create(("Outer.cs", NestedSource));

        Assert.Equal(expected, Assert.Single(resolver.FindSymbols(name)).ToDisplayString());
    }

    // A lookup that takes the name apart one segment at a time by calling itself would exhaust the stack here.
    [Fact]
    public void FindNamedTypes_NameWithVeryManySegments_IsNotFound()
    {
        var (_, resolver) = RenameTestWorkspace.Create(("Outer.cs", NestedSource));
        var name = string.Concat(Enumerable.Repeat("Outer.", 200_000)) + "Inner";

        Assert.Empty(resolver.FindNamedTypes(name));
        Assert.Empty(resolver.FindMembers(name + ".Go"));
    }

    [Theory]
    [InlineData("Outer.Inner.Changed")]
    [InlineData("@Outer.Inner.@Changed")]
    public void FindEvents_OfANestedTypeWithoutTheNamespace_AreFound(string name)
    {
        var (_, resolver) = RenameTestWorkspace.Create(("Outer.cs", NestedSource));

        Assert.Equal("N.Outer.Inner.Changed", Assert.Single(resolver.FindEvents(name)).ToDisplayString());
    }

    [Theory]
    [InlineData("Outer.Inner.Inner", "N.Outer.Inner.Inner(int)")]
    [InlineData("Outer.Inner..ctor", "N.Outer.Inner.Inner(int)")]
    [InlineData("Outer.Inner.Inner(int)", "N.Outer.Inner.Inner(int)")]
    [InlineData("Outer.Box.Box", "N.Outer.Box<T>.Box(T)")]
    [InlineData("Outer.Box<T>.Box", "N.Outer.Box<T>.Box(T)")]
    [InlineData("Outer.Box<T>.Box<T>", "N.Outer.Box<T>.Box(T)")]
    [InlineData("Box<T>.Box<T>", "N.Outer.Box<T>.Box(T)")]
    [InlineData("Box<int>.Box", "N.Outer.Box<T>.Box(T)")]
    [InlineData("Map<@in, V>.Map", "N.Map<@in, V>.Map(V)")]
    [InlineData("Map<in,V>.@Map(V)", "N.Map<@in, V>.Map(V)")]
    public void FindConstructors_OfANestedTypeWithoutTheNamespace_AreFound(string name, string expected)
    {
        var (_, resolver) = RenameTestWorkspace.Create(("Outer.cs", NestedSource));

        var constructor = Assert.Single(resolver.FindConstructors(SignatureQuery.Parse(name)));
        Assert.Equal(expected, constructor.ToDisplayString());
    }

    [Theory]
    [InlineData("Outer.Box<T, U>.Box")]
    [InlineData("Outer.Box<int>.Box")]
    [InlineData("Outer.Box<T>.ox<T>")]
    [InlineData("Outer.Box<T>.Inner<T>")]
    [InlineData("Box<T, U>.Box")]
    public void FindConstructors_OtherTypeParametersOrAnotherName_AreNotFound(string name)
    {
        var (_, resolver) = RenameTestWorkspace.Create(("Outer.cs", NestedSource));

        Assert.Empty(resolver.FindConstructors(SignatureQuery.Parse(name)));
    }

    [Fact]
    public void FindNamedTypes_FullNameOfATypeAndOfANestedOne_GivesTheFullName()
    {
        var (_, resolver) = RenameTestWorkspace.Create(
            ("Outer.cs", NestedSource), ("Inner.cs", "namespace Outer { public class Inner { } }"));

        Assert.Equal("Outer", Assert.Single(resolver.FindNamedTypes("Outer.Inner")).ContainingNamespace.Name);
    }

    [Fact]
    public void FindMembers_TwoOuterTypesOfTheSameName_GivesTheMembersOfBoth()
    {
        var (_, resolver) = RenameTestWorkspace.Create(("Outer.cs", """
            namespace A { public class Outer { public class Inner { public void Go() { } } } }
            namespace B { public class Outer { public class Inner { public void Go() { } } } }
            """));

        Assert.Equal(
            ["A.Outer.Inner.Go()", "B.Outer.Inner.Go()"],
            resolver.FindMembers("Outer.Inner.Go").Select(m => m.ToDisplayString()).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("", "Worker.Status")]
    [InlineData("<T>", "Worker.Status")]
    [InlineData("<T>", "Worker<T>.Status")]
    public void FindSymbols_NestedTypeAndAMemberOfTheSameName_GivesBoth(string typeParameters, string name)
    {
        var (_, resolver) = RenameTestWorkspace.Create(("Status.cs", $$"""
            namespace A { public class Worker{{typeParameters}} { public enum Status { None } } }
            namespace B { public class Worker{{typeParameters}} { public int Status { get; } } }
            """));

        Assert.Equal(
            [$"A.Worker{typeParameters}.Status", $"B.Worker{typeParameters}.Status"],
            resolver.FindSymbols(name).Select(s => s.ToDisplayString()).Order(StringComparer.Ordinal));
    }

    // Only a tool that can write the constructor holds the type parameters to the declaration.
    [Fact]
    public void FindConstructorTypes_SimpleGenericName_IsReadByArityUnlessAsDeclared()
    {
        var (_, resolver) = RenameTestWorkspace.Create(("Box.cs", """
            namespace A { public class Box<T> { } }
            namespace B { public class Box<U> { } }
            """));

        Assert.Equal(2, resolver.FindConstructorTypes("Box<T>").Count);
        Assert.Equal("A.Box<T>", Assert.Single(resolver.FindConstructorTypes("Box<T>", asDeclared: true)).ToDisplayString());
    }

    [Fact]
    public void FindMembers_NestedTypeOfAMultiTargetedProject_MergesTheFrameworks()
    {
        var (_, resolver) = RenameTestWorkspace.CreateMultiTargeted(
            "Lib", [("net8.0", []), ("net10.0", ["MODERN"])],
            ("Lib/Outer.cs", """
                namespace N;
                public class Outer
                {
                    public class Inner
                    {
                #if MODERN
                        public void Modern() { }
                #endif
                    }
                #if MODERN
                    public class Late { public void Go() { } }
                #endif
                }
                """));

        Assert.Single(resolver.FindMembers("Outer.Inner.Modern"));
        Assert.Single(resolver.FindMembers("Outer.Late.Go"));
    }

    [Fact]
    public void FindNamedTypes_NonGenericDottedLookup_Unchanged()
    {
        var (_, resolver) = RenameTestWorkspace.Create(("Plain.cs", """
            namespace Data;

            public class PlainRepository
            {
                public int GetById(int id) => id;
            }
            """));

        var results = resolver.FindNamedTypes("Data.PlainRepository");

        var type = Assert.Single(results);
        Assert.Equal("Data.PlainRepository", type.ToDisplayString());
    }

    [Fact]
    public void IsGenerated_ReturnsFalse_ForRegularFiles()
    {
        var resolver = new SymbolResolver(_loaded);
        var types = resolver.FindNamedTypes("Greeter");
        Assert.NotEmpty(types);
        var (file, _) = resolver.GetFileAndLine(types[0]);
        Assert.NotEmpty(file);
        Assert.False(resolver.IsGenerated(file));
    }

    [Fact]
    public void IsGenerated_ReturnsTrue_ForObjPaths()
    {
        var resolver = new SymbolResolver(_loaded);
        Assert.True(resolver.IsGenerated(@"C:\project\obj\Debug\net10.0\Generated.cs"));
        Assert.True(resolver.IsGenerated(@"C:\project\obj\Release\net10.0\SomeGen.g.cs"));
    }

    [Fact]
    public void IsGenerated_ReturnsTrue_ForNullOrEmptyPaths()
    {
        var resolver = new SymbolResolver(_loaded);
        Assert.True(resolver.IsGenerated(""));
        Assert.True(resolver.IsGenerated(null!));
    }

    // Alpha targets net8.0, net9.0 and net10.0: Widget, Run and Outer<T>.Inner exist in all of them, Modern only in net10.0,
    // Legacy only in net8.0,
    // Gadget only in net8.0. Its compilations are in stable order by name: net10.0, net8.0, net9.0.
    private const string MultiTargetedSource = """
        namespace A
        {
            public class Widget
            {
                public void Run() { }
        #if NET10_0
                public void Modern() { }
        #endif
        #if NET8_0
                public void Legacy() { }
        #endif
            }

            public class Outer<T>
            {
                public class Inner { }
            }
        #if NET8_0
            public class Gadget { }
        #endif
        }
        """;

    [Fact]
    public void GetCompilationAssemblies_TypeOfEachTargetFramework_ReturnsEachAssemblyOwnFirst()
    {
        var loaded = CreateMultiTargeted(out var resolver);
        var widget = CompilationOf(loaded, "Alpha(net8.0)").GetTypeByMetadataName("A.Widget")!;

        var assemblies = resolver.GetCompilationAssemblies(widget);

        Assert.Equal(["Alpha(net8.0)", "Alpha(net10.0)", "Alpha(net9.0)"], ProjectsOf(loaded, assemblies));
    }

    [Fact]
    public void GetCompilationAssemblies_NestedTypeOfGenericType_ReturnsEachAssembly()
    {
        // Outer<T>.Inner has the metadata name A.Outer`1+Inner, which a display string would not give.
        var loaded = CreateMultiTargeted(out var resolver);
        var inner = CompilationOf(loaded, "Alpha(net8.0)").GetTypeByMetadataName("A.Outer`1+Inner")!;

        var assemblies = resolver.GetCompilationAssemblies(inner);

        Assert.Equal(["Alpha(net8.0)", "Alpha(net10.0)", "Alpha(net9.0)"], ProjectsOf(loaded, assemblies));
    }

    [Fact]
    public void GetCompilationAssemblies_TypeOfOneTargetFramework_ReturnsItsAssembly()
    {
        var loaded = CreateMultiTargeted(out var resolver);
        var gadget = CompilationOf(loaded, "Alpha(net8.0)").GetTypeByMetadataName("A.Gadget")!;

        var assemblies = resolver.GetCompilationAssemblies(gadget);

        Assert.Equal(["Alpha(net8.0)"], ProjectsOf(loaded, assemblies));
    }

    [Fact]
    public void GetCompilationAssemblies_MemberOfEachTargetFramework_ReturnsEachAssemblyOwnFirst()
    {
        // Starting from the middle compilation shows the own assembly first, then the others in stable order.
        var loaded = CreateMultiTargeted(out var resolver);
        var run = CompilationOf(loaded, "Alpha(net9.0)").GetTypeByMetadataName("A.Widget")!.GetMembers("Run").Single();

        var assemblies = resolver.GetCompilationAssemblies(run);

        Assert.Equal(["Alpha(net9.0)", "Alpha(net10.0)", "Alpha(net8.0)"], ProjectsOf(loaded, assemblies));
    }

    [Fact]
    public void GetCompilationAssemblies_MemberOfOneTargetFramework_ReturnsItsAssembly()
    {
        // Widget exists in both target frameworks, but only net10.0's declares Modern.
        var loaded = CreateMultiTargeted(out var resolver);
        var modern = CompilationOf(loaded, "Alpha(net10.0)").GetTypeByMetadataName("A.Widget")!.GetMembers("Modern").Single();

        var assemblies = resolver.GetCompilationAssemblies(modern);

        Assert.Equal(["Alpha(net10.0)"], ProjectsOf(loaded, assemblies));
    }

    [Fact]
    public void GetCompilationAssemblies_TypeOfAReferencedAssembly_ReturnsItsAssembly()
    {
        var loaded = CreateMultiTargeted(out var resolver);
        var obj = CompilationOf(loaded, "Alpha(net8.0)").GetSpecialType(SpecialType.System_Object);

        var assemblies = resolver.GetCompilationAssemblies(obj);

        Assert.Same(obj.ContainingAssembly, Assert.Single(assemblies));
    }

    [Fact]
    public void GetCompilationAssemblies_SymbolOutsideATypeOfAnAssembly_ReturnsItsAssembly()
    {
        var loaded = CreateMultiTargeted(out var resolver);
        var ns = CompilationOf(loaded, "Alpha(net8.0)").Assembly.GlobalNamespace.GetNamespaceMembers().Single(n => n.Name == "A");

        var assemblies = resolver.GetCompilationAssemblies(ns);

        Assert.Equal(["Alpha(net8.0)"], ProjectsOf(loaded, assemblies));
    }

    [Fact]
    public void GetCompilationAssemblies_SymbolWithoutAnAssembly_ReturnsNone()
    {
        // A compilation's global namespace merges those of all its assemblies and belongs to none of them.
        var loaded = CreateMultiTargeted(out var resolver);
        var globalNamespace = CompilationOf(loaded, "Alpha(net8.0)").GlobalNamespace;

        var assemblies = resolver.GetCompilationAssemblies(globalNamespace);

        Assert.Empty(assemblies);
    }

    [Fact]
    public void FindSymbols_MemberOfALaterTargetFramework_IsFound()
    {
        // Widget is indexed from net10.0, the first compilation in stable order; Legacy exists only in net8.0.
        CreateMultiTargeted(out var resolver);

        var legacy = Assert.Single(resolver.FindSymbols("A.Widget.Legacy"));

        Assert.Equal("Alpha(net8.0)", resolver.GetDeclaringProjectName(legacy));
    }

    [Fact]
    public void MembersBySimpleName_MemberOfALaterTargetFramework_IsIndexedOnce()
    {
        // Run exists in every target framework and stays one entry; Legacy exists only in net8.0 and is added.
        CreateMultiTargeted(out var resolver);

        var run = Assert.Single(WidgetMembers("Run"));
        var legacy = Assert.Single(WidgetMembers("Legacy"));

        Assert.Equal("Alpha(net10.0)", resolver.GetDeclaringProjectName(run));
        Assert.Equal("Alpha(net8.0)", resolver.GetDeclaringProjectName(legacy));

        IEnumerable<ISymbol> WidgetMembers(string name)
            => resolver.MembersBySimpleName[name].Where(m => string.Equals(m.ContainingType.ToDisplayString(), "A.Widget", StringComparison.Ordinal));
    }

    [Fact]
    public void GetProjectName_LinkedFile_NamesTheProjectOfEachCompilation()
    {
        // Shared/Helper.cs is linked into both projects. Its path cannot tell them apart, so a path lookup gave both
        // symbols the project indexed last.
        var (loaded, resolver) = RenameTestWorkspace.Create(
            ("Alpha", [("Shared/Helper.cs", "namespace Linked; public class Helper { public void Run() { } }")]),
            ("Beta", [("Shared/Helper.cs", "namespace Linked; public class Helper { public void Run() { } }")]));

        var alpha = CompilationOf(loaded, "Alpha").GetTypeByMetadataName("Linked.Helper")!;
        var beta = CompilationOf(loaded, "Beta").GetTypeByMetadataName("Linked.Helper")!;

        Assert.Equal("Alpha", resolver.GetProjectName(alpha));
        Assert.Equal("Alpha", resolver.GetProjectName(alpha.GetMembers("Run").Single()));
        Assert.Equal("Beta", resolver.GetProjectName(beta));
        Assert.Equal("Beta", resolver.GetProjectName(beta.GetMembers("Run").Single()));
    }

    [Fact]
    public void Constructor_ProjectsWithTheSameReferences_ReadsAReferencedAssemblyOnce()
    {
        // Ten projects that share their references see the same symbols of a referenced assembly, so indexing it again for
        // each project only repeats work (#786). Allocations show that work without depending on the machine's speed.
        var one = CreateProjectsWithSharedReferences(1);
        var ten = CreateProjectsWithSharedReferences(10);

        var forOne = AllocatedBy(() => new SymbolResolver(one));
        var forTen = AllocatedBy(() => new SymbolResolver(ten));

        Assert.True(forTen < forOne * 1.5, $"One project allocated {forOne:N0} bytes, ten projects {forTen:N0}.");
    }

    [Fact]
    public void Constructor_LeavesTheMemberAndAttributeIndexesToTheirFirstUse()
    {
        // Most tools read neither index, and every edit builds a new resolver (#786).
        var loaded = CreateProjectsWithSharedReferences(1);
        SymbolResolver resolver = null!;

        var forConstructor = AllocatedBy(() => resolver = new SymbolResolver(loaded));
        var forFirstUse = AllocatedBy(() => resolver.MembersBySimpleName);
        var forLaterUse = AllocatedBy(() => (resolver.MembersBySimpleName, resolver.AttributeIndex));

        Assert.True(forFirstUse > forConstructor / 10, $"The constructor allocated {forConstructor:N0} bytes, the first use {forFirstUse:N0}.");
        Assert.True(forLaterUse < forFirstUse / 100, $"The first use allocated {forFirstUse:N0} bytes, a later one {forLaterUse:N0}.");
    }

    // The factory builds a resolver itself, so the symbols that Roslyn creates on demand exist before a test measures.
    private static LoadedSolution CreateProjectsWithSharedReferences(int count)
    {
        var (loaded, resolver) = RenameTestWorkspace.CreateCompilations(
            [.. Enumerable.Range(0, count).Select(i => (
                $"Project{i}", $"Project{i}", Array.Empty<string>(),
                new[] { ($"Project{i}/Type{i}.cs", $"public class Type{i} {{ public void Run() {{ }} }}") }))]);
        _ = resolver.MembersBySimpleName;
        return loaded;
    }

    private static long AllocatedBy(Func<object> action)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = action();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        GC.KeepAlive(result);
        return allocated;
    }

    private static LoadedSolution CreateMultiTargeted(out SymbolResolver resolver)
    {
        (var loaded, resolver) = RenameTestWorkspace.CreateMultiTargeted(
            "Alpha", [("net8.0", ["NET8_0"]), ("net9.0", ["NET9_0"]), ("net10.0", ["NET10_0"])], ("Alpha/Types.cs", MultiTargetedSource));
        return loaded;
    }

    private static Compilation CompilationOf(LoadedSolution loaded, string projectName)
        => loaded.Compilations[loaded.Solution.Projects.Single(p => p.Name == projectName).Id];

    private static List<string> ProjectsOf(LoadedSolution loaded, IEnumerable<IAssemblySymbol> assemblies)
        => assemblies
            .Select(a => loaded.Solution.Projects.Single(p => SymbolEqualityComparer.Default.Equals(loaded.Compilations[p.Id].Assembly, a)).Name)
            .ToList();
}
