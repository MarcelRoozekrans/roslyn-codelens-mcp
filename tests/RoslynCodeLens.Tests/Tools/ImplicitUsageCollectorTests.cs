using Microsoft.CodeAnalysis;
using RoslynCodeLens.Tools;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests.Tools;

public class ImplicitUsageCollectorTests
{
    private static List<string> CollectAll(string source, bool allowErrors = false)
    {
        var (loaded, _) = RenameTestWorkspace.Create(("/src/Sample.cs", source));
        var compilation = loaded.Compilations.Values.Single();
        var tree = compilation.SyntaxTrees.Single();
        var model = compilation.GetSemanticModel(tree);

        // A sample is code the compiler accepts, so what it binds is what C# binds, unless the test
        // is about code being edited, which the collector meets too and must not fail on.
        if (!allowErrors)
            Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));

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
    public void Using_GenericDisposeOverload_IsNotMatched()
    {
        var found = CollectAll("""
            public ref struct Buffer
            {
                public void Dispose() { }
                public void Dispose<T>() { }
            }
            public static class Use
            {
                public static void Run() { using var buffer = new Buffer(); }
            }
            """);

        Assert.Contains("Buffer.Dispose()", found, StringComparer.Ordinal);
        Assert.DoesNotContain("Buffer.Dispose<T>()", found, StringComparer.Ordinal);
    }

    [Theory]
    [InlineData("public void Dispose(int count = 0) { }", "Buffer.Dispose(int)")]
    [InlineData("public void Dispose(params int[] counts) { }", "Buffer.Dispose(params int[])")]
    public void Using_DisposeCallableWithoutArguments_IsMatched(string dispose, string expected)
    {
        var found = CollectAll($$"""
            public ref struct Buffer
            {
                {{dispose}}
                public void Dispose(string required) { }
            }
            public static class Use
            {
                public static void Run() { using var buffer = new Buffer(); }
            }
            """);

        Assert.Equal([expected], found.Where(f => f.StartsWith("Buffer.Dispose", StringComparison.Ordinal)));
    }

    [Fact]
    public void Using_ParameterlessDispose_IsPreferredOverOneWithOptionalParameters()
    {
        var found = CollectAll("""
            public ref struct Buffer
            {
                public void Dispose() { }
                public void Dispose(int count = 0) { }
                public void Dispose(params int[] counts) { }
            }
            public static class Use
            {
                public static void Run() { using var buffer = new Buffer(); }
            }
            """);

        Assert.Equal(["Buffer.Dispose()"], found.Where(f => f.StartsWith("Buffer.Dispose", StringComparison.Ordinal)));
    }

    [Fact]
    public void Using_OptionalParametersAreFilledBeforeAParamsArrayIsExpanded()
    {
        var found = CollectAll("""
            public ref struct Buffer
            {
                public void Dispose(int count = 0) { }
                public void Dispose(params int[] counts) { }
            }
            public static class Use
            {
                public static void Run() { using var buffer = new Buffer(); }
            }
            """);

        Assert.Equal(["Buffer.Dispose(int)"], found.Where(f => f.StartsWith("Buffer.Dispose", StringComparison.Ordinal)));
    }

    [Fact]
    public void Using_StaticDisposeOverload_IsNotMatched()
    {
        // With an instance receiver, overload resolution drops static candidates.
        var found = CollectAll("""
            public ref struct Buffer
            {
                public void Dispose(int count = 0) { }
                public static void Dispose() { }
            }
            public static class Use
            {
                public static void Run() { using var buffer = new Buffer(); }
            }
            """);

        Assert.Equal(["Buffer.Dispose(int)"], found.Where(f => f.StartsWith("Buffer.Dispose", StringComparison.Ordinal)));
    }

    [Fact]
    public void AwaitUsing_WithoutDisposeAsync_CollectsNothing()
    {
        var found = CollectAll("""
            public sealed class Resource { }
            public static class Use
            {
                public static async System.Threading.Tasks.Task Run() { await using var resource = new Resource(); }
            }
            """, allowErrors: true);

        Assert.Empty(found);
    }

    [Fact]
    public void AwaitUsing_DisposeAsyncReturningNoAwaitable_CollectsOnlyDisposeAsync()
    {
        var found = CollectAll("""
            public sealed class Resource { public void DisposeAsync() { } }
            public static class Use
            {
                public static async System.Threading.Tasks.Task Run() { await using var resource = new Resource(); }
            }
            """, allowErrors: true);

        Assert.Equal(["Resource.DisposeAsync()"], found);
    }

    [Fact]
    public void AwaitUsing_DisposeAsyncWithOptionalParameter_IsMatched()
    {
        var found = CollectAll("""
            using System.Threading.Tasks;
            public sealed class Resource
            {
                public ValueTask DisposeAsync(bool flush = true) => default;
            }
            public static class Use
            {
                public static async Task Run() { await using var resource = new Resource(); }
            }
            """);

        Assert.Contains("Resource.DisposeAsync(bool)", found, StringComparer.Ordinal);
    }

    [Fact]
    public void Using_ResourceImplementingIDisposable_IsDisposedThroughTheInterface()
    {
        // The interface decides: the public Dispose(bool) is not what using calls.
        var found = CollectAll("""
            public sealed class Resource : System.IDisposable
            {
                void System.IDisposable.Dispose() { }
                public void Dispose(bool flush = true) { }
            }
            public static class Use
            {
                public static void Run() { using var resource = new Resource(); }
            }
            """);

        Assert.Contains("Resource.System.IDisposable.Dispose()", found, StringComparer.Ordinal);
        Assert.DoesNotContain("Resource.Dispose(bool)", found, StringComparer.Ordinal);
    }

    private const string CustomAwaitables = """
        using System;
        using System.Runtime.CompilerServices;
        public sealed class Step { public StepAwaiter GetAwaiter() => default; }
        public struct StepAwaiter : INotifyCompletion
        {
            public bool IsCompleted => true;
            public bool GetResult() => false;
            public void OnCompleted(Action continuation) { }
        }
        public sealed class Done { public DoneAwaiter GetAwaiter() => default; }
        public struct DoneAwaiter : INotifyCompletion
        {
            public bool IsCompleted => true;
            public void GetResult() { }
            public void OnCompleted(Action continuation) { }
        }
        """;

    [Fact]
    public void AwaitForeach_CollectsTheAwaiterMembersOfMoveNextAsyncAndDisposeAsync()
    {
        var found = CollectAll(CustomAwaitables + """
            public sealed class Feed
            {
                public Enumerator GetAsyncEnumerator() => new();
                public sealed class Enumerator
                {
                    public int Current => 0;
                    public Step MoveNextAsync() => new();
                    public Done DisposeAsync() => new();
                }
            }
            public static class Use
            {
                public static async System.Threading.Tasks.Task Run() { await foreach (var item in new Feed()) { } }
            }
            """);

        Assert.Contains("Step.GetAwaiter()", found, StringComparer.Ordinal);
        Assert.Contains("StepAwaiter.IsCompleted", found, StringComparer.Ordinal);
        Assert.Contains("StepAwaiter.GetResult()", found, StringComparer.Ordinal);
        Assert.Contains("Done.GetAwaiter()", found, StringComparer.Ordinal);
        Assert.Contains("DoneAwaiter.IsCompleted", found, StringComparer.Ordinal);
        Assert.Contains("DoneAwaiter.GetResult()", found, StringComparer.Ordinal);
    }

    [Theory]
    [InlineData("await using (var resource = new Resource()) { }")]
    [InlineData("await using var resource = new Resource();")]
    public void AwaitUsing_CollectsTheAwaiterMembersOfDisposeAsync(string statement)
    {
        var found = CollectAll(CustomAwaitables + $$"""
            public sealed class Resource { public Done DisposeAsync() => new(); }
            public static class Use
            {
                public static async System.Threading.Tasks.Task Run() { {{statement}} }
            }
            """);

        Assert.Contains("Resource.DisposeAsync()", found, StringComparer.Ordinal);
        Assert.Contains("Done.GetAwaiter()", found, StringComparer.Ordinal);
        Assert.Contains("DoneAwaiter.IsCompleted", found, StringComparer.Ordinal);
        Assert.Contains("DoneAwaiter.GetResult()", found, StringComparer.Ordinal);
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
