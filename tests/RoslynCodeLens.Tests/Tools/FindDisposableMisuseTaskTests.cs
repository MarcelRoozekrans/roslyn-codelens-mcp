using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tools;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests.Tools;

/// <summary>
/// Task implements IDisposable, but a task does not need disposing, so neither a Task local nor a
/// discarded Task is reported, for Task, Task&lt;T&gt; and types deriving from Task alike. Cases live
/// in <c>Fixtures/TestSolution/DisposableFixture/TaskLocals.cs</c>.
/// </summary>
[Collection("TestSolution")]
public class FindDisposableMisuseTaskTests
{
    private readonly LoadedSolution _loaded;
    private readonly SymbolResolver _resolver;

    public FindDisposableMisuseTaskTests(TestSolutionFixture fixture)
    {
        _loaded = fixture.Loaded;
        _resolver = fixture.Resolver;
    }

    [Theory]
    [InlineData("TaskLocals.TaskLocal")]
    [InlineData("TaskLocals.GenericTaskLocal")]
    [InlineData("TaskLocals.TaskLocalsAwaitedTogether")]
    [InlineData("TaskLocals.DiscardedContinuation")]
    [InlineData("TaskLocals.DerivedTaskLocal")]
    [InlineData("TaskLocals.DiscardedDerivedTask")]
    [InlineData("TaskLocals.ValueTaskLocal")]
    [InlineData("TaskLocals.ConstrainedTaskLocal")]
    [InlineData("TaskLocals.DiscardedConstrainedTask")]
    [InlineData("TaskLocals.IndirectlyConstrainedTaskLocal")]
    [InlineData("TaskLocals.DiscardedIndirectlyConstrainedTask")]
    [InlineData("TaskLocals.TaskAndDisposableConstrainedLocal")]
    [InlineData("TaskLocals.IndirectlyTaskAndAsyncDisposableConstrainedLocal")]
    [InlineData("TaskLocals.DiscardedTaskAndDisposableConstrained")]
    public void Task_IsNotReported(string method)
    {
        Assert.Empty(HitsIn(method));
    }

    [Fact]
    public void DisposableLocalBesideTask_IsStillReported()
    {
        var hit = Assert.Single(HitsIn("TaskLocals.StreamLocalBesideTask"));

        Assert.Equal(DisposableMisusePattern.DisposableNotDisposed, hit.Pattern);
        Assert.Equal("stream = new MemoryStream()", hit.Snippet);
    }

    [Fact]
    public void DiscardedDisposableBesideTask_IsStillReported()
    {
        var hit = Assert.Single(HitsIn("TaskLocals.DiscardedStreamBesideTask"));

        Assert.Equal(DisposableMisusePattern.DisposableDiscarded, hit.Pattern);
        Assert.Equal("new MemoryStream()", hit.Snippet);
    }

    private List<DisposableMisuseViolation> HitsIn(string method)
        => FindDisposableMisuseLogic.Execute(_loaded, _resolver).Violations
            .Where(v => string.Equals(v.ContainingMethod, method, StringComparison.Ordinal))
            .ToList();
}
