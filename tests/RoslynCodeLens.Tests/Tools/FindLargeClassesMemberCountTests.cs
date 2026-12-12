using Microsoft.CodeAnalysis;
using RoslynCodeLens.Tools;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests.Tools;

/// <summary>
/// Issue 722: a member is counted once as declared, so the accessors of a property, indexer or event
/// don't count on their own, and a type is reported only when it exceeds a threshold.
/// </summary>
public class FindLargeClassesMemberCountTests
{
    private const string Source = """
        namespace Repro
        {
            public sealed class Dto
            {
                public int Id { get; set; }
                public long Qty { get; set; }
                public decimal Balance { get; set; }
                public double Score { get; set; }
                public string Name { get; set; }
                public string Tags { get; set; }
                public System.DateTime CreatedUtc { get; set; }
            }

            public class GetOnly { public int Value { get; } }
            public class InitOnly { public int Value { get; init; } }
            public class ExpressionBodied { public int Value => 1; }
            public class ExplicitAccessors { private int _value; public int Value { get => _value; set => _value = value; } }
            public class Indexer { public int this[int i] { get => i; set { } } }
            public class FieldLikeEvent { public event System.EventHandler Changed; }
            public class CustomEvent { public event System.EventHandler Changed { add { } remove { } } }
            public partial class PartialProperty { public partial int Value { get; set; } }
            public partial class PartialProperty { public partial int Value { get => 1; set { } } }

            public struct Money
            {
                public static Money operator +(Money a, Money b) => a;
                public static implicit operator decimal(Money m) => 0;
            }

            public class Fields { public int A, B; }
            public class MethodAndConstructor { public MethodAndConstructor() { } public void Run() { } }
            public class Outer { public class Inner { } }
            public record Point(int X, int Y);

            // C# 14: the block is no member of its own, and the tool never reports it on its own, so its members count here.
            public static class IntExtensions
            {
                extension(int value)
                {
                    public int Doubled => value * 2;
                    public int Tripled() => value * 3;
                    public static int Zero => 0;
                }

                public static int Halved(this int value) => value / 2;
            }
        }
        """;

    [Theory]
    [InlineData("Repro.Dto", 7)]
    [InlineData("Repro.GetOnly", 1)]
    [InlineData("Repro.InitOnly", 1)]
    [InlineData("Repro.ExpressionBodied", 1)]
    [InlineData("Repro.ExplicitAccessors", 2)]
    [InlineData("Repro.Indexer", 1)]
    [InlineData("Repro.FieldLikeEvent", 1)]
    [InlineData("Repro.CustomEvent", 1)]
    [InlineData("Repro.PartialProperty", 1)]
    [InlineData("Repro.Money", 2)]
    [InlineData("Repro.Fields", 2)]
    [InlineData("Repro.MethodAndConstructor", 2)]
    [InlineData("Repro.Outer", 1)]
    [InlineData("Repro.Point", 3)]
    [InlineData("Repro.IntExtensions", 4)]
    public void Members_AreCountedOnceAsDeclared(string type, int expected)
    {
        var (loaded, resolver) = Load(Source);

        var all = FindLargeClassesLogic.Execute(loaded, resolver, null, maxMembers: 0, maxLines: 10_000);

        Assert.Equal(expected, Assert.Single(all, c => c.TypeName == type).MemberCount);
    }

    [Fact]
    public void SevenAutoProperties_AreNotALargeClassWithTheDefaults()
    {
        var (loaded, resolver) = Load(Source);

        var results = FindLargeClassesLogic.Execute(loaded, resolver, null, maxMembers: 20, maxLines: 500);

        Assert.DoesNotContain(results, c => c.TypeName == "Repro.Dto");
    }

    // Dto has 7 members and 10 lines.
    [Theory]
    [InlineData(7, 10_000, false)]
    [InlineData(6, 10_000, true)]
    [InlineData(10_000, 10, false)]
    [InlineData(10_000, 9, true)]
    public void A_TypeIsReportedOnlyWhenItExceedsAThreshold(int maxMembers, int maxLines, bool reported)
    {
        var (loaded, resolver) = Load(Source);

        var results = FindLargeClassesLogic.Execute(loaded, resolver, null, maxMembers, maxLines);

        Assert.Equal(reported, results.Any(c => c.TypeName == "Repro.Dto"));
    }

    private static (LoadedSolution Loaded, SymbolResolver Resolver) Load(string source)
    {
        var workspace = RenameTestWorkspace.Create(("Shapes.cs", source));
        var errors = workspace.Loaded.Compilations.Values
            .SelectMany(c => c.GetDiagnostics())
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToList();
        Assert.Empty(errors);
        return workspace;
    }
}
