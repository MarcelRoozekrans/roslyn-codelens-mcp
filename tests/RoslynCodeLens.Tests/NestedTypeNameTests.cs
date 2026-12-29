using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tests.Fixtures;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests;

/// <summary>
/// The tools take a member of a nested type by its containing types, <c>Outer.Inner.Go</c>, and not only by its simple or
/// its full name (#821).
/// </summary>
public class NestedTypeNameTests
{
    private readonly LoadedSolution _loaded;
    private readonly SymbolResolver _resolver;
    private readonly MetadataSymbolResolver _metadata;

    public NestedTypeNameTests()
    {
        (_loaded, _resolver) = RenameTestWorkspace.Create(("Outer.cs", """
            namespace N
            {
                public class Outer
                {
                    public class Inner
                    {
                        public Inner(int value) { }
                        public event System.Action? Changed;
                        public virtual void Go() { }
                    }
                }
                public class Derived : Outer.Inner
                {
                    public Derived() : base(1) { }
                    public override void Go() { }
                }
                public class User
                {
                    public void Use()
                    {
                        var inner = new Outer.Inner(1);
                        inner.Changed += Use;
                        inner.Go();
                    }
                    public System.Environment.SpecialFolder Folder() => System.Environment.SpecialFolder.Desktop;
                }
            }
            """));
        _metadata = new MetadataSymbolResolver(_loaded, _resolver);
    }

    [Theory]
    [InlineData("Outer.Inner")]
    [InlineData("Outer.Inner.Go")]
    [InlineData("Outer.Inner.Inner")]
    [InlineData("Outer.Inner.Changed")]
    [InlineData("Environment.SpecialFolder.Desktop")]
    public void FindReferences_GivesThoseOfTheFullName(string name)
    {
        var byFullName = FindReferencesLogic.Execute(_loaded, _resolver, _metadata, FullName(name));
        var result = FindReferencesLogic.Execute(_loaded, _resolver, _metadata, name);

        Assert.True(result.Found);
        Assert.NotEmpty(result.References);
        Assert.Equal(byFullName.References, result.References);
    }

    [Theory]
    [InlineData("Outer.Inner.Go")]
    [InlineData("Outer.Inner.Inner")]
    [InlineData("Outer.Inner.Inner(int)")]
    public void FindCallers_GivesThoseOfTheFullName(string name)
    {
        var byFullName = FindCallersLogic.Execute(_loaded, _resolver, _metadata, FullName(name));
        var result = FindCallersLogic.Execute(_loaded, _resolver, _metadata, name);

        Assert.True(result.Found);
        Assert.NotEmpty(result.Callers);
        Assert.Equal(byFullName.Callers, result.Callers);
    }

    [Theory]
    [InlineData("Outer.Inner")]
    [InlineData("Outer.Inner.Go")]
    public void FindImplementations_GivesThoseOfTheFullName(string name)
    {
        var result = FindImplementationsLogic.Execute(_loaded, _resolver, _metadata, name);

        Assert.StartsWith("N.Derived", Assert.Single(result.Implementations).FullName, StringComparison.Ordinal);
    }

    [Fact]
    public void FindEventSubscribers_FindsTheSubscription()
        => Assert.Single(FindEventSubscribersLogic.Execute(_loaded, _resolver, _metadata, "Outer.Inner.Changed"));

    [Theory]
    [InlineData("Outer.Inner.Go")]
    [InlineData("Outer.Inner.Inner")]
    public void GetOverloads_FindsTheType(string name)
        => Assert.Equal("N.Outer.Inner", GetOverloadsLogic.Execute(_resolver, _metadata, name).ContainingType);

    [Theory]
    [InlineData("Outer.Inner.Go")]
    [InlineData("Outer.Inner.Inner")]
    public void GetMethodSource_FindsTheMember(string name)
        => Assert.Equal("ok", Assert.Single(GetMethodSourceLogic.Execute(_resolver, _metadata, [name])).Status);

    [Fact]
    public void GetTypeHierarchy_FindsTheType()
        => Assert.Equal("N.Derived", Assert.Single(GetTypeHierarchyLogic.Execute(_resolver, _metadata, "Outer.Inner").Derived).FullName);

    private static string FullName(string name)
        => (name.StartsWith("Environment", StringComparison.Ordinal) ? "System." : "N.") + name;
}
