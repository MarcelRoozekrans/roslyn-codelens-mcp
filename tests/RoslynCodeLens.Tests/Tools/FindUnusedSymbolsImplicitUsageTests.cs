using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoslynCodeLens.Tools;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests.Tools;

/// <summary>
/// Members that the compiler binds by pattern, with no identifier at the use site: issues 610 and 633.
/// The fixture is TestLib/ImplicitUsageSamples.cs.
/// </summary>
[Collection("TestSolution")]
public class FindUnusedSymbolsImplicitUsageTests(TestSolutionFixture fixture)
{
    private const string Ns = "TestLib.ImplicitUsage.";

    [Theory]
    // foreach
    [InlineData("PatternItems.GetEnumerator")]
    [InlineData("PatternEnumerator.Current")]
    [InlineData("PatternEnumerator.MoveNext")]
    [InlineData("RefItems.GetEnumerator")]
    [InlineData("RefEnumerator.Current")]
    [InlineData("RefEnumerator.MoveNext")]
    [InlineData("RefEnumerator.Dispose")]
    [InlineData("GenericItems<T>.GetEnumerator")]
    [InlineData("GenericItems<T>.Enumerator.Current")]
    [InlineData("GenericItems<T>.Enumerator.MoveNext")]
    [InlineData("ItemsBase.GetEnumerator")]
    [InlineData("CountdownEnumerator.Current")]
    [InlineData("CountdownEnumerator.MoveNext")]
    // await foreach
    [InlineData("AsyncItems.GetAsyncEnumerator")]
    [InlineData("AsyncItemsEnumerator.Current")]
    [InlineData("AsyncItemsEnumerator.MoveNextAsync")]
    [InlineData("AsyncItemsEnumerator.DisposeAsync")]
    // await
    [InlineData("CustomAwaitable.GetAwaiter")]
    [InlineData("CustomAwaiter.IsCompleted")]
    [InlineData("CustomAwaiter.GetResult")]
    // using and await using
    [InlineData("PooledBuffer.Dispose")]
    [InlineData("AsyncResource.DisposeAsync")]
    [InlineData("AsyncScopeBase.DisposeAsync")]
    [InlineData("Session.Dispose")]
    // deconstruction
    [InlineData("Pair.Deconstruct")]
    [InlineData("Coordinates.Deconstruct")]
    [InlineData("Segment.Deconstruct")]
    [InlineData("Point.Deconstruct")]
    [InlineData("Entry.Deconstruct")]
    [InlineData("Shape.Deconstruct")]
    // collection initializer
    [InlineData("Bag.Add")]
    // LINQ query syntax
    [InlineData("Query<T>.Cast")]
    [InlineData("Query<T>.SelectMany")]
    [InlineData("Query<T>.Join")]
    [InlineData("Query<T>.Select")]
    [InlineData("Query<T>.Where")]
    [InlineData("Query<T>.OrderBy")]
    [InlineData("Query<T>.ThenByDescending")]
    [InlineData("Query<T>.GroupBy")]
    // fixed
    [InlineData("PinnableBuffer.GetPinnableReference")]
    // indexers, and the Length, Count and Slice of an index or range
    [InlineData("Row.this[]")]
    [InlineData("Table.this[]")]
    [InlineData("Labels.this[]")]
    [InlineData("Ring.this[]")]
    [InlineData("Ring.Length")]
    [InlineData("Ribbon.Slice")]
    [InlineData("Ribbon.Count")]
    // interpolated string handler
    [InlineData("TraceHandler.AppendLiteral")]
    [InlineData("TraceHandler.AppendFormatted")]
    // collection expressions
    [InlineData("Shelf.Add")]
    [InlineData("StackBuilder.Create")]
    public void MemberBoundOnlyByALanguageConstruct_IsNotReported(string member)
    {
        var (items, _) = FindUnusedSymbolsLogic.Execute(fixture.Loaded, fixture.Resolver, "TestLib", false);

        Assert.DoesNotContain(items, i => string.Equals(i.SymbolName, Ns + member, StringComparison.Ordinal));
    }

    // A load that drops TestLib2's reference to TestLib would pass the last assertion alone: the
    // loop would bind nothing, CrossProjectItems would be reported as an unused type, and the
    // members of an unused type are not listed. So the test first checks that the loop binds the
    // GetEnumerator of TestLib, and that the type is not reported either.
    [Fact]
    public void MemberBoundOnlyFromAnotherProject_IsNotReported()
    {
        var testLib2 = fixture.Loaded.Solution.Projects.Single(p => string.Equals(p.Name, "TestLib2", StringComparison.Ordinal));
        var compilation = fixture.Loaded.Compilations[testLib2.Id];
        var tree = compilation.SyntaxTrees.Single(t => t.FilePath.EndsWith("ImplicitUsageCrossProject.cs", StringComparison.Ordinal));
        var loop = tree.GetRoot().DescendantNodes().OfType<ForEachStatementSyntax>().Single();
        var getEnumerator = compilation.GetSemanticModel(tree).GetForEachStatementInfo(loop).GetEnumeratorMethod;
        Assert.NotNull(getEnumerator);
        Assert.Equal(Ns + "CrossProjectItems.GetEnumerator()", getEnumerator.ToDisplayString());
        Assert.Equal("TestLib", getEnumerator.ContainingAssembly.Name);

        var (items, _) = FindUnusedSymbolsLogic.Execute(fixture.Loaded, fixture.Resolver, "TestLib", false);

        Assert.DoesNotContain(items, i => string.Equals(i.SymbolName, Ns + "CrossProjectItems", StringComparison.Ordinal));
        Assert.DoesNotContain(items, i => string.Equals(
            i.SymbolName, Ns + "CrossProjectItems.GetEnumerator", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("PatternItems.NeverUsed")]
    [InlineData("CustomAwaitable.NeverUsed")]
    [InlineData("AsyncResource.NeverUsed")]
    [InlineData("Pair.NeverUsed")]
    [InlineData("Bag.NeverUsed")]
    [InlineData("Query<T>.NeverUsed")]
    [InlineData("PinnableBuffer.NeverUsed")]
    [InlineData("Row.NeverUsed")]
    [InlineData("TraceHandler.NeverUsed")]
    [InlineData("Shelf.NeverUsed")]
    [InlineData("StackBuilder.NeverUsed")]
    public void MemberNothingUses_IsStillReported(string member)
    {
        var (items, _) = FindUnusedSymbolsLogic.Execute(fixture.Loaded, fixture.Resolver, "TestLib", false);

        Assert.Contains(items, i => string.Equals(i.SymbolName, Ns + member, StringComparison.Ordinal));
    }

    // A generated document's implicit uses of members it declares itself are not usage, exactly like
    // its named uses: see the doc comment on CollectReferencedSymbols. Its implicit uses of
    // hand-written members are.
    [Fact]
    public void GeneratedFile_ImplicitSelfReference_IsNotCountedButUseOfHandWrittenCodeIs()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(
            ("/src/Items.cs", """
                namespace Demo;
                public struct Enumerator { public int Current => 0; public bool MoveNext() => false; }
                public class HandWrittenItems { public Enumerator GetEnumerator() => default; }
                public class Holder { public GeneratedItems? Generated; }
                """),
            ("/src/obj/Items.g.cs", """
                namespace Demo;
                public class GeneratedItems { public Enumerator GetEnumerator() => default; }
                public static class GeneratedUse
                {
                    public static void Run()
                    {
                        foreach (var item in new GeneratedItems()) { }
                        foreach (var item in new HandWrittenItems()) { }
                    }
                }
                """));

        var (items, _) = FindUnusedSymbolsLogic.Execute(loaded, resolver, null, false);

        Assert.Contains(items, i => string.Equals(i.SymbolName, "Demo.GeneratedItems.GetEnumerator", StringComparison.Ordinal));
        Assert.DoesNotContain(items, i => string.Equals(i.SymbolName, "Demo.HandWrittenItems.GetEnumerator", StringComparison.Ordinal));
        Assert.DoesNotContain(items, i => string.Equals(i.SymbolName, "Demo.Enumerator.Current", StringComparison.Ordinal));
    }

    // The disposal members Roslyn names by interface, or not at all: an enumerator that implements
    // IDisposable, a Resource? resource, and a DisposeAsync of a derived type that overload
    // resolution prefers to the base type's parameterless one.
    [Fact]
    public void DisposalMethodTheCompilerResolves_IsNotReported_AndTheOneItPassesOverIs()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("/src/Disposal.cs", """
            using System;
            using System.Threading.Tasks;
            namespace Demo;
            public sealed class Feed
            {
                public Enumerator GetEnumerator() => new();
                public struct Enumerator : IDisposable
                {
                    public int Current => 0;
                    public bool MoveNext() => false;
                    public void Dispose() { }
                }
            }
            public struct Handle : IDisposable { public void Dispose() { } }
            public class ScopeBase { public ValueTask DisposeAsync() => default; }
            public sealed class Scope : ScopeBase { public ValueTask DisposeAsync(int timeout = 0) => default; }
            public static class Use
            {
                public static async Task Run()
                {
                    foreach (var item in new Feed()) { }
                    using (Handle? handle = new Handle()) { }
                    await using var scope = new Scope();
                }
            }
            """));

        var (items, _) = FindUnusedSymbolsLogic.Execute(loaded, resolver, null, false);
        var names = items.Select(i => i.SymbolName).ToList();

        Assert.DoesNotContain("Demo.Feed.Enumerator.Dispose", names, StringComparer.Ordinal);
        Assert.DoesNotContain("Demo.Handle.Dispose", names, StringComparer.Ordinal);
        Assert.DoesNotContain("Demo.Scope.DisposeAsync", names, StringComparer.Ordinal);
        Assert.Contains("Demo.ScopeBase.DisposeAsync", names, StringComparer.Ordinal);
    }

    // OverloadResolutionPriority decides which DisposeAsync an await using calls. The overloads
    // share a name, so they are told apart by line.
    [Fact]
    public void DisposeAsyncThePriorityPicks_IsNotReported_AndTheParameterlessOneIs()
    {
        const string source = """
            using System.Runtime.CompilerServices;
            using System.Threading.Tasks;
            namespace Demo;
            public sealed class Resource
            {
                public ValueTask DisposeAsync() => default;
                [OverloadResolutionPriority(1)]
                public ValueTask DisposeAsync(int timeout = 0) => default;
            }
            public static class Use
            {
                public static async Task Run() { await using var resource = new Resource(); }
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(("/src/Priority.cs", source));

        var (items, _) = FindUnusedSymbolsLogic.Execute(loaded, resolver, null, false);
        var lines = items
            .Where(i => string.Equals(i.SymbolName, "Demo.Resource.DisposeAsync", StringComparison.Ordinal))
            .Select(i => i.Line)
            .ToList();

        Assert.Equal([LineOf(source, "DisposeAsync() =>")], lines);
    }

    // A member of a generic type that a construct binds is the constructed member, such as
    // Resource<int>.DisposeAsync(int). SymbolSignatureComparer ignores the containing type's type
    // arguments and IsStatic, so that member also matched an unused static overload declared with
    // the substituted signature, Resource<T>.DisposeAsync(int), and hid it. The overloads share a
    // name, so they are told apart by line: only the static one, marked "UNUSED", is reported.
    // Members without parameters cannot collide, and a sync foreach binds no instance
    // GetEnumerator with parameters, CS1579, so for it the case is the enumerator's Dispose.
    [Theory]
    [InlineData(
        "AwaitUsing",
        """
        public sealed class Holder<T>
        {
            public ValueTask DisposeAsync(T timeout = default) => default;
            public static ValueTask DisposeAsync(int timeout) => default; // UNUSED
        }
        """,
        "public static async Task Run() { await using var holder = new Holder<int>(); }",
        "DisposeAsync")]
    [InlineData(
        "UsingRefStruct",
        """
        public ref struct Holder<T>
        {
            public void Dispose(T timeout = default) { }
            public static void Dispose(int timeout) { } // UNUSED
        }
        """,
        "public static void Run() { using var holder = new Holder<int>(); }",
        "Dispose")]
    [InlineData(
        "ForeachDispose",
        """
        public sealed class Items { public Holder<int> GetEnumerator() => default; }
        public ref struct Holder<T>
        {
            public int Current => 0;
            public bool MoveNext() => false;
            public void Dispose(T timeout = default) { }
            public static void Dispose(int timeout) { } // UNUSED
        }
        """,
        "public static void Run() { foreach (var item in new Items()) { } }",
        "Dispose")]
    [InlineData(
        "AwaitForeach",
        """
        public sealed class Holder<T>
        {
            public Enumerator GetAsyncEnumerator(T start = default) => new();
            public static Enumerator GetAsyncEnumerator(int start) => new(); // UNUSED
        }
        public sealed class Enumerator
        {
            public int Current => 0;
            public ValueTask<bool> MoveNextAsync() => default;
        }
        """,
        "public static async Task Run() { await foreach (var item in new Holder<int>()) { } }",
        "GetAsyncEnumerator")]
    [InlineData(
        "Deconstruction",
        """
        public sealed class Holder<T>
        {
            public void Deconstruct(out T first, out T second) => (first, second) = (default, default);
            public static void Deconstruct(out int first, out int second) => (first, second) = (0, 0); // UNUSED
        }
        """,
        "public static void Run() { var (first, second) = new Holder<int>(); }",
        "Deconstruct")]
    [InlineData(
        "PositionalPattern",
        """
        public sealed class Holder<T>
        {
            public void Deconstruct(out T first, out T second) => (first, second) = (default, default);
            public static void Deconstruct(out int first, out int second) => (first, second) = (0, 0); // UNUSED
        }
        """,
        "public static bool Run(object value) => value is Holder<int>(1, _);",
        "Deconstruct")]
    [InlineData(
        "CollectionInitializer",
        """
        public sealed class Holder<T> : System.Collections.IEnumerable
        {
            public void Add(T item) { }
            public static void Add(int item) { } // UNUSED
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => null;
        }
        """,
        "public static object Run() => new Holder<int> { 1 };",
        "Add")]
    [InlineData(
        "CollectionExpression",
        """
        public sealed class Holder<T> : System.Collections.IEnumerable
        {
            public void Add(T item) { }
            public static void Add(int item) { } // UNUSED
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => null;
        }
        """,
        "public static object Run() { Holder<int> holder = [1]; return holder; }",
        "Add")]
    [InlineData(
        "InterpolatedStringHandler",
        """
        [System.Runtime.CompilerServices.InterpolatedStringHandler]
        public ref struct Holder<T>
        {
            public Holder(int literalLength, int formattedCount) { }
            public void AppendLiteral(string value) { }
            public void AppendFormatted(T value) { }
            public static void AppendFormatted(int value) { } // UNUSED
        }
        """,
        "public static void Write(Holder<int> holder) { } public static void Run() => Write($\"count {1}\");",
        "AppendFormatted")]
    [InlineData(
        "QueryWhere",
        """
        public sealed class Holder<T>
        {
            public Holder<T> Where(Func<T, bool> predicate) => this;
            public static Holder<T> Where(Func<int, bool> predicate) => null; // UNUSED
        }
        """,
        "public static object Run() => from item in new Holder<int>() where item > 0 select item;",
        "Where")]
    public void StaticOverloadWithTheSignatureOfAConstructedImplicitMember_IsStillReported(
        string construct, string types, string run, string member)
    {
        var source = $$"""
            using System;
            using System.Threading.Tasks;
            namespace Demo;
            {{types}}
            public static class Use
            {
                {{run}}
            }
            """;
        var (loaded, resolver) = RenameTestWorkspace.Create(($"/src/{construct}.cs", source));
        Assert.Empty(loaded.Compilations.Values.Single().GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error));

        var (items, _) = FindUnusedSymbolsLogic.Execute(loaded, resolver, null, false);
        var lines = items
            .Where(i => string.Equals(i.SymbolName, "Demo.Holder<T>." + member, StringComparison.Ordinal))
            .Select(i => i.Line)
            .ToList();

        Assert.Equal([LineOf(source, "// UNUSED")], lines);
    }

    private static int LineOf(string source, string text)
        => source[..source.IndexOf(text, StringComparison.Ordinal)].Count(c => c == '\n') + 1;
}
