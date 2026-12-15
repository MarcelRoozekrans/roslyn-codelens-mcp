using Microsoft.CodeAnalysis;
using RoslynCodeLens.Models;
using RoslynCodeLens.Tools;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests.Tools;

/// <summary>
/// Issue 723: a call on a receiver whose type declares an override binds to the override, so the member it overrides
/// counts as referenced through it, at any depth of the override chain.
/// </summary>
public class FindUnusedSymbolsOverrideTests
{
    private const string Source = """
        namespace Repro
        {
            public abstract class Shape { public abstract double Area(); }
            public sealed class Square : Shape { public override double Area() => 1; }

            public abstract class Rule<T> { public abstract int Pick(T item); }
            public sealed class LengthRule : Rule<string> { public override int Pick(string item) => item.Length; }

            public abstract class Store<T> { public abstract T Load(); }
            public class CachedStore<T> : Store<T> { public override T Load() => default; }

            public abstract class Factory { public abstract T Create<T>(); public abstract T Read<T>(string key); }
            public sealed class NewFactory : Factory
            {
                public override T Create<T>() => default;
                public override T Read<T>(string key) => default;
            }

            public class Widget { public virtual int Size() => 0; }
            public sealed class BigWidget : Widget { public override int Size() => 9; }

            public class Animal { public virtual string Sound() => ""; }
            public class Dog : Animal { public override string Sound() => "woof"; }
            public sealed class Puppy : Dog { public sealed override string Sound() => "yip"; }

            public abstract class Named { public abstract string Name { get; } }
            public sealed class Person : Named { public override string Name => "p"; }

            public class Setting { public virtual int Level { get; set; } }
            public sealed class FixedSetting : Setting { public override int Level => 1; }

            public abstract class Grid { public abstract int this[int i] { get; } }
            public sealed class Ones : Grid { public override int this[int i] => 1; }

            public class Source { public virtual event System.EventHandler Changed; }
            public sealed class FileSource : Source { public override event System.EventHandler Changed; }

            public abstract class Control { public abstract int Value(); }
            public sealed class ControlImpl : Control { public override int Value() => 3; }

            public class Plain { public virtual int Count() => 0; }
            public sealed class Hider : Plain { public new int Count() => 1; }

            public abstract class Unused { public abstract int Never(); }
            public sealed class UnusedImpl : Unused { public override int Never() => 0; }

            public static class Use
            {
                public static double AreaOfSquare() => new Square().Area();
                public static int PickLength() => new LengthRule().Pick("abc");
                public static int LoadCached() => new CachedStore<int>().Load();
                public static int Made() => new NewFactory().Create<int>() + new NewFactory().Read<int>("k");
                public static int WidgetSize() => new BigWidget().Size();
                public static string PuppySound() => new Puppy().Sound();
                public static string PersonName() => new Person().Name;
                public static void SetLevel() { var s = new FixedSetting(); s.Level = 2; }
                public static int First() => new Ones()[0];
                public static void Watch() => new FileSource().Changed += (_, _) => { };
                public static int ThroughBase() { Control c = new ControlImpl(); return c.Value(); }
                public static int Hidden() => new Hider().Count();
                public static Unused Make() => new UnusedImpl();
            }
        }
        """;

    [Theory]
    [InlineData("Repro.Shape.Area")]
    [InlineData("Repro.Rule<T>.Pick")]
    [InlineData("Repro.Store<T>.Load")]
    [InlineData("Repro.Factory.Create")]
    [InlineData("Repro.Factory.Read")]
    [InlineData("Repro.Widget.Size")]
    [InlineData("Repro.Animal.Sound")]
    [InlineData("Repro.Named.Name")]
    [InlineData("Repro.Setting.Level")]
    [InlineData("Repro.Grid.this[]")]
    [InlineData("Repro.Source.Changed")]
    [InlineData("Repro.Control.Value")]
    public void MemberUsedThroughAnOverride_IsNotReported(string member)
    {
        var items = Run(RenameTestWorkspace.Create(("Shapes.cs", Source)));

        Assert.DoesNotContain(items, i => i.SymbolName == member);
    }

    // A member hidden with `new` is not overridden, and an override nobody uses does not use what it overrides.
    [Theory]
    [InlineData("Repro.Plain.Count")]
    [InlineData("Repro.Unused.Never")]
    public void MemberNotUsedThroughAnOverride_IsStillReported(string member)
    {
        var items = Run(RenameTestWorkspace.Create(("Shapes.cs", Source)));

        Assert.Contains(items, i => i.SymbolName == member);
    }

    [Fact]
    public void BaseInAnotherProject_IsNotReported()
    {
        var items = Run(RenameTestWorkspace.Create(
            ("Lib", [("Lib/Shape.cs", "namespace Lib { public abstract class Shape { public abstract double Area(); } }")]),
            ("App", [("App/Square.cs", """
                namespace App
                {
                    public sealed class Square : Lib.Shape { public override double Area() => 1; }
                    public static class Use { public static double Run() => new Square().Area(); }
                }
                """)])));

        Assert.DoesNotContain(items, i => i.SymbolName == "Lib.Shape.Area");
    }

    private static IReadOnlyList<UnusedSymbolInfo> Run((LoadedSolution Loaded, SymbolResolver Resolver) workspace)
    {
        var errors = workspace.Loaded.Compilations.Values
            .SelectMany(c => c.GetDiagnostics())
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToList();
        Assert.Empty(errors);

        return FindUnusedSymbolsLogic.Execute(workspace.Loaded, workspace.Resolver, null, includeInternal: false).Items;
    }
}
