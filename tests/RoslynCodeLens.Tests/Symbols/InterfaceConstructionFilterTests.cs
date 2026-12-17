using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoslynCodeLens.Symbols;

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
        var refs = new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) };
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
        => new(TypeForwardingMap.Build([model.Compilation]));
}
