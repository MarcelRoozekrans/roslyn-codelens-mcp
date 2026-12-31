using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tools;
using RoslynCodeLens.Tests.Tools;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests.Symbols;

public class InterfaceConstructionFilterTests
{
    private const string Declarations = """
        public interface ISource<T> { void Get(); }
        public interface IProducer<out T> { void Get(); }
        public interface IOther<T> { void Get(); }
        public class Outer<T> { public class Inner { } }
        """;

    [Theory]
    // Invariant type parameter: the type arguments must be the same.
    [InlineData("Target : ISource<int>", "ISource<string>", true)]
    [InlineData("Target : ISource<int>", "ISource<int>", false)]
    // A type parameter of a generic target type matches any argument: Target<string> is behind ISource<string>.
    [InlineData("Target<U> : ISource<U>", "ISource<string>", false)]
    [InlineData("Target<U> : ISource<Outer<U>>", "ISource<Outer<int>>", false)]
    [InlineData("Target<U> : ISource<Outer<U>>", "ISource<int>", true)]
    // A variant type parameter converts between reference types, never between value types.
    [InlineData("Target : IProducer<string>", "IProducer<object>", false)]
    [InlineData("Target : IProducer<int>", "IProducer<long>", true)]
    // Identity conversions: tuple element names, and object against dynamic.
    [InlineData("Target : ISource<(int a, int b)>", "ISource<(int, int)>", false)]
    [InlineData("Target : ISource<(int, int)>", "ISource<(int, string)>", true)]
    [InlineData("Target : ISource<object>", "ISource<dynamic>", false)]
    [InlineData("Target : ISource<int[]>", "ISource<int[]>", false)]
    [InlineData("Target : ISource<int[]>", "ISource<int[,]>", true)]
    [InlineData("Target : ISource<int[]>", "ISource<string[]>", true)]
    [InlineData("Target : ISource<int[]>", "ISource<int>", true)]
    // A nested type of a generic type differs by its containing type's type arguments.
    [InlineData("Target : ISource<Outer<int>.Inner>", "ISource<Outer<int>.Inner>", false)]
    [InlineData("Target : ISource<Outer<int>.Inner>", "ISource<Outer<string>.Inner>", true)]
    [InlineData("Target : ISource<Outer<int>>", "ISource<Outer<string>>", true)]
    // An unresolved type could be anything.
    [InlineData("Target : ISource<Missing>", "ISource<int>", false)]
    // An interface the target's type does not implement says nothing about the target.
    [InlineData("Target : ISource<int>", "IOther<string>", false)]
    public void IsUnreachable_ComparesTheConstructionsOfTheCalledInterface(
        string targetHeader, string receiverType, bool expected)
    {
        var (filter, call, model) = Setup(targetHeader, receiverType);

        Assert.NotNull(filter);
        Assert.Equal(expected, filter.IsUnreachable(call, model));
    }

    [Fact]
    public void IsUnreachable_CallOnTheClassItself_IsKept()
    {
        var (filter, call, model) = Setup("Target : ISource<int>", "Target");

        Assert.NotNull(filter);
        Assert.False(filter.IsUnreachable(call, model));
    }

    [Fact]
    public void IsUnreachable_InterfaceMemberTarget_ComparesAgainstItsOwnInterface()
    {
        var (_, call, model) = Setup("Target : ISource<int>", "ISource<string>");
        var target = Compilation(model).GetTypeByMetadataName("IProducer`1")!.GetMembers("Get").Single();
        var filter = InterfaceConstructionFilter.Create(target, Comparer(model));

        Assert.NotNull(filter);
        // ISource is not IProducer's family: the site says nothing about IProducer<T>.Get.
        Assert.False(filter.IsUnreachable(call, model));
    }

    [Theory]
    // Bag's own GetEnumerator is the call. The loop's IEnumerator<int>.Current does not reject it, although Bag
    // implements IEnumerator<string> as well.
    [InlineData("Bag", "Bag.GetEnumerator()", false)]
    // Through IEnumerable<string>, which Bag does not implement.
    [InlineData("System.Collections.Generic.IEnumerable<string>", "Bag.GetEnumerator()", true)]
    // The explicit IEnumerator<string>.Current implementation stands for IEnumerator<T>.Current.
    [InlineData("System.Collections.Generic.IEnumerable<int>", "Bag.System.Collections.Generic.IEnumerator<string>.Current", true)]
    [InlineData("System.Collections.Generic.IEnumerable<string>", "Bag.System.Collections.Generic.IEnumerator<string>.Current", false)]
    public void IsUnreachable_Foreach_IsJudgedByTheMemberThatStandsForTheTarget(
        string collectionType, string targetName, bool expected)
    {
        var source = $$"""
            using System.Collections;
            using System.Collections.Generic;
            public sealed class Bag : IEnumerable<int>, IEnumerator<string>
            {
                public IEnumerator<int> GetEnumerator() => null!;
                IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
                string IEnumerator<string>.Current => "";
                object IEnumerator.Current => "";
                public bool MoveNext() => false;
                public void Reset() { }
                public void Dispose() { }
            }
            public static class User
            {
                public static void Use({{collectionType}} items) { foreach (var item in items) { } }
            }
            """;
        var tree = CSharpSyntaxTree.ParseText(source);
        var refs = new[] { TestReferences.CoreLib };
        var compilation = CSharpCompilation.Create("C", [tree], refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var model = compilation.GetSemanticModel(tree);
        var target = compilation.GetTypeByMetadataName("Bag")!.GetMembers()
            .Single(m => string.Equals(m.ToDisplayString(), targetName, StringComparison.Ordinal));
        var loop = tree.GetRoot().DescendantNodes().OfType<ForEachStatementSyntax>().Single();

        var filter = InterfaceConstructionFilter.Create(target, Comparer(model));

        Assert.NotNull(filter);
        Assert.Equal(expected, filter.IsUnreachable(loop, model));
    }

    /// <summary>
    /// A call inside the generic type uses its T too. Box&lt;Box&lt;T&gt;&gt; can be behind IBox&lt;Box&lt;T&gt;&gt;, and no
    /// Twin behind IBox&lt;string&gt;.
    /// </summary>
    [Theory]
    [InlineData("Demo.Box.Put", 6, 7, 8, 13)]
    [InlineData("Demo.Twin.Put", 7, 13)]
    public void CallInsideTheGenericType_IsKeptWhenAConstructionCanBeBehindIt(string symbol, params int[] lines)
    {
        const string source = """
            using System.Collections.Generic; namespace Demo;
            public interface IBox<T> { void Put(T x); }
            public class Box<T> : IBox<T>
            {
                public void Put(T x) { }
                public static void Use(IBox<Box<T>> b, Box<T> v) { b.Put(v); }
                public static void Open(IBox<T> b, T v) { b.Put(v); }
                public static void Other(IBox<string> b) { b.Put("x"); }
            }
            public class Twin<A> : IBox<List<A>>
            {
                public void Put(List<A> x) { }
                public static void Use(IBox<List<List<A>>> b) { b.Put(null!); }
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(("Code.cs", source));

        var result = FindCallersLogic.Execute(loaded, resolver, new MetadataSymbolResolver(loaded, resolver), symbol);

        Assert.Equal(lines, result.Callers.Select(c => c.Line).Order());
    }

    [Fact]
    public void Create_TypeTarget_IsNull()
    {
        var (_, _, model) = Setup("Target : ISource<int>", "Target");
        var type = Compilation(model).GetTypeByMetadataName("Target")!;

        Assert.Null(InterfaceConstructionFilter.Create(type, Comparer(model)));
    }

    [Fact]
    public void Create_MemberOfATypeWithoutGenericInterfaces_IsNull()
    {
        var (_, _, model) = Setup("Target : System.IDisposable", "Target", "public void Dispose() { }");
        var get = Compilation(model).GetTypeByMetadataName("Target")!.GetMembers("Get").Single();

        Assert.Null(InterfaceConstructionFilter.Create(get, Comparer(model)));
    }

    private static (InterfaceConstructionFilter? Filter, SyntaxNode Call, SemanticModel Model) Setup(
        string targetHeader, string receiverType, string extraMembers = "")
    {
        var source = $$"""
            {{Declarations}}
            public class {{targetHeader}}
            {
                public void Get() { }
                {{extraMembers}}
            }
            public static class User
            {
                public static void Use({{receiverType}} x) => x.Get();
            }
            """;
        var tree = CSharpSyntaxTree.ParseText(source);
        var refs = new[] { TestReferences.CoreLib };
        var compilation = CSharpCompilation.Create("C", [tree], refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var model = compilation.GetSemanticModel(tree);

        var targetType = compilation.GlobalNamespace.GetTypeMembers("Target").Single();
        var target = targetType.GetMembers("Get").Single();
        var call = tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>().Single();
        var name = ((MemberAccessExpressionSyntax)call.Expression).Name;

        return (InterfaceConstructionFilter.Create(target, Comparer(model)), name, model);
    }

    private static Compilation Compilation(SemanticModel model) => model.Compilation;

    private static NamedTypeSignatureComparer Comparer(SemanticModel model)
        => new(TypeForwardingMap.Build([model.Compilation]), FileLocalTypeMap.Empty);
}
