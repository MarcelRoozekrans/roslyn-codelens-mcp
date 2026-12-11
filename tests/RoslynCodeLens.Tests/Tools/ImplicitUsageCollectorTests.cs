using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoslynCodeLens.Tools;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests.Tools;

public class ImplicitUsageCollectorTests
{
    private static List<string> CollectAll(string source, bool allowErrors = false, bool allowUnsafe = false)
        => CollectAll(Compile(source, allowErrors, allowUnsafe));

    private static Compilation Compile(string source, bool allowErrors = false, bool allowUnsafe = false)
    {
        var (loaded, _) = RenameTestWorkspace.Create(("/src/Sample.cs", source));
        var compilation = loaded.Compilations.Values.Single();
        if (allowUnsafe)
            compilation = compilation.WithOptions(((CSharpCompilationOptions)compilation.Options).WithAllowUnsafe(true));

        // A sample is code the compiler accepts, so what it binds is what C# binds, unless the test
        // is about code being edited, which the collector meets too and must not fail on.
        if (!allowErrors)
            Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));

        return compilation;
    }

    private static List<string> CollectAll(Compilation compilation)
    {
        var tree = compilation.SyntaxTrees.Single();
        var model = compilation.GetSemanticModel(tree);

        var found = new List<ISymbol>();
        foreach (var node in tree.GetRoot().DescendantNodes())
            ImplicitUsageCollector.Collect(node, model, found);

        return found.ConvertAll(s => s.ToDisplayString());
    }

    /// <summary>
    /// Emits the sample, runs its static Use.Run and returns Trace.Log. The members a sample
    /// calls append their names to it, so the log shows which method the compiled code called.
    /// </summary>
    private static string RunAndReadTrace(Compilation compilation)
    {
        using var image = new MemoryStream();
        Assert.True(compilation.Emit(image).Success);
        image.Position = 0;

        var context = new AssemblyLoadContext(name: null, isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(image);
            if (assembly.GetType("Use")!.GetMethod("Run")!.Invoke(null, null) is Task task)
                task.GetAwaiter().GetResult();
            return (string)assembly.GetType("Trace")!.GetField("Log")!.GetValue(null)!;
        }
        finally
        {
            context.Unload();
        }
    }

    private const string TraceType = "\npublic static class Trace { public static string Log = \"\"; }\n";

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

        Assert.Equal([expected], found.Where(f => f.StartsWith("Buffer.Dispose", StringComparison.Ordinal)), StringComparer.Ordinal);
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

        Assert.Equal(["Buffer.Dispose()"], found.Where(f => f.StartsWith("Buffer.Dispose", StringComparison.Ordinal)), StringComparer.Ordinal);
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

        Assert.Equal(["Buffer.Dispose(int)"], found.Where(f => f.StartsWith("Buffer.Dispose", StringComparison.Ordinal)), StringComparer.Ordinal);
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

        Assert.Equal(["Buffer.Dispose(int)"], found.Where(f => f.StartsWith("Buffer.Dispose", StringComparison.Ordinal)), StringComparer.Ordinal);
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

    // A foreach disposes an enumerator that implements IDisposable through the interface, and
    // Roslyn names the interface member, so the method the loop calls is its implementation.
    [Theory]
    [InlineData("public struct Enumerator : System.IDisposable", "public void Dispose()", "Feed.Enumerator.Dispose()")]
    [InlineData("public sealed class Enumerator : System.IDisposable", "public void Dispose()", "Feed.Enumerator.Dispose()")]
    [InlineData("public struct Enumerator : System.IDisposable", "void System.IDisposable.Dispose()", "Feed.Enumerator.System.IDisposable.Dispose()")]
    public void Foreach_EnumeratorImplementingIDisposable_CollectsTheImplementingDispose(
        string declaration, string dispose, string expected)
    {
        var compilation = Compile($$"""
            public sealed class Feed
            {
                public Enumerator GetEnumerator() => new();
                {{declaration}}
                {
                    public int Current => 0;
                    public bool MoveNext() => false;
                    {{dispose}} => Trace.Log += "Enumerator.Dispose;";
                }
            }
            public static class Use
            {
                public static void Run() { foreach (var item in new Feed()) { } }
            }
            """ + TraceType);

        Assert.Equal("System.IDisposable.Dispose()", DisposeMethodOfTheForeach(compilation));
        Assert.Equal("Enumerator.Dispose;", RunAndReadTrace(compilation));
        Assert.Contains(expected, CollectAll(compilation), StringComparer.Ordinal);
    }

    // await foreach disposes the same way, and Roslyn names the method the loop calls, unless the
    // enumerator implements IAsyncDisposable explicitly.
    [Theory]
    [InlineData("public ValueTask DisposeAsync()", "Feed.Enumerator.DisposeAsync()", "Feed.Enumerator.DisposeAsync()")]
    [InlineData("ValueTask System.IAsyncDisposable.DisposeAsync()", "System.IAsyncDisposable.DisposeAsync()",
        "Feed.Enumerator.System.IAsyncDisposable.DisposeAsync()")]
    public void AwaitForeach_EnumeratorImplementingIAsyncDisposable_CollectsTheImplementingDisposeAsync(
        string dispose, string roslynNames, string expected)
    {
        var compilation = Compile($$"""
            using System.Threading.Tasks;
            public sealed class Feed
            {
                public Enumerator GetAsyncEnumerator() => new();
                public struct Enumerator : System.IAsyncDisposable
                {
                    public int Current => 0;
                    public ValueTask<bool> MoveNextAsync() => default;
                    {{dispose}} { Trace.Log += "Enumerator.DisposeAsync;"; return default; }
                }
            }
            public static class Use
            {
                public static async Task Run() { await foreach (var item in new Feed()) { } }
            }
            """ + TraceType);

        Assert.Equal(roslynNames, DisposeMethodOfTheForeach(compilation));
        Assert.Equal("Enumerator.DisposeAsync;", RunAndReadTrace(compilation));
        Assert.Contains(expected, CollectAll(compilation), StringComparer.Ordinal);
    }

    private static string? DisposeMethodOfTheForeach(Compilation compilation)
    {
        var tree = compilation.SyntaxTrees.Single();
        var forEach = tree.GetRoot().DescendantNodes().OfType<ForEachStatementSyntax>().Single();
        return compilation.GetSemanticModel(tree).GetForEachStatementInfo(forEach).DisposeMethod?.ToDisplayString();
    }

    // A using of a Resource? disposes the underlying Resource through the interface. Nullable<T>
    // itself implements no interface, so the implementation is looked up on Resource.
    [Theory]
    [InlineData(false, "using (Resource? resource = new Resource()) { }")]
    [InlineData(false, "using Resource? resource = new Resource();")]
    [InlineData(false, "using (Make()) { }")]
    [InlineData(true, "await using (Resource? resource = new Resource()) { }")]
    [InlineData(true, "await using Resource? resource = new Resource();")]
    public void Using_NullableResource_CollectsTheDisposeOfTheUnderlyingType(bool isAsync, string statement)
    {
        var (resource, run) = isAsync
            ? ("""
               public struct Resource : System.IAsyncDisposable
               {
                   public System.Threading.Tasks.ValueTask DisposeAsync() { Trace.Log += "Resource.DisposeAsync;"; return default; }
               }
               """,
               "public static async System.Threading.Tasks.Task Run()")
            : ("""
               public struct Resource : System.IDisposable
               {
                   public void Dispose() => Trace.Log += "Resource.Dispose;";
               }
               """,
               "public static void Run()");
        var compilation = Compile(resource + $$"""

            public static class Use
            {
                private static Resource? Make() => new Resource();
                {{run}} { {{statement}} }
            }
            """ + TraceType);
        var (disposable, name) = isAsync
            ? (compilation.GetTypeByMetadataName("System.IAsyncDisposable")!, "DisposeAsync")
            : (compilation.GetSpecialType(SpecialType.System_IDisposable), "Dispose");
        var nullableResource = compilation.GetSpecialType(SpecialType.System_Nullable_T)
            .Construct(compilation.GetTypeByMetadataName("Resource")!);

        Assert.Null(nullableResource.FindImplementationForInterfaceMember(disposable.GetMembers(name).Single()));
        Assert.Equal($"Resource.{name};", RunAndReadTrace(compilation));
        Assert.Contains($"Resource.{name}()", CollectAll(compilation), StringComparer.Ordinal);
    }

    // Overload resolution removes the methods of a base type when a method of a more derived type
    // applies, before it ranks what is left by the arguments they need filled in.
    [Theory]
    [InlineData("await using (var resource = new Resource()) { }")]
    [InlineData("await using var resource = new Resource();")]
    public void AwaitUsing_DisposeAsyncOfTheDerivedType_IsPreferredOverAParameterlessOneOfTheBase(string statement)
    {
        var compilation = Compile($$"""
            using System.Threading.Tasks;
            public class Base
            {
                public ValueTask DisposeAsync() { Trace.Log += "Base.DisposeAsync;"; return default; }
            }
            public sealed class Resource : Base
            {
                public ValueTask DisposeAsync(int count = 0) { Trace.Log += "Resource.DisposeAsync;"; return default; }
            }
            public static class Use
            {
                public static async Task Run() { {{statement}} }
                public static ValueTask Call() => new Resource().DisposeAsync();
            }
            """ + TraceType);

        Assert.Equal("Resource.DisposeAsync(int)", BoundMethodOfTheCall(compilation));
        Assert.Equal("Resource.DisposeAsync;", RunAndReadTrace(compilation));
        var found = CollectAll(compilation);
        Assert.Contains("Resource.DisposeAsync(int)", found, StringComparer.Ordinal);
        Assert.DoesNotContain("Base.DisposeAsync()", found, StringComparer.Ordinal);
    }

    // An override counts as declared where the method it overrides is, so the derived type's own
    // overload still removes it.
    [Fact]
    public void AwaitUsing_OverrideCountsAsAMethodOfTheBase()
    {
        var compilation = Compile("""
            using System.Threading.Tasks;
            public class Base
            {
                public virtual ValueTask DisposeAsync() { Trace.Log += "Base.DisposeAsync;"; return default; }
            }
            public sealed class Resource : Base
            {
                public override ValueTask DisposeAsync() { Trace.Log += "Resource.DisposeAsync();"; return default; }
                public ValueTask DisposeAsync(int count = 0) { Trace.Log += "Resource.DisposeAsync(int);"; return default; }
            }
            public static class Use
            {
                public static async Task Run() { await using var resource = new Resource(); }
                public static ValueTask Call() => new Resource().DisposeAsync();
            }
            """ + TraceType);

        Assert.Equal("Resource.DisposeAsync(int)", BoundMethodOfTheCall(compilation));
        Assert.Equal("Resource.DisposeAsync(int);", RunAndReadTrace(compilation));
        var found = CollectAll(compilation);
        Assert.Contains("Resource.DisposeAsync(int)", found, StringComparer.Ordinal);
        Assert.DoesNotContain("Resource.DisposeAsync()", found, StringComparer.Ordinal);
    }

    [Fact]
    public void AwaitUsing_DerivedDisposeAsyncThatNeedsArguments_LeavesTheBaseOne()
    {
        var compilation = Compile("""
            using System.Threading.Tasks;
            public class Base
            {
                public ValueTask DisposeAsync() { Trace.Log += "Base.DisposeAsync;"; return default; }
            }
            public sealed class Resource : Base
            {
                public ValueTask DisposeAsync(int count) { Trace.Log += "Resource.DisposeAsync;"; return default; }
            }
            public static class Use
            {
                public static async Task Run() { await using var resource = new Resource(); }
                public static ValueTask Call() => new Resource().DisposeAsync();
            }
            """ + TraceType);

        Assert.Equal("Base.DisposeAsync()", BoundMethodOfTheCall(compilation));
        Assert.Equal("Base.DisposeAsync;", RunAndReadTrace(compilation));
        var found = CollectAll(compilation);
        Assert.Contains("Base.DisposeAsync()", found, StringComparer.Ordinal);
        Assert.DoesNotContain("Resource.DisposeAsync(int)", found, StringComparer.Ordinal);
    }

    // An extension method is a candidate only when no instance method applies.
    [Fact]
    public void AwaitUsing_InstanceGetAwaiter_IsPreferredOverAnExtensionOne()
    {
        var compilation = Compile(CustomAwaitables + """
            public sealed class Pending { public DoneAwaiter GetAwaiter() => default; }
            public static class PendingExtensions { public static StepAwaiter GetAwaiter(this Pending pending) => default; }
            public sealed class Resource { public Pending DisposeAsync() => new(); }
            public static class Use
            {
                public static async System.Threading.Tasks.Task Run() { await using var resource = new Resource(); }
                public static async System.Threading.Tasks.Task Call() => await new Pending();
            }
            """);

        var tree = compilation.SyntaxTrees.Single();
        var awaitExpression = tree.GetRoot().DescendantNodes().OfType<AwaitExpressionSyntax>().Single();
        Assert.Equal("Pending.GetAwaiter()",
            compilation.GetSemanticModel(tree).GetAwaitExpressionInfo(awaitExpression).GetAwaiterMethod?.ToDisplayString());
        var found = CollectAll(compilation);
        Assert.Equal(2, found.Count(f => string.Equals(f, "Pending.GetAwaiter()", StringComparison.Ordinal)));
        Assert.Equal(2, found.Count(f => string.Equals(f, "DoneAwaiter.GetResult()", StringComparison.Ordinal)));
        Assert.DoesNotContain("StepAwaiter.GetResult()", found, StringComparer.Ordinal);
    }

    // Overload resolution keeps only the methods of the highest OverloadResolutionPriority among
    // those a type declares, before it ranks what is left by the arguments they need filled in.
    [Theory]
    [InlineData("await using (var resource = new Resource()) { }")]
    [InlineData("await using var resource = new Resource();")]
    public void AwaitUsing_DisposeAsyncWithAHigherPriority_IsPreferredOverAParameterlessOne(string statement)
    {
        var compilation = Compile($$"""
            using System.Runtime.CompilerServices;
            using System.Threading.Tasks;
            public sealed class Resource
            {
                public ValueTask DisposeAsync() { Trace.Log += "Resource.DisposeAsync();"; return default; }
                [OverloadResolutionPriority(1)]
                public ValueTask DisposeAsync(int count = 0) { Trace.Log += "Resource.DisposeAsync(int);"; return default; }
            }
            public static class Use
            {
                public static async Task Run() { {{statement}} }
                public static ValueTask Call() => new Resource().DisposeAsync();
            }
            """ + TraceType);

        Assert.Equal("Resource.DisposeAsync(int)", BoundMethodOfTheCall(compilation));
        Assert.Equal("Resource.DisposeAsync(int);", RunAndReadTrace(compilation));
        var found = CollectAll(compilation);
        Assert.Contains("Resource.DisposeAsync(int)", found, StringComparer.Ordinal);
        Assert.DoesNotContain("Resource.DisposeAsync()", found, StringComparer.Ordinal);
    }

    [Fact]
    public void AwaitUsing_EqualPriorities_StillPreferTheParameterlessDisposeAsync()
    {
        var compilation = Compile("""
            using System.Runtime.CompilerServices;
            using System.Threading.Tasks;
            public sealed class Resource
            {
                [OverloadResolutionPriority(1)]
                public ValueTask DisposeAsync() { Trace.Log += "Resource.DisposeAsync();"; return default; }
                [OverloadResolutionPriority(1)]
                public ValueTask DisposeAsync(int count = 0) { Trace.Log += "Resource.DisposeAsync(int);"; return default; }
            }
            public static class Use
            {
                public static async Task Run() { await using var resource = new Resource(); }
                public static ValueTask Call() => new Resource().DisposeAsync();
            }
            """ + TraceType);

        Assert.Equal("Resource.DisposeAsync()", BoundMethodOfTheCall(compilation));
        Assert.Equal("Resource.DisposeAsync();", RunAndReadTrace(compilation));
        var found = CollectAll(compilation);
        Assert.Contains("Resource.DisposeAsync()", found, StringComparer.Ordinal);
        Assert.DoesNotContain("Resource.DisposeAsync(int)", found, StringComparer.Ordinal);
    }

    // An override has the priority of the method it overrides and counts as declared in the same
    // type, so the base type's removal takes it out before its priority could outrank the derived
    // type's own overload.
    [Fact]
    public void AwaitUsing_PriorityOfAnOverriddenBaseMethod_DoesNotOutrankTheDerivedType()
    {
        var compilation = Compile("""
            using System.Runtime.CompilerServices;
            using System.Threading.Tasks;
            public class Base
            {
                [OverloadResolutionPriority(1)]
                public virtual ValueTask DisposeAsync(int count = 0) { Trace.Log += "Base.DisposeAsync;"; return default; }
            }
            public sealed class Resource : Base
            {
                public override ValueTask DisposeAsync(int count = 0) { Trace.Log += "Resource.DisposeAsync(int);"; return default; }
                public ValueTask DisposeAsync() { Trace.Log += "Resource.DisposeAsync();"; return default; }
            }
            public static class Use
            {
                public static async Task Run() { await using var resource = new Resource(); }
                public static ValueTask Call() => new Resource().DisposeAsync();
            }
            """ + TraceType);

        Assert.Equal("Resource.DisposeAsync()", BoundMethodOfTheCall(compilation));
        Assert.Equal("Resource.DisposeAsync();", RunAndReadTrace(compilation));
        var found = CollectAll(compilation);
        Assert.Contains("Resource.DisposeAsync()", found, StringComparer.Ordinal);
        Assert.DoesNotContain("Resource.DisposeAsync(int)", found, StringComparer.Ordinal);
    }

    // Priority picks GetAwaiter(int), and an await accepts no GetAwaiter with parameters, so the
    // await does not compile and Roslyn binds no awaiter at all.
    [Fact]
    public void AwaitUsing_PrioritizedGetAwaiterWithAnOptionalParameter_BindsNoAwaiter()
    {
        var compilation = Compile(CustomAwaitables + """
            public sealed class Pending
            {
                public DoneAwaiter GetAwaiter() => default;
                [OverloadResolutionPriority(1)]
                public DoneAwaiter GetAwaiter(int timeout = 0) => default;
            }
            public sealed class Resource { public Pending DisposeAsync() => new(); }
            public static class Use
            {
                public static async System.Threading.Tasks.Task Run() { await using var resource = new Resource(); }
                public static async System.Threading.Tasks.Task Call() => await new Pending();
            }
            """, allowErrors: true);

        var info = AwaitInfoOfTheCall(compilation);
        Assert.Null(info.GetAwaiterMethod);
        Assert.Null(info.GetResultMethod);
        var found = CollectAll(compilation);
        Assert.Contains("Resource.DisposeAsync()", found, StringComparer.Ordinal);
        Assert.DoesNotContain(found, f => f.StartsWith("Pending.GetAwaiter", StringComparison.Ordinal));
        Assert.DoesNotContain("DoneAwaiter.GetResult()", found, StringComparer.Ordinal);
    }

    // The same holds for GetResult: Roslyn keeps GetAwaiter and IsCompleted, and binds no GetResult.
    [Fact]
    public void AwaitUsing_PrioritizedGetResultWithAnOptionalParameter_BindsNoGetResult()
    {
        var compilation = Compile("""
            using System;
            using System.Runtime.CompilerServices;
            public sealed class Pending { public PendingAwaiter GetAwaiter() => default; }
            public struct PendingAwaiter : INotifyCompletion
            {
                public bool IsCompleted => true;
                public void GetResult() { }
                [OverloadResolutionPriority(1)]
                public void GetResult(int timeout = 0) { }
                public void OnCompleted(Action continuation) { }
            }
            public sealed class Resource { public Pending DisposeAsync() => new(); }
            public static class Use
            {
                public static async System.Threading.Tasks.Task Run() { await using var resource = new Resource(); }
                public static async System.Threading.Tasks.Task Call() => await new Pending();
            }
            """, allowErrors: true);

        var info = AwaitInfoOfTheCall(compilation);
        Assert.Equal("Pending.GetAwaiter()", info.GetAwaiterMethod?.ToDisplayString());
        Assert.Null(info.GetResultMethod);
        var found = CollectAll(compilation);
        Assert.Equal(2, found.Count(f => string.Equals(f, "Pending.GetAwaiter()", StringComparison.Ordinal)));
        Assert.Equal(2, found.Count(f => string.Equals(f, "PendingAwaiter.IsCompleted", StringComparison.Ordinal)));
        Assert.DoesNotContain(found, f => f.StartsWith("PendingAwaiter.GetResult", StringComparison.Ordinal));
    }

    [Fact]
    public void AwaitUsing_AwaiterWithoutGetResult_CollectsGetAwaiterAndIsCompleted()
    {
        var found = CollectAll("""
            using System;
            using System.Runtime.CompilerServices;
            public sealed class Pending { public PendingAwaiter GetAwaiter() => default; }
            public struct PendingAwaiter : INotifyCompletion
            {
                public bool IsCompleted => true;
                public void OnCompleted(Action continuation) { }
            }
            public sealed class Resource { public Pending DisposeAsync() => new(); }
            public static class Use
            {
                public static async System.Threading.Tasks.Task Run() { await using var resource = new Resource(); }
            }
            """, allowErrors: true);

        Assert.Equal(["Pending.Pending()", "Resource.DisposeAsync()", "Pending.GetAwaiter()", "PendingAwaiter.IsCompleted"], found);
    }

    // Without the priority the GetAwaiter for Pending is the better match. With it, the one for
    // object is the only candidate left in its static class.
    [Fact]
    public void AwaitUsing_ExtensionGetAwaiterWithAHigherPriority_IsPreferredOverABetterMatch()
    {
        var compilation = Compile(CustomAwaitables + """
            public sealed class Pending;
            public static class PendingExtensions
            {
                public static StepAwaiter GetAwaiter(this Pending pending) => default;
                [OverloadResolutionPriority(1)]
                public static DoneAwaiter GetAwaiter(this object value) => default;
            }
            public sealed class Resource { public Pending DisposeAsync() => new(); }
            public static class Use
            {
                public static async System.Threading.Tasks.Task Run() { await using var resource = new Resource(); }
                public static async System.Threading.Tasks.Task Call() => await new Pending();
            }
            """);

        Assert.Equal("PendingExtensions.GetAwaiter(object)", AwaitInfoOfTheCall(compilation).GetAwaiterMethod?.ToDisplayString());
        // The await expression names the static method, and the await using the reduced one.
        var found = CollectAll(compilation);
        Assert.Contains("PendingExtensions.GetAwaiter(object)", found, StringComparer.Ordinal);
        Assert.Contains("object.GetAwaiter()", found, StringComparer.Ordinal);
        Assert.DoesNotContain("Pending.GetAwaiter()", found, StringComparer.Ordinal);
        Assert.Equal(2, found.Count(f => string.Equals(f, "DoneAwaiter.GetResult()", StringComparison.Ordinal)));
        Assert.DoesNotContain("StepAwaiter.GetResult()", found, StringComparer.Ordinal);
    }

    // fixed binds GetPinnableReference as a call with no arguments, extension methods included,
    // and a ref readonly return fits the pattern too.
    [Fact]
    public void Fixed_ExtensionGetPinnableReference_IsCollectedAndCalled()
    {
        var compilation = Compile("""
            public sealed class Buffer { }
            public static class BufferExtensions
            {
                private static int value;
                public static ref readonly int GetPinnableReference(this Buffer buffer)
                {
                    Trace.Log += "GetPinnableReference;";
                    return ref value;
                }
            }
            public static unsafe class Use
            {
                public static void Run() { fixed (int* pointer = new Buffer()) { } }
            }
            """ + TraceType, allowUnsafe: true);

        Assert.Equal("GetPinnableReference;", RunAndReadTrace(compilation));
        Assert.Contains("Buffer.GetPinnableReference()", CollectAll(compilation), StringComparer.Ordinal);
    }

    // The compiler rejects a GetPinnableReference that takes parameters or does not return by
    // reference, CS0280, even when it hides a base type's method that fits, so nothing is bound.
    [Theory]
    [InlineData("public ref int GetPinnableReference(int offset = 0) => ref value;")]
    [InlineData("public ref int GetPinnableReference(params int[] offsets) => ref value;")]
    [InlineData("public int GetPinnableReference() => value;")]
    public void Fixed_GetPinnableReferenceThatDoesNotFitThePattern_IsNotCollected(string method)
    {
        var compilation = Compile($$"""
            public class Pinnable
            {
                private int value;
                public ref int GetPinnableReference() => ref value;
            }
            public sealed class Buffer : Pinnable
            {
                private int value;
                {{method}}
            }
            public static unsafe class Use
            {
                public static void Run() { fixed (int* pointer = new Buffer()) { } }
            }
            """, allowErrors: true, allowUnsafe: true);

        Assert.Contains(compilation.GetDiagnostics(), d => string.Equals(d.Id, "CS0280", StringComparison.Ordinal));
        Assert.DoesNotContain(CollectAll(compilation), f => f.Contains("GetPinnableReference", StringComparison.Ordinal));
    }

    // An address, an array and a string are pinned without GetPinnableReference, even when an
    // extension method would apply, or string's own.
    [Fact]
    public void Fixed_AddressArrayAndString_CollectNothing()
    {
        var compilation = Compile("""
            public static class PinExtensions
            {
                private static int value;
                public static ref int GetPinnableReference(this int[] items)
                {
                    Trace.Log += "Array;";
                    return ref value;
                }
            }
            public static unsafe class Use
            {
                private static int field;
                public static void Run()
                {
                    int[] items = [1];
                    fixed (int* address = &field) { }
                    fixed (int* array = items) { }
                    fixed (char* text = "text") { }
                }
            }
            """ + TraceType, allowUnsafe: true);

        Assert.Equal("", RunAndReadTrace(compilation));
        Assert.DoesNotContain(CollectAll(compilation), f => f.Contains("GetPinnableReference", StringComparison.Ordinal));
    }

    [Fact]
    public void ElementAccess_IndexerOfEachForm_IsCollected()
    {
        var found = CollectAll("""
            public sealed class Grid
            {
                public int this[int index] { get => index; set { } }
                public int this[string key] => 0;
                public int Count => 1;
                public Grid Slice(int start, int length) => this;
            }
            public static class Use
            {
                public static void Run(Grid grid, Grid? maybe, int[] array)
                {
                    _ = grid[0];
                    _ = maybe?["key"];
                    _ = new Grid { [1] = 2 };
                    _ = grid[^1];
                    _ = grid[1..];
                    _ = array[0];
                }
            }
            """);

        Assert.Equal(
            ["Grid.this[int]", "Grid.this[string]", "Grid.this[int]", "Grid.this[int]", "Grid.Count", "Grid.Slice(int, int)", "Grid.Count"],
            found.Where(f => f.StartsWith("Grid.", StringComparison.Ordinal)),
            StringComparer.Ordinal);
    }

    // Two interpolated strings added together fill one handler, created once above the addition.
    [Fact]
    public void InterpolatedStringHandler_ConstructorAndAppendCalls_AreCollected()
    {
        var found = CollectAll("""
            [System.Runtime.CompilerServices.InterpolatedStringHandler]
            public ref struct Handler
            {
                public Handler(int literalLength, int formattedCount) { }
                public void AppendLiteral(string value) { }
                public void AppendFormatted<T>(T value) { }
                public void AppendFormatted(string value, int alignment) { }
            }
            public static class Use
            {
                public static void Write(Handler handler) { }
                public static string Run(int count, string name)
                {
                    Write($"count {count}" + $" of {name,5}");
                    return $"plain {count}";
                }
            }
            """);

        Assert.Equal(
            ["Handler.AppendLiteral(string)", "Handler.AppendFormatted<int>(int)", "Handler.Handler(int, int)",
             "Handler.AppendLiteral(string)", "Handler.AppendFormatted(string, int)", "Handler.Handler(int, int)"],
            found);
    }

    // Each element binds Add as collection.Add(element) does, a spread element with a value of its
    // element type. An int spread calls Add(long): a constant 0 would convert to Add(byte) as well.
    [Fact]
    public void CollectionExpression_BindsTheAddEachElementCalls()
    {
        var compilation = Compile("""
            using System.Collections;
            using System.Collections.Generic;
            public sealed class Bag : IEnumerable<object>
            {
                public void Add(object item) => Trace.Log += "object;";
                public void Add(long item) => Trace.Log += "long;";
                public void Add(byte item) => Trace.Log += "byte;";
                public IEnumerator<object> GetEnumerator() => null!;
                IEnumerator IEnumerable.GetEnumerator() => null!;
            }
            public static class Use
            {
                public static void Run()
                {
                    int[] numbers = [3];
                    Bag bag = [.. numbers, "text"];
                }
            }
            """ + TraceType);

        Assert.Equal("long;object;", RunAndReadTrace(compilation));
        var found = CollectAll(compilation);
        Assert.Contains("Bag.Add(long)", found, StringComparer.Ordinal);
        Assert.Contains("Bag.Add(object)", found, StringComparer.Ordinal);
        Assert.DoesNotContain("Bag.Add(byte)", found, StringComparer.Ordinal);
        Assert.Contains("Bag.Bag()", found, StringComparer.Ordinal);
    }

    [Fact]
    public void CollectionExpression_ExtensionAdd_IsCollected()
    {
        var compilation = Compile("""
            using System.Collections;
            using System.Collections.Generic;
            public sealed class Bag : IEnumerable<int>
            {
                public IEnumerator<int> GetEnumerator() => null!;
                IEnumerator IEnumerable.GetEnumerator() => null!;
            }
            public static class BagExtensions
            {
                public static void Add(this Bag bag, int item) => Trace.Log += "Add;";
            }
            public static class Use
            {
                public static void Run() { Bag bag = [1]; }
            }
            """ + TraceType);

        Assert.Equal("Add;", RunAndReadTrace(compilation));
        Assert.Contains("Bag.Add(int)", CollectAll(compilation), StringComparer.Ordinal);
    }

    // An array, a span and an interface target are filled without Add, and a builder type through
    // its create method.
    [Fact]
    public void CollectionExpression_TargetFilledWithoutAdd_CollectsNoAdd()
    {
        var found = CollectAll("""
            using System;
            using System.Collections;
            using System.Collections.Generic;
            using System.Runtime.CompilerServices;
            [CollectionBuilder(typeof(Builder), "Create")]
            public sealed class Built : IEnumerable<int>
            {
                public void Add(int item) { }
                public IEnumerator<int> GetEnumerator() => null!;
                IEnumerator IEnumerable.GetEnumerator() => null!;
            }
            public static class Builder
            {
                public static Built Create(ReadOnlySpan<int> items) => new();
                public static void Add(this int[] items, int item) { }
                public static void Add(this IEnumerable<int> items, int item) { }
            }
            public static class Use
            {
                public static void Run()
                {
                    int[] array = [1];
                    ReadOnlySpan<int> span = [1];
                    IEnumerable<int> sequence = [1];
                    Built built = [1];
                }
            }
            """);

        Assert.Contains("Builder.Create(System.ReadOnlySpan<int>)", found, StringComparer.Ordinal);
        Assert.DoesNotContain(found, f => f.Contains("Add(", StringComparison.Ordinal));
    }

    // Code being edited: a fixed variable with no initializer, one whose initializer has no type,
    // and one over a type with no GetPinnableReference.
    [Fact]
    public void Fixed_WithoutAPinnableInitializer_CollectsNothing()
    {
        var found = CollectAll("""
            public static unsafe class Use
            {
                public static void Run()
                {
                    fixed (int* missing) { }
                    fixed (int* untyped = null) { }
                    fixed (int* unpinnable = new object()) { }
                }
            }
            """, allowErrors: true, allowUnsafe: true);

        Assert.Empty(found);
    }

    // Code being edited: a handler with no AppendFormatted and no constructor the string can call.
    // What still binds is collected, and the invalid calls are not.
    [Fact]
    public void InterpolatedStringHandler_WithMissingMembers_CollectsOnlyWhatBinds()
    {
        var found = CollectAll("""
            [System.Runtime.CompilerServices.InterpolatedStringHandler]
            public ref struct Handler
            {
                public Handler(string unrelated) { }
                public void AppendLiteral(string value) { }
            }
            public static class Use
            {
                public static void Write(Handler handler) { }
                public static void Run(int count) => Write($"count {count}");
            }
            """, allowErrors: true);

        Assert.Equal(["Handler.AppendLiteral(string)"], found, StringComparer.Ordinal);
    }

    // The Add calls are bound at the collection expression, so one outside a method body binds too.
    [Fact]
    public void CollectionExpression_InAFieldInitializerAndAnExpressionBody_BindsAdd()
    {
        var found = CollectAll("""
            using System.Collections;
            using System.Collections.Generic;
            public sealed class Bag : IEnumerable<int>
            {
                public void Add(int item) { }
                public IEnumerator<int> GetEnumerator() => null!;
                IEnumerator IEnumerable.GetEnumerator() => null!;
            }
            public static class Use
            {
                public static Bag Field = [1];
                public static Bag Create() => [2];
            }
            """);

        Assert.Equal(2, found.Count(f => string.Equals(f, "Bag.Add(int)", StringComparison.Ordinal)));
    }

    // With no Add declared in source, as for a framework collection, the Add calls are not bound:
    // no member they could bind is ever reported.
    [Fact]
    public void CollectionExpression_WithNoAddInSource_BindsNoAdd()
    {
        var found = CollectAll("""
            using System.Collections.Generic;
            public static class Use
            {
                public static void Run() { List<int> list = [1]; }
            }
            """);

        Assert.Equal(["System.Collections.Generic.List<int>.List()"], found, StringComparer.Ordinal);
    }

    // Code being edited: a spread over a value that cannot be enumerated binds no Add, and Roslyn
    // names no constructor for the invalid collection expression.
    [Fact]
    public void CollectionExpression_SpreadWithoutAnElementType_CollectsNoAdd()
    {
        var found = CollectAll("""
            using System.Collections;
            using System.Collections.Generic;
            public sealed class Bag : IEnumerable<int>
            {
                public void Add(int item) { }
                public IEnumerator<int> GetEnumerator() => null!;
                IEnumerator IEnumerable.GetEnumerator() => null!;
            }
            public static class Use
            {
                public static void Run() { Bag bag = [.. 5]; }
            }
            """, allowErrors: true);

        Assert.Empty(found);
    }

    private static AwaitExpressionInfo AwaitInfoOfTheCall(Compilation compilation)
    {
        var tree = compilation.SyntaxTrees.Single();
        var awaitExpression = tree.GetRoot().DescendantNodes().OfType<AwaitExpressionSyntax>().Single();
        return compilation.GetSemanticModel(tree).GetAwaitExpressionInfo(awaitExpression);
    }

    private static string? BoundMethodOfTheCall(Compilation compilation)
    {
        var tree = compilation.SyntaxTrees.Single();
        var call = tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>().Single();
        return compilation.GetSemanticModel(tree).GetSymbolInfo(call).Symbol?.ToDisplayString();
    }
}
