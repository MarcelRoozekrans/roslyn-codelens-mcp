using Microsoft.CodeAnalysis;
using RoslynCodeLens.Tools;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests.Tools;

public class ImplicitUsageCollectorTests
{
    private static List<string> CollectAll(string source)
    {
        var (loaded, _) = RenameTestWorkspace.Create(("/src/Sample.cs", source));
        var compilation = loaded.Compilations.Values.Single();
        var tree = compilation.SyntaxTrees.Single();
        var model = compilation.GetSemanticModel(tree);

        var found = new List<ISymbol>();
        foreach (var node in tree.GetRoot().DescendantNodes())
            ImplicitUsageCollector.Collect(node, model, found);

        return found.ConvertAll(s => s.ToDisplayString());
    }

    [Fact]
    public void Using_MatchesOnlyTheParameterlessDispose()
    {
        var found = CollectAll("""
            public ref struct Buffer
            {
                public void Dispose() { }
                public void Dispose(bool clear) { }
            }
            public static class Use
            {
                public static void Run() { using var buffer = new Buffer(); }
            }
            """);

        Assert.Contains("Buffer.Dispose()", found, StringComparer.Ordinal);
        Assert.DoesNotContain("Buffer.Dispose(bool)", found, StringComparer.Ordinal);
    }

    [Fact]
    public void Using_ResourceWithoutAType_CollectsNothing()
    {
        var found = CollectAll("""
            public static class Use
            {
                public static void Run() { using (null) { } }
            }
            """);

        Assert.Empty(found);
    }

    [Fact]
    public void AwaitUsing_MatchesDisposeAsyncNotDispose()
    {
        var found = CollectAll("""
            using System.Threading.Tasks;
            public sealed class Resource
            {
                public void Dispose() { }
                public ValueTask DisposeAsync() => default;
            }
            public static class Use
            {
                public static async Task Run() { await using var resource = new Resource(); }
            }
            """);

        Assert.Contains("Resource.DisposeAsync()", found, StringComparer.Ordinal);
        Assert.DoesNotContain("Resource.Dispose()", found, StringComparer.Ordinal);
    }

    [Fact]
    public void TargetTypedNew_CollectsTheConstructor()
    {
        var found = CollectAll("""
            public sealed class Widget { public Widget() { } }
            public static class Use
            {
                public static Widget Make() => new();
            }
            """);

        Assert.Contains("Widget.Widget()", found, StringComparer.Ordinal);
    }

    [Fact]
    public void PositionalPattern_CollectsDeconstruct_PropertyAndTuplePatternsBindNone()
    {
        var found = CollectAll("""
            public sealed class Shape
            {
                public int Sides => 3;
                public void Deconstruct(out int sides, out int size) => (sides, size) = (3, 1);
            }
            public static class Use
            {
                public static bool Run(object o, (int, int) t) =>
                    o is Shape(3, _) || o is Shape { Sides: 4 } || t is (1, 2);
            }
            """);

        Assert.Equal(["Shape.Deconstruct(out int, out int)"], found);
    }

    [Fact]
    public void TupleAssignment_WithoutDeconstruct_CollectsNothing()
    {
        var found = CollectAll("""
            public static class Use
            {
                public static void Run(int x, int y) { (x, y) = (y, x); }
            }
            """);

        Assert.Empty(found);
    }
}
