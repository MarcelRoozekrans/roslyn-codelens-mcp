using RoslynCodeLens.Tools;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests.Tools;

/// <summary>
/// Members that the compiler binds by pattern, with no identifier at the use site: issue 610.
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
    public void MemberBoundOnlyByALanguageConstruct_IsNotReported(string member)
    {
        var (items, _) = FindUnusedSymbolsLogic.Execute(fixture.Loaded, fixture.Resolver, "TestLib", false);

        Assert.DoesNotContain(items, i => string.Equals(i.SymbolName, Ns + member, StringComparison.Ordinal));
    }

    [Fact]
    public void MemberBoundOnlyFromAnotherProject_IsNotReported()
    {
        var (items, _) = FindUnusedSymbolsLogic.Execute(fixture.Loaded, fixture.Resolver, "TestLib", false);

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

    private static int LineOf(string source, string text)
        => source[..source.IndexOf(text, StringComparison.Ordinal)].Count(c => c == '\n') + 1;
}
