using Microsoft.CodeAnalysis;
using RoslynCodeLens.Tools;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests.Tools;

/// <summary>
/// Issues 730 and 731: find_large_classes and find_god_objects give one type the same member and line counts. A
/// property or event counts once, together with its accessors, and the line count of a partial type adds up its parts.
/// </summary>
public class TypeSizeMetricsTests
{
    private const string Settings = """
        namespace Repro
        {
            public class Settings
            {
                private int _scale;
                public int Width { get; set; }
                public int Height { get; set; }
                public event System.EventHandler Changed;
                public void Apply() { }
            }
        }
        """;

    private const string OrderPart1 = """
        namespace Repro
        {
            public partial class Order
            {
                public void A() { }
                public void B() { }
            }
        }
        """;

    private const string OrderPart2 = """
        namespace Repro
        {
            public partial class Order
            {
                public void C() { }
                public void D() { }
                public void E() { }
                public void F() { }
            }
        }
        """;

    [Fact]
    public void GodObjects_CountsAPropertyOrEventOnce()
    {
        var (loaded, resolver) = Load(("Settings.cs", Settings));

        var god = Assert.Single(GodObjects(loaded, resolver), g => g.TypeName == "Repro.Settings");

        Assert.Equal(5, god.MemberCount);
    }

    [Fact]
    public void GodObjects_AndLargeClasses_GiveTheSameMemberCount()
    {
        var (loaded, resolver) = Load(("Settings.cs", Settings));

        var god = Assert.Single(GodObjects(loaded, resolver), g => g.TypeName == "Repro.Settings");
        var large = Assert.Single(LargeClasses(loaded, resolver), c => c.TypeName == "Repro.Settings");

        Assert.Equal(large.MemberCount, god.MemberCount);
    }

    [Fact]
    public void LargeClasses_CountsTheLinesOfEveryPartOfAPartialType()
    {
        var (loaded, resolver) = Load(("Order.cs", OrderPart1), ("Order.More.cs", OrderPart2));

        var large = Assert.Single(LargeClasses(loaded, resolver), c => c.TypeName == "Repro.Order");

        Assert.Equal(6, large.MemberCount);
        Assert.Equal(12, large.LineCount);
    }

    [Fact]
    public void GodObjects_AndLargeClasses_GiveAPartialTypeTheSameLineCount()
    {
        var (loaded, resolver) = Load(("Order.cs", OrderPart1), ("Order.More.cs", OrderPart2));

        var god = Assert.Single(GodObjects(loaded, resolver), g => g.TypeName == "Repro.Order");
        var large = Assert.Single(LargeClasses(loaded, resolver), c => c.TypeName == "Repro.Order");

        Assert.Equal(12, god.LineCount);
        Assert.Equal(god.LineCount, large.LineCount);
    }

    [Fact]
    public void LargeClasses_ReportsAPartialTypeWhosePartsTogetherExceedMaxLines()
    {
        var (loaded, resolver) = Load(("Order.cs", OrderPart1), ("Order.More.cs", OrderPart2));

        var results = FindLargeClassesLogic.Execute(loaded, resolver, null, maxMembers: 10_000, maxLines: 11);

        Assert.Contains(results, c => c.TypeName == "Repro.Order");
    }

    private static IReadOnlyList<RoslynCodeLens.Models.GodObjectInfo> GodObjects(LoadedSolution loaded, SymbolResolver resolver)
        => FindGodObjectsLogic.Execute(
            loaded, resolver, project: null,
            minLines: 1, minMembers: 1, minFields: 0,
            minIncomingNamespaces: 0, minOutgoingNamespaces: 0).Types;

    private static IReadOnlyList<RoslynCodeLens.Models.LargeClassInfo> LargeClasses(LoadedSolution loaded, SymbolResolver resolver)
        => FindLargeClassesLogic.Execute(loaded, resolver, null, maxMembers: 0, maxLines: 10_000);

    private static (LoadedSolution Loaded, SymbolResolver Resolver) Load(params (string Name, string Source)[] files)
    {
        var workspace = RenameTestWorkspace.Create(files);
        var errors = workspace.Loaded.Compilations.Values
            .SelectMany(c => c.GetDiagnostics())
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToList();
        Assert.Empty(errors);
        return workspace;
    }
}
