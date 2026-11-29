using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tools;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests.Tools;

/// <summary>
/// A value whose type is a type parameter is disposable when one of its constraint types is,
/// followed through constraints that are themselves type parameters. Cases live in
/// <c>Fixtures/TestSolution/DisposableFixture/TypeParameters.cs</c>.
/// </summary>
[Collection("TestSolution")]
public class FindDisposableMisuseTypeParameterTests
{
    private readonly LoadedSolution _loaded;
    private readonly SymbolResolver _resolver;

    public FindDisposableMisuseTypeParameterTests(TestSolutionFixture fixture)
    {
        _loaded = fixture.Loaded;
        _resolver = fixture.Resolver;
    }

    [Theory]
    [InlineData("TypeParameters.ConstrainedLocal", "resource = create()")]
    [InlineData("TypeParameters.AsyncDisposableConstrainedLocal", "resource = create()")]
    [InlineData("TypeParameters.ClassConstrainedLocal", "stream = create()")]
    [InlineData("TypeParameters.DerivedInterfaceConstrainedLocal", "resource = create()")]
    [InlineData("TypeParameters.ReferenceTypeConstrainedLocal", "resource = create()")]
    [InlineData("TypeParameters.ValueTypeConstrainedLocal", "resource = create()")]
    [InlineData("TypeParameters.NullableAnnotatedLocal", "resource = create()")]
    [InlineData("TypeParameters.IndirectlyConstrainedLocal", "resource = create()")]
    [InlineData("TypeParameters.RefStructAllowedLocal", "resource = create()")]
    [InlineData("TypeParameters.NewConstrainedLocal", "resource = new T()")]
    [InlineData("TypeParameters.StreamLocalInGenericMethod", "stream = new MemoryStream()")]
    [InlineData("Pool.Rent", "item = create()")]
    [InlineData("Pool.RentDerived", "item = create()")]
    [InlineData("OverridingFactory.Make", "made = create()")]
    [InlineData("ExplicitMaker.DisposableFixture.IMaker.Make", "made = create()")]
    public void LocalOfDisposableType_IsReported(string method, string snippet)
    {
        var hit = Assert.Single(HitsIn(method));

        Assert.Equal(DisposableMisusePattern.DisposableNotDisposed, hit.Pattern);
        Assert.Equal(snippet, hit.Snippet);
    }

    [Theory]
    [InlineData("TypeParameters.DiscardedConstrained", "create()")]
    [InlineData("TypeParameters.DiscardedNewConstrained", "new T()")]
    public void DiscardedValueOfDisposableType_IsReported(string method, string snippet)
    {
        var hit = Assert.Single(HitsIn(method));

        Assert.Equal(DisposableMisusePattern.DisposableDiscarded, hit.Pattern);
        Assert.Equal(snippet, hit.Snippet);
    }

    [Theory]
    [InlineData("TypeParameters.UnconstrainedLocal")]
    [InlineData("TypeParameters.DiscardedUnconstrained")]
    [InlineData("TypeParameters.ReferenceTypeOnlyLocal")]
    [InlineData("TypeParameters.OtherInterfaceConstrainedLocal")]
    [InlineData("TypeParameters.NewOnlyLocal")]
    [InlineData("TypeParameters.ConstrainedDisposedByUsing")]
    [InlineData("TypeParameters.ConstrainedReturned")]
    public void NotDisposableOrDisposed_IsNotReported(string method)
    {
        Assert.Empty(HitsIn(method));
    }

    // Cyclic constraints do not compile, CS0454. The compiler drops only the constraints that
    // close the cycle, so the walk ends, and a disposable constraint beside the cycle still counts.
    [Fact]
    public void CyclicConstraints_EndTheWalk()
    {
        const string source = """
            namespace Demo;
            public class Cyclic
            {
                public void DisposableCycle<T, U>(System.Func<T> create)
                    where T : U, System.IDisposable where U : T
                {
                    var value = create();
                }

                public void PlainCycle<T, U>(System.Func<T> create) where T : U where U : T
                {
                    var value = create();
                }
            }
            """;
        var (loaded, resolver) = UnreferencedProjectWorkspace.Create(@"C:\sln\Cyclic.cs", source);

        var result = FindDisposableMisuseLogic.Execute(loaded, resolver);

        var violation = Assert.Single(result.Violations);
        Assert.Equal("Cyclic.DisposableCycle", violation.ContainingMethod);
        Assert.Equal(DisposableMisusePattern.DisposableNotDisposed, violation.Pattern);
    }

    private List<DisposableMisuseViolation> HitsIn(string method)
        => FindDisposableMisuseLogic.Execute(_loaded, _resolver).Violations
            .Where(v => string.Equals(v.ContainingMethod, method, StringComparison.Ordinal))
            .ToList();
}
