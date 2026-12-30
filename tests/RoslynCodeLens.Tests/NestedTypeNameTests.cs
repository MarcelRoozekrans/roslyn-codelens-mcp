using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tests.Fixtures;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests;

/// <summary>
/// The tools take a member of a nested type by its containing types, <c>Outer.Inner.Go</c>, and not only by its simple or
/// its full name (#821).
/// </summary>
public class NestedTypeNameTests
{
    private readonly LoadedSolution _loaded;
    private readonly SymbolResolver _resolver;
    private readonly MetadataSymbolResolver _metadata;

    public NestedTypeNameTests()
    {
        (_loaded, _resolver) = RenameTestWorkspace.Create(("Outer.cs", """
            namespace N
            {
                public class Outer
                {
                    public class Inner
                    {
                        public Inner(int value) { }
                        public event System.Action? Changed;
                        public virtual void Go() { }
                    }
                    public class Box<T> { public Box(T value) { } }
                    public interface IPart { }
                }
                public class Pair<K> { public class Item<V> { public Item(K key) { } } }
                public class Kw<@class, V> { public Kw(V value) { } }
                public class Derived : Outer.Inner
                {
                    public Derived() : base(1) { }
                    public override void Go() { }
                }
                public class User
                {
                    public void Use()
                    {
                        var inner = new Outer.Inner(1);
                        inner.Changed += Use;
                        inner.Go();
                    }
                    public System.Environment.SpecialFolder Folder() => System.Environment.SpecialFolder.Desktop;
                }
            }
            """));
        _metadata = new MetadataSymbolResolver(_loaded, _resolver);
    }

    [Theory]
    [InlineData("Outer.Inner")]
    [InlineData("Outer.Inner.Go")]
    [InlineData("Outer.Inner.Inner")]
    [InlineData("Outer.Inner.Changed")]
    [InlineData("Environment.SpecialFolder.Desktop")]
    public void FindReferences_GivesThoseOfTheFullName(string name)
    {
        var byFullName = FindReferencesLogic.Execute(_loaded, _resolver, _metadata, FullName(name));
        var result = FindReferencesLogic.Execute(_loaded, _resolver, _metadata, name);

        Assert.True(result.Found);
        Assert.NotEmpty(result.References);
        Assert.Equal(byFullName.References, result.References);
    }

    [Theory]
    [InlineData("Outer.Inner.Go")]
    [InlineData("Outer.Inner.Inner")]
    [InlineData("Outer.Inner.Inner(int)")]
    public void FindCallers_GivesThoseOfTheFullName(string name)
    {
        var byFullName = FindCallersLogic.Execute(_loaded, _resolver, _metadata, FullName(name));
        var result = FindCallersLogic.Execute(_loaded, _resolver, _metadata, name);

        Assert.True(result.Found);
        Assert.NotEmpty(result.Callers);
        Assert.Equal(byFullName.Callers, result.Callers);
    }

    [Theory]
    [InlineData("Outer.Inner")]
    [InlineData("Outer.Inner.Go")]
    public void FindImplementations_GivesThoseOfTheFullName(string name)
    {
        var result = FindImplementationsLogic.Execute(_loaded, _resolver, _metadata, name);

        Assert.StartsWith("N.Derived", Assert.Single(result.Implementations).FullName, StringComparison.Ordinal);
    }

    [Fact]
    public void FindEventSubscribers_FindsTheSubscription()
        => Assert.Single(FindEventSubscribersLogic.Execute(_loaded, _resolver, _metadata, "Outer.Inner.Changed"));

    [Theory]
    [InlineData("Outer.Inner.Go", "N.Outer.Inner")]
    [InlineData("Outer.Inner.Inner", "N.Outer.Inner")]
    [InlineData("Outer.Inner..ctor", "N.Outer.Inner")]
    [InlineData("Outer.Box.Box", "N.Outer.Box<T>")]
    [InlineData("Outer.Box<T>.Box", "N.Outer.Box<T>")]
    [InlineData("N.Outer.Box<T>.Box", "N.Outer.Box<T>")]
    [InlineData("Box<T>.Box", "N.Outer.Box<T>")]
    [InlineData("Kw<@class, V>.Kw", "N.Kw<@class, V>")]
    [InlineData("Kw<class,V>.Kw", "N.Kw<@class, V>")]
    [InlineData("N.Kw<@class,V>.Kw", "N.Kw<@class, V>")]
    [InlineData("Kw<@class,V>.Kw<class, V>", "N.Kw<@class, V>")]
    [InlineData("N.Kw<class, V>.Kw<@class,V>", "N.Kw<@class, V>")]
    public void GetOverloads_FindsTheType(string name, string type)
    {
        var result = GetOverloadsLogic.Execute(_resolver, _metadata, name);

        Assert.Equal(type, result.ContainingType);
        Assert.Single(result.Overloads);
    }

    [Theory]
    [InlineData("Outer.Inner.Go", "Go()")]
    [InlineData("Outer.Inner.Inner", "Inner(int value)")]
    [InlineData("Outer.Inner..ctor", "Inner(int value)")]
    [InlineData("Outer.Box.Box", "Box(T value)")]
    [InlineData("Outer.Box<T>.Box", "Box(T value)")]
    [InlineData("N.Outer.Box<T>.Box", "Box(T value)")]
    [InlineData("Box<T>.Box", "Box(T value)")]
    [InlineData("N.Outer.Box<T>.Box<T>", "Box(T value)")]
    [InlineData("N.Pair<K>.Item.Item", "Item(K key)")]
    public void GetMethodSource_FindsTheMember(string name, string declaration)
    {
        var item = Assert.Single(GetMethodSourceLogic.Execute(_resolver, _metadata, [name]));

        Assert.Equal("ok", item.Status);
        Assert.Contains(declaration, item.Source, StringComparison.Ordinal);
    }

    // change_signature writes the constructor it finds, so these tools take the type parameters only as declared.
    [Theory]
    [InlineData("Box<int>.Box")]
    [InlineData("Box<U>.Box")]
    [InlineData("Kw<@class>.Kw")]
    [InlineData("Kw<V, @class>.Kw")]
    [InlineData("Kw<@@class, V>.Kw")]
    [InlineData("Kw<cl ass, V>.Kw")]
    [InlineData("Outer.Box<int>.Box")]
    [InlineData("N.Outer.Box<int>.Box")]
    [InlineData("Box<int>..ctor")]
    [InlineData("Box<int>.Box<int>")]
    [InlineData("Box<T>.Box<U>")]
    public void ConstructorOfOtherTypeArguments_IsNotFound(string name)
    {
        Assert.Empty(GetOverloadsLogic.Execute(_resolver, _metadata, name).Overloads);
        Assert.Equal("notFound", Assert.Single(GetMethodSourceLogic.Execute(_resolver, _metadata, [name])).Status);
        var error = Assert.Throws<McpToolException>(() => ChangeSignatureLogic.ResolveMethod(_resolver, name));
        Assert.Equal(ToolErrorCode.SymbolNotFound, error.Code);
    }

    [Fact]
    public void GetOverloads_ConstructorOfAnInterface_HasNone()
        => Assert.Empty(GetOverloadsLogic.Execute(_resolver, _metadata, "Outer.IPart.IPart").Overloads);

    // Each candidate has to work as the next request.
    [Fact]
    public void GetMethodSource_AmbiguousGenericConstructor_NamesCandidatesThatResolve()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Box.cs", """
            namespace A { public class Box<T> { public Box(T a) { } } }
            namespace B { public class Box<T> { public Box(T b) { } } }
            """));
        var metadata = new MetadataSymbolResolver(loaded, resolver);

        var item = Assert.Single(GetMethodSourceLogic.Execute(resolver, metadata, ["Box.Box"]));

        Assert.Equal("ambiguous", item.Status);
        Assert.Equal(["A.Box<T>.Box<T>", "B.Box<T>.Box<T>"], item.Candidates!.Order(StringComparer.Ordinal));
        Assert.All(GetMethodSourceLogic.Execute(resolver, metadata, item.Candidates!), i => Assert.Equal("ok", i.Status));
    }

    // Each framework declares members the other one lacks, so neither build of the type has them all.
    private static (SymbolResolver Resolver, MetadataSymbolResolver Metadata) CreateMultiTargeted()
    {
        var (loaded, resolver) = RenameTestWorkspace.CreateMultiTargeted(
            "Lib", [("net8.0", []), ("net10.0", ["MODERN"])],
            ("Lib/Outer.cs", """
                namespace N;
                public interface IOld { void Old(); }
                public interface INew { void New(); }
                public class Outer
                {
                #if MODERN
                    public class Inner : INew
                    {
                        static Inner() { }
                        public Inner(int modern) { }
                        public void Go(int modern) { }
                        void INew.New() { }
                    }
                #else
                    public class Inner : IOld
                    {
                        public Inner() { }
                        public void Go() { }
                        void IOld.Old() { }
                    }
                #endif
                }
                """));
        return (resolver, new MetadataSymbolResolver(loaded, resolver));
    }

    [Theory]
    [InlineData("Outer.Inner.Inner")]
    [InlineData("N.Outer.Inner..ctor")]
    [InlineData("Outer.Inner.Go")]
    public void GetOverloads_OfAMultiTargetedType_MergesTheFrameworks(string name)
    {
        var (resolver, metadata) = CreateMultiTargeted();

        Assert.Equal([0, 1], GetOverloadsLogic.Execute(resolver, metadata, name).Overloads.Select(o => o.Parameters.Count));
    }

    // One framework has the implicit constructors, the other declares them: the declarations are the source.
    [Theory]
    [InlineData("net8.0", "net10.0")]
    [InlineData("net10.0", "net8.0")]
    public void GetMethodSource_ConstructorImplicitInOneFramework_GivesTheDeclaredOne(string withImplicit, string withDeclared)
    {
        var (loaded, resolver) = RenameTestWorkspace.CreateMultiTargeted(
            "Lib", [(withImplicit, []), (withDeclared, ["DECLARED"])],
            ("Lib/Outer.cs", """
                namespace N;
                public class Outer
                {
                    public class Inner
                    {
                        public static int Count = 1;

                #if DECLARED
                        public int Size;

                        static Inner() { }
                        public Inner() { }
                        public Inner(int size) { }
                #endif
                    }
                }
                """));

        var items = GetMethodSourceLogic.Execute(resolver, new MetadataSymbolResolver(loaded, resolver), ["Outer.Inner.Inner"]);

        Assert.All(items, i => Assert.Equal("ok", i.Status));
        Assert.Equal(
            ["public Inner() { }", "public Inner(int size) { }", "static Inner() { }"],
            items.Select(i => i.Source!.Trim()).Order(StringComparer.Ordinal));
    }

    // As for a constructor: the compiler gives a record a ToString where it declares none.
    [Theory]
    [InlineData("net8.0", "net10.0")]
    [InlineData("net10.0", "net8.0")]
    public void MemberImplicitInOneFramework_IsTheDeclaredOne(string withImplicit, string withDeclared)
    {
        var (loaded, resolver) = RenameTestWorkspace.CreateMultiTargeted(
            "Lib", [(withImplicit, []), (withDeclared, ["DECLARED"])],
            ("Lib/Outer.cs", """
                namespace N;
                public class Outer
                {
                    public record Inner
                    {
                #if DECLARED
                        /// <summary>Declared.</summary>
                        public override string ToString() => "";
                #endif
                    }
                }
                """));
        var metadata = new MetadataSymbolResolver(loaded, resolver);

        var item = Assert.Single(GetMethodSourceLogic.Execute(resolver, metadata, ["Outer.Inner.ToString"]));
        var overload = Assert.Single(GetOverloadsLogic.Execute(resolver, metadata, "Outer.Inner.ToString").Overloads);

        Assert.Equal("ok", item.Status);
        Assert.Equal("Declared.", overload.XmlDocSummary);
    }

    // The framework that stands for the type has no Run, and each of the others has one of its own.
    [Fact]
    public void GetOverloads_MethodOfTheOtherFrameworksOnly_GivesThoseOfAll()
    {
        var (loaded, resolver) = RenameTestWorkspace.CreateMultiTargeted(
            "Lib", [("net8.0", ["OLD"]), ("net9.0", ["MIDDLE"]), ("net10.0", [])],
            ("Lib/Outer.cs", """
                namespace N;
                public class Outer
                {
                    public class Inner
                    {
                #if OLD
                        public void Run(int old) { }
                #elif MIDDLE
                        public void Run(string middle) { }
                #endif
                    }
                }
                """));

        var result = GetOverloadsLogic.Execute(resolver, new MetadataSymbolResolver(loaded, resolver), "Outer.Inner.Run");

        Assert.Equal(["old", "middle"], result.Overloads.SelectMany(o => o.Parameters).Select(p => p.Name));
    }

    // The method is a member of Base<int>, so its parameter is an int and not the T of the declaration. In the second case
    // Base<T> has an instance in each of two assemblies, as a framework type has that moved to another one.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetOverloads_CompiledMethodInheritedFromAConstructedType_KeepsTheTypeArguments(bool isForwarded)
    {
        const string baseSource = "namespace N; public class Base<T> { public void Put(T value) { } }";
        var old = Emit("Old", baseSource);
        var library = Emit("Lib", "namespace N; public class Derived : Base<int> { }", old);
        var moved = Emit("New", baseSource);
        var facade = Emit(
            "Old", "[assembly: System.Runtime.CompilerServices.TypeForwardedTo(typeof(N.Base<>))]", moved);

        var (loaded, resolver) = await LoadAsync(isForwarded ? [[old, library], [moved, facade, library]] : [[old, library]]);
        var result = GetOverloadsLogic.Execute(resolver, new MetadataSymbolResolver(loaded, resolver), "N.Derived.Put");

        Assert.Equal(isForwarded ? 2 : 1, resolver.GetAllInstances(Assert.Single(resolver.FindNamedTypes("N.Base"))).Count);
        Assert.Equal("N.Base<int>", result.ContainingType);
        Assert.Equal("int", Assert.Single(Assert.Single(result.Overloads).Parameters).Type);
    }

    private static MetadataReference Emit(string assemblyName, string source, params MetadataReference[] references)
    {
        var compilation = CSharpCompilation.Create(
            assemblyName, [CSharpSyntaxTree.ParseText(source)], [TestReferences.CoreLib, .. references],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var image = new MemoryStream();
        var emitted = compilation.Emit(image);
        Assert.True(emitted.Success, string.Join('\n', emitted.Diagnostics));
        return MetadataReference.CreateFromImage(image.ToArray());
    }

    // A project without sources for each list of references.
    private static async Task<(LoadedSolution Loaded, SymbolResolver Resolver)> LoadAsync(MetadataReference[][] projects)
    {
        var solution = new AdhocWorkspace().CurrentSolution;
        var compilations = new ConcurrentDictionary<ProjectId, Compilation>();
        foreach (var references in projects)
        {
            var projectId = ProjectId.CreateNewId();
            var name = $"App{compilations.Count}";
            solution = solution.AddProject(projectId, name, name, LanguageNames.CSharp)
                .AddMetadataReferences(projectId, [TestReferences.CoreLib, .. references]);
            compilations[projectId] = (await solution.GetProject(projectId)!.GetCompilationAsync())!;
        }

        var loaded = new LoadedSolution { Solution = solution, Compilations = compilations };
        return (loaded, new SymbolResolver(loaded));
    }

    [Theory]
    [InlineData("Outer.Inner.@Go", 1)]
    [InlineData("N.@Outer.Inner.@Inner", 1)]
    public void GetOverloads_EscapedMember_IsFound(string name, int count)
        => Assert.Equal(count, GetOverloadsLogic.Execute(_resolver, _metadata, name).Overloads.Count);

    [Theory]
    [InlineData("Outer.Inner.Inner", new[] { "public Inner() { }", "public Inner(int modern) { }", "static Inner() { }" })]
    [InlineData("Outer.Inner.Go", new[] { "public void Go() { }", "public void Go(int modern) { }" })]
    [InlineData("Outer.Inner.Old", new[] { "void IOld.Old() { }" })]
    [InlineData("Outer.Inner.New", new[] { "void INew.New() { }" })]
    public void GetMethodSource_OfAMultiTargetedType_MergesTheFrameworks(string name, string[] sources)
    {
        var (resolver, metadata) = CreateMultiTargeted();

        var items = GetMethodSourceLogic.Execute(resolver, metadata, [name]);

        Assert.All(items, i => Assert.Equal("ok", i.Status));
        Assert.Equal(sources, items.Select(i => i.Source!.Trim()).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("Outer.Inner.Inner", "Inner")]
    [InlineData("Outer.Inner..ctor", "Inner")]
    [InlineData("Outer.Box.Box", "Box")]
    [InlineData("Outer.Box<T>.Box", "Box")]
    [InlineData("N.Outer.Box<T>.Box", "Box")]
    [InlineData("Box<T>.Box", "Box")]
    public void ChangeSignature_FindsTheConstructor(string name, string type)
    {
        var constructor = ChangeSignatureLogic.ResolveMethod(_resolver, name);

        Assert.Equal(Microsoft.CodeAnalysis.MethodKind.Constructor, constructor.MethodKind);
        Assert.Equal(type, constructor.ContainingType.Name);
    }

    [Fact]
    public void GetTypeHierarchy_FindsTheType()
        => Assert.Equal("N.Derived", Assert.Single(GetTypeHierarchyLogic.Execute(_resolver, _metadata, "Outer.Inner").Derived).FullName);

    private static string FullName(string name)
        => (name.StartsWith("Environment", StringComparison.Ordinal) ? "System." : "N.") + name;
}
