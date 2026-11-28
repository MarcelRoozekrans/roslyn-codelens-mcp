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
}
