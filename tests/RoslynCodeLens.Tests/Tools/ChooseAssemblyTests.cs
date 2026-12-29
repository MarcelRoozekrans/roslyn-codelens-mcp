using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using RoslynCodeLens.Metadata;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tests.Fixtures;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests.Tools;

/// <summary>
/// peek_il and inspect_external_assembly where a name alone does not say which assembly is meant (#801): Alpha and Beta
/// declare the same type, and two projects reference different versions of Alpha. Each method body loads a string of its
/// own, so a test sees which one was read.
/// </summary>
public sealed class ChooseAssemblyTests : IClassFixture<ChooseAssemblyTests.Libraries>
{
    private const string Alpha1 = """
        [assembly: System.Reflection.AssemblyVersion("1.0.0.0")]
        namespace Lib
        {
            public interface IStore { string Save(int id); }
            public interface IRepo<T> { string Get(); }
            public class Store : IStore, IRepo<int>
            {
                public Store(int id) { System.GC.KeepAlive("Alpha1.ctor"); }
                string IRepo<int>.Get() => "Alpha1.IRepo<int>.Get";
                public string Grown(One.Item item) => "Alpha1.Grown(One)";
                string IStore.Save(int id) => "Alpha1.IStore.Save";
                public string Load(int id) => "Alpha1.Load(int)";
                public string Load(string id) => "Alpha1.Load(string)";
                public string Pair(One.Item item) => "Alpha1.Pair(One)";
                public string Refs(ref int a, int b) => "Alpha1.Refs(ref int, int)";
                public string Refs(int a, ref int b) => "Alpha1.Refs(int, ref int)";
                public string Pair(Two.Item item) => "Alpha1.Pair(Two)";
                public class Nested { public string Plain() => "Alpha1.Nested.Plain"; }
            }
            public class Box<T> { public string Get(T item) => "Alpha1.Box.Get"; }
            public class Base
            {
                public string Shared() => "Alpha1.Shared";
                public string Refs(ref int a, int b) => "Alpha1.Base.Refs(ref int, int)";
                public string Refs(int a, ref int b) => "Alpha1.Base.Refs(int, ref int)";
                public string Skewed(ref int a, int b) => "Alpha1.Skewed";
            }
            public class Derived : Base { public Derived(long id) { } }
            public struct Money { public int Amount; }
            public class Twice { public string Run() => "Alpha1.Twice.Run"; }
            public class OldOnly { public string Run() => "Alpha1.OldOnly.Run"; }
        }
        namespace One { public class Item { } }
        namespace Two { public class Item { } }
        """;

    private const string Alpha2 = """
        [assembly: System.Reflection.AssemblyVersion("2.0.0.0")]
        namespace Lib
        {
            public interface IStore { string Save(int id); }
            public interface IAudit { string Audit(); }
            public interface IRepo<T> { string Get(); }
            public class Store : IStore, IAudit, IRepo<int>, IRepo<string>
            {
                string IRepo<int>.Get() => "Alpha2.IRepo<int>.Get";
                string IRepo<string>.Get() => "Alpha2.IRepo<string>.Get";
                public string Grown(One.Item item) => "Alpha2.Grown(One)";
                public string Grown(Two.Item item) => "Alpha2.Grown(Two)";
                public Store(int id) { System.GC.KeepAlive("Alpha2.ctor"); }
                string IStore.Save(int id) => "Alpha2.IStore.Save";
                string IAudit.Audit() => "Alpha2.IAudit.Audit";
                public string Load(int id) => "Alpha2.Load(int)";
                public string Load(string id) => "Alpha2.Load(string)";
                public string Added() => "Alpha2.Added";
                public class Nested { public string Plain() => "Alpha2.Nested.Plain"; }
            }
            public class Box<T> { public string Get(T item) => "Alpha2.Box.Get"; }
            public class Base
            {
                public string Shared() => "Alpha2.Shared";
                public string Skewed(ref int a, int b) => "Alpha2.Skewed(ref int, int)";
                public string Skewed(int a, ref int b) => "Alpha2.Skewed(int, ref int)";
            }
            public class Derived : Base { public Derived(long id) { } }
        }
        namespace One { public class Item { } }
        namespace Two { public class Item { } }
        namespace NewOnly { public class Extra { public string Run() => "Alpha2.Extra.Run"; } }
        """;

    private const string Beta = """
        [assembly: System.Reflection.AssemblyVersion("1.0.0.0")]
        namespace Lib
        {
            public interface IStore { string Save(int id); }
            public class Store : IStore
            {
                public Store(int id) { System.GC.KeepAlive("Beta.ctor"); }
                string IStore.Save(int id) => "Beta.IStore.Save";
                public string Load(int id) => "Beta.Load(int)";
                public int Count => 0;
                public string Refs(int a, int b) => "Beta.Refs";
                public class Nested { public string Plain() => "Beta.Nested.Plain"; }
            }
            public class Box<TItem> { public string Get(TItem item) => "Beta.Box.Get"; }
            public class Base { public string Shared() => "Beta.Shared"; }
        }
        namespace Other { public class Twice { public string Run() => "Beta.Twice.Run"; } }
        """;

    private const string Proxy = "namespace Proxy { public class Leaf : Lib.Base { } }";

    private const string Copied = """
        namespace Copy
        {
            public interface IRun { string Go(); }
            public class Item : IRun { public string Run(int id) => "Compiled.Run"; string IRun.Go() => "Compiled.Go"; }
        }
        """;

    private readonly Libraries _libraries;

    public ChooseAssemblyTests(Libraries libraries) => _libraries = libraries;

    [Theory]
    // An ordinary method, in each form of its name.
    [InlineData("Lib.Store.Load(int)", "Alpha", "Alpha1.Load(int)")]
    [InlineData("Lib.Store.Load(int)", "Beta", "Beta.Load(int)")]
    [InlineData("Lib.Store.Load(int)", "beta", "Beta.Load(int)")]
    [InlineData("Lib.Store.Load", "Beta", "Beta.Load(int)")]
    [InlineData("Lib.Store.Load(Int32 id)", "Beta", "Beta.Load(int)")]
    [InlineData("Store.Load(int)", "Beta", "Beta.Load(int)")]
    [InlineData("M:Lib.Store.Load(System.Int32)", "Beta", "Beta.Load(int)")]
    // Constructors, nested and generic types.
    [InlineData("Lib.Store..ctor(int)", "Beta", "Beta.ctor")]
    [InlineData("M:Lib.Store.#ctor(System.Int32)", "Beta", "Beta.ctor")]
    [InlineData("Lib.Store+Nested.Plain()", "Beta", "Beta.Nested.Plain")]
    [InlineData("Lib.Store.Nested.Plain()", "Beta", "Beta.Nested.Plain")]
    [InlineData("Lib.Box<TItem>.Get(TItem)", "Beta", "Beta.Box.Get")]
    [InlineData("Lib.Box.Get(TItem)", "Beta", "Beta.Box.Get")]
    [InlineData("Lib.Box`1.Get(TItem)", "Beta", "Beta.Box.Get")]
    [InlineData("M:Lib.Box`1.Get(`0)", "Beta", "Beta.Box.Get")]
    // An explicit interface implementation.
    [InlineData("Lib.Store.Lib.IStore.Save(int)", "Alpha", "Alpha1.IStore.Save")]
    [InlineData("Lib.Store.Lib.IStore.Save(int)", "Beta", "Beta.IStore.Save")]
    [InlineData("M:Lib.Store.Lib#IStore#Save(System.Int32)", "Beta", "Beta.IStore.Save")]
    // A version.
    [InlineData("Lib.Store.Load(int)", "Alpha, Version=1.0.0.0", "Alpha1.Load(int)")]
    [InlineData("Lib.Store.Load(int)", "Alpha, Version=2.0.0.0", "Alpha2.Load(int)")]
    [InlineData("Lib.Store.Load(int)", "Alpha, Version=2.0", "Alpha2.Load(int)")]
    [InlineData("Lib.Store.Load(int)", " alpha ,version=2.0.0.0 ", "Alpha2.Load(int)")]
    [InlineData("Lib.Store.Load(int)", "Alpha, Version=2.0.0.0, Culture=neutral, PublicKeyToken=null", "Alpha2.Load(int)")]
    [InlineData("Lib.Store.Load(string)", "Alpha, Version=2.0.0.0", "Alpha2.Load(string)")]
    [InlineData("M:Lib.Store.Load(System.String)", "Alpha, Version=2.0.0.0", "Alpha2.Load(string)")]
    [InlineData("Lib.Store..ctor(int)", "Alpha, Version=2.0.0.0", "Alpha2.ctor")]
    [InlineData("Lib.Store+Nested.Plain()", "Alpha, Version=2.0.0.0", "Alpha2.Nested.Plain")]
    [InlineData("Lib.Box`1.Get(T)", "Alpha, Version=2.0.0.0", "Alpha2.Box.Get")]
    [InlineData("Lib.Derived.Shared()", "Alpha, Version=2.0.0.0", "Alpha2.Shared")]
    [InlineData("Lib.Store.Lib.IStore.Save(int)", "Alpha, Version=2.0.0.0", "Alpha2.IStore.Save")]
    [InlineData("M:Lib.Store.Lib#IStore#Save(System.Int32)", "Alpha, Version=2.0.0.0", "Alpha2.IStore.Save")]
    // What only the newer version has, with the version and without.
    [InlineData("Lib.Store.Added()", "Alpha, Version=2.0.0.0", "Alpha2.Added")]
    [InlineData("Lib.Store.Added()", "Alpha", "Alpha2.Added")]
    [InlineData("Lib.Store.Lib.IAudit.Audit()", "Alpha, Version=2.0.0.0", "Alpha2.IAudit.Audit")]
    [InlineData("Lib.Store.Lib.IAudit.Audit()", "Alpha", "Alpha2.IAudit.Audit")]
    [InlineData("NewOnly.Extra.Run()", "Alpha", "Alpha2.Extra.Run")]
    public void Peek_WithAnAssembly_ReadsThatAssembly(string symbol, string assembly, string body)
    {
        var result = _libraries.Peek(symbol, assembly);
        Assert.Contains($"ldstr \"{body}\"", result.Il, StringComparison.Ordinal);
        Assert.StartsWith(result.AssemblyName, assembly.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Lib.Store.Added()", "Alpha, Version=1.0.0.0")]
    [InlineData("Lib.Store.Added()", "Beta")]
    [InlineData("Lib.Store.Load(string)", "Beta")]
    [InlineData("Lib.Store.Lib.IAudit.Audit()", "Beta")]
    [InlineData("Lib.OldOnly.Run()", "Alpha, Version=2.0.0.0")]
    // A constructor is not inherited.
    [InlineData("Lib.Derived..ctor()", "Alpha")]
    public void Peek_MethodThatTheAssemblyLacks_NamesTheAssembly(string symbol, string assembly)
    {
        var error = Assert.Throws<ArgumentException>(() => _libraries.Peek(symbol, assembly));
        Assert.Contains($"not found in assembly '{assembly}'", error.Message, StringComparison.Ordinal);
    }

    // App3 references a compiled copy of the loaded project Copied, whose own declaration comes first in every other tool.
    [Theory]
    [InlineData("Copy.Item.Run(int)", "Compiled.Run")]
    [InlineData("Item.Run(int)", "Compiled.Run")]
    [InlineData("M:Copy.Item.Run(System.Int32)", "Compiled.Run")]
    [InlineData("Copy.Item.Copy.IRun.Go()", "Compiled.Go")]
    [InlineData("M:Copy.Item.Copy#IRun#Go", "Compiled.Go")]
    public void Peek_CompiledCopyOfALoadedProject_IsReadWhenItsAssemblyIsPassed(string symbol, string body)
    {
        Assert.Contains($"ldstr \"{body}\"", _libraries.Peek(symbol, "Copied").Il, StringComparison.Ordinal);

        var error = Assert.Throws<ArgumentException>(() => _libraries.Peek(symbol));
        Assert.Contains("source symbol", error.Message, StringComparison.Ordinal);
    }

    // The compiler gives every struct a parameterless constructor, which the assembly does not contain.
    [Theory]
    [InlineData("Lib.Money..ctor()", null)]
    [InlineData("M:Lib.Money.#ctor", null)]
    [InlineData("Lib.Money..ctor()", "Alpha")]
    public void Peek_ImplicitConstructorOfAStruct_HasNoBody(string symbol, string? assembly)
    {
        var error = Assert.Throws<ArgumentException>(() => _libraries.Peek(symbol, assembly));
        Assert.Contains("has no body", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Peek_PropertyOfTheAssembly_IsNotAMethod()
    {
        var error = Assert.Throws<ArgumentException>(() => _libraries.Peek("Lib.Store.Count", "Beta"));
        Assert.Contains("not a method", error.Message, StringComparison.Ordinal);
    }

    // Delta and Epsilon each declare Leaf, which inherits Shared from a Root in DeltaBase and EpsilonBase. The assembly is the
    // one that contains the method, so each one the error lists can be passed with the name as it was, or as it is listed.
    [Fact]
    public void Peek_InheritedMethodOfTwoAssemblies_ListsAssembliesThatCanBePassed()
    {
        var error = Assert.Throws<McpToolException>(() => _libraries.Peek("Inh.Leaf.Shared()"));

        Assert.Equal(ToolErrorCode.AmbiguousMatch, error.Code);
        Assert.Contains(
            "Inh.Root.Shared() (assembly DeltaBase), Inh.Root.Shared() (assembly EpsilonBase)", error.Message, StringComparison.Ordinal);
        foreach (var assembly in new[] { "DeltaBase", "EpsilonBase" })
        {
            foreach (var symbol in new[] { "Inh.Leaf.Shared()", "Inh.Root.Shared()", "Inh.Leaf.Shared" })
            {
                var result = _libraries.Peek(symbol, assembly);
                Assert.Equal(assembly, result.AssemblyName);
                Assert.Contains($"ldstr \"{assembly}.Shared\"", result.Il, StringComparison.Ordinal);
            }
        }
    }

    // Inh.Mixed inherits Own in Delta and declares it in Epsilon. Epsilon's full name is the request itself, so only its
    // assembly chooses it.
    [Fact]
    public void Peek_CandidateNamedLikeTheRequest_ListsTheAssemblyThatChoosesIt()
    {
        var error = Assert.Throws<McpToolException>(() => _libraries.Peek("Inh.Mixed.Own()"));

        Assert.Contains(
            "Inh.Mixed.Own() (assembly Epsilon), Inh.Root.Own() (assembly DeltaBase)", error.Message, StringComparison.Ordinal);
        Assert.Contains("'assembly'", error.Message, StringComparison.Ordinal);
        Assert.Contains("ldstr \"Epsilon.Own\"", _libraries.Peek("Inh.Mixed.Own()", "Epsilon").Il, StringComparison.Ordinal);
        Assert.Contains("ldstr \"DeltaBase.Own\"", _libraries.Peek("Inh.Mixed.Own()", "DeltaBase").Il, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Inh.Leaf.Shared()", "Delta", "It is in 'DeltaBase, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null'")]
    [InlineData("Lib.Store.Load(String id)", "Beta", "It is in 'Alpha, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null', 'Alpha, Version=2.0.0.0")]
    [InlineData("Lib.Store.Lib.IAudit.Audit()", "Beta", "It is in 'Alpha, Version=2.0.0.0, Culture=neutral, PublicKeyToken=null'.")]
    [InlineData("M:Lib.Store.Lib#IAudit#Audit", "Beta", "It is in 'Alpha, Version=2.0.0.0, Culture=neutral, PublicKeyToken=null'.")]
    public void Peek_MethodThatTheAssemblyLacks_SaysWhereItIs(string symbol, string assembly, string elsewhere)
    {
        var error = Assert.Throws<ArgumentException>(() => _libraries.Peek(symbol, assembly));
        Assert.Contains($"not found in assembly '{assembly}'", error.Message, StringComparison.Ordinal);
        Assert.Contains(elsewhere, error.Message, StringComparison.Ordinal);
    }

    // Alpha's overloads of Refs differ only in ref kinds, so this request cannot choose between them. Beta has just the one.
    [Fact]
    public void Peek_WithAnAssembly_IsNotStoppedByTheOverloadsOfAnother()
        => Assert.Contains(
            "ldstr \"Beta.Refs\"", _libraries.Peek("Lib.Store.Refs(int, int)", "Beta").Il, StringComparison.Ordinal);

    // Theta's Leaf declares overloads of Run that this request cannot choose between. Eta's inherits the one of Zeta.
    [Fact]
    public void Peek_InheritedMethod_IsNotStoppedByTheOverloadsOfAnotherTypeThatInheritsIt()
        => Assert.Contains(
            "ldstr \"Zeta.Run\"", _libraries.Peek("Veto.Leaf.Run(int, int)", "Zeta").Il, StringComparison.Ordinal);

    // Alpha 1 has one Skewed and is read. The two of Alpha 2 differ only in ref kinds.
    [Theory]
    [InlineData("Lib.Base.Skewed(int, int)", null)]
    [InlineData("Lib.Base.Skewed(int, int)", "Alpha")]
    [InlineData("Lib.Derived.Skewed(int, int)", null)]
    [InlineData("Lib.Derived.Skewed(int, int)", "Alpha")]
    public void Peek_MethodOfTheFirstBuild_IsNotStoppedByTheOverloadsOfALaterOne(string symbol, string? assembly)
        => Assert.Contains("ldstr \"Alpha1.Skewed\"", _libraries.Peek(symbol, assembly).Il, StringComparison.Ordinal);

    [Fact]
    public void Peek_MethodThatTheAssemblyLacks_IsNotFoundWhateverTheOverloadsOfAnother()
    {
        var error = Assert.Throws<ArgumentException>(() => _libraries.Peek("Lib.Base.Refs(int, int)", "Beta"));
        Assert.Contains("not found in assembly 'Beta'. It is in 'Alpha, Version=1.0.0.0,", error.Message, StringComparison.Ordinal);
    }

    // The same for explicit implementations: Kappa 1 has one Swap, Kappa 2 two that differ only in ref kinds.
    [Theory]
    [InlineData("Refs.Swapper.Refs.ISwap.Swap(int, int)", null)]
    [InlineData("Refs.Swapper.Refs.ISwap.Swap(int, int)", "Kappa")]
    [InlineData("Refs.Swapper.Refs.ISwap.Swap(ref int, int)", "Kappa, Version=1.0.0.0")]
    public void Peek_ExplicitImplementationOfTheFirstBuild_IsNotStoppedByTheOverloadsOfALaterOne(string symbol, string? assembly)
        => Assert.Contains("ldstr \"Kappa1.Swap\"", _libraries.Peek(symbol, assembly).Il, StringComparison.Ordinal);

    // The chosen build itself has both overloads, so the request has to say which.
    [Theory]
    [InlineData("Refs.Swapper.Refs.ISwap.Swap(int, int)", "Kappa, Version=2.0.0.0")]
    [InlineData("Lib.Base.Skewed(int, int)", "Alpha, Version=2.0.0.0")]
    [InlineData("Lib.Derived.Skewed(int, int)", "Alpha, Version=2.0.0.0")]
    [InlineData("Veto.Leaf.Run(int, int)", "Theta")]
    public void Peek_OverloadsOfTheChosenBuildThatDifferInRefKinds_ListsBoth(string symbol, string assembly)
    {
        var error = Assert.Throws<McpToolException>(() => _libraries.Peek(symbol, assembly));
        Assert.Equal(ToolErrorCode.AmbiguousMatch, error.Code);
        Assert.Contains("(ref int, int)", error.Message, StringComparison.Ordinal);
        Assert.Contains("(int, ref int)", error.Message, StringComparison.Ordinal);
    }

    // ProxyOne's Leaf inherits Skewed from Alpha 1 and ProxyTwo's from Alpha 2, which has a second one. As for Lib.Base
    // itself, the first build is read.
    [Fact]
    public void Peek_MethodInheritedFromTwoBuilds_ReadsTheFirst()
        => Assert.Contains(
            "ldstr \"Alpha1.Skewed\"", _libraries.Peek("Proxy.Leaf.Skewed(int, int)").Il, StringComparison.Ordinal);

    // Lone declares overloads of Run that do not hide the one of Zeta.
    [Fact]
    public void Peek_InheritedMethod_IsNotStoppedByTheOverloadsOfItsOwnType()
        => Assert.Contains(
            "ldstr \"Zeta.Run\"", _libraries.Peek("Veto.Lone.Run(int, int)", "Zeta").Il, StringComparison.Ordinal);

    // Hiding.Run is Theta's: the Run of Zeta is not a member of it.
    [Fact]
    public void Peek_HiddenMethod_IsNotFoundInTheAssemblyOfTheBaseType()
    {
        var error = Assert.Throws<ArgumentException>(() => _libraries.Peek("Veto.Hiding.Run(int, int)", "Zeta"));
        Assert.Contains("It is in 'Theta,", error.Message, StringComparison.Ordinal);
    }

    // A field and a nested type hide the methods of that name, so no assembly has them as members of Hiding.
    [Theory]
    [InlineData("Veto.Hiding.Name()", "Zeta")]
    [InlineData("Veto.Hiding.Name()", "Theta")]
    [InlineData("Veto.Hiding.Part()", "Zeta")]
    [InlineData("Veto.Hiding.Part()", "Theta")]
    public void Peek_MethodHiddenByAnotherKindOfMember_IsNotSaidToBeElsewhere(string symbol, string assembly)
    {
        var error = Assert.Throws<ArgumentException>(() => _libraries.Peek(symbol, assembly));
        Assert.Contains($"not found in assembly '{assembly}'", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("It is in", error.Message, StringComparison.Ordinal);
    }

    // Hiding hides Kept(int) and Taken(int). The request also fits an overload that it does not hide.
    [Theory]
    [InlineData("Veto.Hiding.Kept(int)", "Zeta.Kept<T>")]
    [InlineData("Veto.Hiding.Taken(int)", "Zeta.Taken(ref int)")]
    public void Peek_OneOverloadIsHidden_ReadsTheOtherAndNotTheHiddenOne(string symbol, string body)
        => Assert.Contains($"ldstr \"{body}\"", _libraries.Peek(symbol, "Zeta").Il, StringComparison.Ordinal);

    // The overloads that differ in ref kinds are generic, and the one without type parameters is preferred.
    [Fact]
    public void Peek_NonGenericMethod_IsNotStoppedByGenericOverloads()
        => Assert.Contains("ldstr \"Zeta.Pick\"", _libraries.Peek("Veto.Maker.Pick(int, int)").Il, StringComparison.Ordinal);

    // Make() is preferred to Make<T>() within a type. Between assemblies, that is not the request's choice.
    [Fact]
    public void Peek_GenericAndNonGenericMethodOfTwoAssemblies_ListsBoth()
    {
        var error = Assert.Throws<McpToolException>(() => _libraries.Peek("Veto.Maker.Make()"));
        Assert.Contains(
            "Veto.Maker.Make() (assembly Eta), Veto.Maker.Make<T>() (assembly Zeta)", error.Message, StringComparison.Ordinal);
    }

    // Without an assembly, Zeta's Run and both of Theta fit. Ref kinds alone would not reach Zeta's.
    [Fact]
    public void Peek_OverloadsOfOneOfTwoAssembliesThatDifferInRefKinds_ListsEveryCandidate()
    {
        var error = Assert.Throws<McpToolException>(() => _libraries.Peek("Veto.Leaf.Run(int, int)"));
        Assert.Contains("Veto.Leaf.Run(int, ref int) (assembly Theta), Veto.Leaf.Run(ref int, int) (assembly Theta), "
            + "Veto.Root.Run(int, int) (assembly Zeta)", error.Message, StringComparison.Ordinal);
    }

    // Each candidate has a name of its own, so either the name or the assembly chooses one.
    [Fact]
    public void Peek_CandidatesWithDifferentNames_ListTheirAssemblies()
    {
        var error = Assert.Throws<McpToolException>(() => _libraries.Peek("M:Lib.Box`1.Get(`0)"));
        Assert.Contains(
            "Lib.Box<T>.Get(T) (assembly Alpha), Lib.Box<TItem>.Get(TItem) (assembly Beta)", error.Message, StringComparison.Ordinal);
        Assert.Contains("full name", error.Message, StringComparison.Ordinal);
        Assert.Contains("'assembly'", error.Message, StringComparison.Ordinal);
        Assert.Contains("Alpha1.Box.Get", _libraries.Peek("Lib.Box<T>.Get(T)").Il, StringComparison.Ordinal);
        Assert.Contains("Beta.Box.Get", _libraries.Peek("Lib.Box<TItem>.Get(TItem)").Il, StringComparison.Ordinal);
    }

    [Fact]
    public void Peek_AssemblyOfALoadedProject_IsReportedAsSource()
    {
        var error = Assert.Throws<ArgumentException>(() => _libraries.Peek("App.Program.Main()", "App1"));
        Assert.Contains("source symbol", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Lib.Store.Lib.IStore.Save(int)", "Lib.Store.Lib.IStore.Save(int)")]
    [InlineData("Lib.Store.Load(int)", "Lib.Store.Load(int)")]
    [InlineData("Lib.Store.Load(Int32 id)", "Lib.Store.Load(int)")]
    [InlineData("M:Lib.Store.Load(System.Int32)", "Lib.Store.Load(int)")]
    [InlineData("Lib.Store..ctor(int)", "Lib.Store..ctor(int)")]
    [InlineData("Lib.Store+Nested.Plain()", "Lib.Store.Nested.Plain()")]
    public void Peek_MethodOfTwoAssemblies_SaysHowToChoose(string symbol, string listed)
    {
        var error = Assert.Throws<McpToolException>(() => _libraries.Peek(symbol));
        Assert.Equal(ToolErrorCode.AmbiguousMatch, error.Code);
        Assert.Contains($"{listed} (assembly Alpha), {listed} (assembly Beta)", error.Message, StringComparison.Ordinal);
        Assert.Contains("'assembly'", error.Message, StringComparison.Ordinal);
        Assert.Contains("Version=1.2.3.0", error.Message, StringComparison.Ordinal);
    }

    // The type parameter has another name in each assembly, and so has the type's display name.
    [Fact]
    public void Peek_GenericTypeOfTwoAssemblies_IsAmbiguous()
        => Assert.Equal(
            ToolErrorCode.AmbiguousMatch,
            Assert.Throws<McpToolException>(() => _libraries.Peek("M:Lib.Box`1.Get(`0)")).Code);

    [Theory]
    [InlineData("Lib.Store.Pair(Item item)", "Alpha")]
    [InlineData("Lib.Store.Pair(Item item)", null)]
    [InlineData("Lib.Store.Grown(Item item)", "Alpha, Version=2.0.0.0")]
    [InlineData("Lib.Store.Lib.IRepo.Get", "Alpha, Version=2.0.0.0")]
    public void Peek_OverloadsOfOneAssembly_DoNotAskForAnAssembly(string symbol, string? assembly)
    {
        var error = Assert.Throws<McpToolException>(() => _libraries.Peek(symbol, assembly));
        Assert.Equal(ToolErrorCode.AmbiguousMatch, error.Code);
        Assert.DoesNotContain("'assembly'", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    // Two versions of one assembly are not two assemblies: the first one that has the method is read.
    [InlineData("Lib.Store.Load(string)", "Alpha1.Load(string)")]
    [InlineData("Lib.Store.Added()", "Alpha2.Added")]
    [InlineData("Lib.Store.Lib.IAudit.Audit()", "Alpha2.IAudit.Audit")]
    // Its overloads are the choices, not those that another version adds.
    [InlineData("Lib.Store.Grown(Item item)", "Alpha1.Grown(One)")]
    [InlineData("Lib.Store.Lib.IRepo.Get", "Alpha1.IRepo<int>.Get")]
    // Beta declares Base too, but not the type that is named.
    [InlineData("Lib.Derived.Shared()", "Alpha1.Shared")]
    // Without a signature the first overload is meant.
    [InlineData("Lib.Store.Load", "Alpha1.Load(int)")]
    // Another namespace's type of that simple name is another method.
    [InlineData("Twice.Run()", "Alpha1.Twice.Run")]
    public void Peek_WithoutAnAssembly_ReadsTheOnlyOneThatIsNamed(string symbol, string body)
        => Assert.Contains($"ldstr \"{body}\"", _libraries.Peek(symbol).Il, StringComparison.Ordinal);

    [Theory]
    [InlineData("Alpha", "1.0.0.0")]
    [InlineData("Alpha, Version=1.0.0.0", "1.0.0.0")]
    [InlineData("Alpha, Version=2.0.0.0", "2.0.0.0")]
    [InlineData("alpha, Version=2.0.0.0, Culture=neutral, PublicKeyToken=null", "2.0.0.0")]
    public void Inspect_WithAVersion_ReadsThatVersion(string assembly, string version)
    {
        var overview = _libraries.Inspect(assembly);
        Assert.Equal(("Alpha", version), (overview.Name, overview.Version));
        Assert.Equal(
            version is "2.0.0.0", overview.NamespaceTree.Any(n => string.Equals(n.Namespace, "NewOnly", StringComparison.Ordinal)));
    }

    public static TheoryData<string, string> UnusableAssemblies => new()
    {
        { "Alpha, Version=3.0.0.0", "Alpha, Version=2.0.0.0, Culture=neutral, PublicKeyToken=null" },
        { "Alpha, Version=1.0.0.0, PublicKeyToken=b77a5c561934e089", "Alpha, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null" },
        { "Alpha, Version=1.0.0.0, Culture=nl", "Alpha, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null" },
        { "Gamma", "not referenced by any project" },
        { "Gamma, Version=1.0.0.0", "not referenced by any project" },
        // Not in the accepted form. A misspelled part must not be ignored: the answer would be of another version.
        { "Alpha, Version=latest", "Name, Version=1.2.3.0" },
        { "Alpha, Version=", "Name, Version=1.2.3.0" },
        { "Alpha, Verison=2.0.0.0", "Name, Version=1.2.3.0" },
        { "Alpha, 2.0.0.0", "Name, Version=1.2.3.0" },
        { "", "Name, Version=1.2.3.0" },
        { "  ", "Name, Version=1.2.3.0" },
    };

    [Theory]
    [MemberData(nameof(UnusableAssemblies))]
    public void AssemblyThatSelectsNone_SaysWhy(string assembly, string reason)
    {
        Assert.Contains(
            reason, Assert.Throws<ArgumentException>(() => _libraries.Inspect(assembly)).Message, StringComparison.Ordinal);
        Assert.Contains(
            reason,
            Assert.Throws<ArgumentException>(() => _libraries.Peek("Lib.Store.Load(int)", assembly)).Message,
            StringComparison.Ordinal);
    }

    /// <summary>The libraries compiled to files, since the IL is read from disk, and the projects that reference them.</summary>
    public sealed class Libraries : IDisposable
    {
        private readonly string _directory = Directory.CreateTempSubdirectory("choose-assembly-").FullName;
        private readonly PEFileCache _peCache = new();
        private readonly LoadedSolution _loaded;
        private readonly SymbolResolver _resolver;
        private readonly MetadataSymbolResolver _metadata;

        public Libraries()
        {
            var alpha1 = Compile("Alpha", Alpha1, "1");
            var alpha2 = Compile("Alpha", Alpha2, "2");
            var beta = Compile("Beta", Beta, "1");

            var solution = new AdhocWorkspace().CurrentSolution;
            solution = AddProject(solution, "App1", alpha1, beta, Compile("ProxyOne", Proxy, "1", alpha1));
            solution = AddProject(solution, "App2", alpha2, Compile("ProxyTwo", Proxy, "1", alpha2));
            solution = AddProject(solution, "App3", Compile("Copied", Copied, "1"));
            var deltaBase = CompileRoot("DeltaBase");
            var epsilonBase = CompileRoot("EpsilonBase");
            solution = AddProject(
                solution, "App4", deltaBase, epsilonBase, CompileLeaf("Delta", deltaBase, ""),
                CompileLeaf("Epsilon", epsilonBase, "public new string Own() => \"Epsilon.Own\";"));
            var zeta = Compile("Zeta", "namespace Veto { public class Root { public string Run(int a, int b) => \"Zeta.Run\"; "
                + "public string Name() => \"Zeta.Name\"; public string Part() => \"Zeta.Part\"; "
                + "public string Kept(int a) => \"Zeta.Kept\"; public string Kept<T>(int a) => \"Zeta.Kept<T>\"; "
                + "public string Taken(int a) => \"Zeta.Taken(int)\"; public string Taken(ref int a) => \"Zeta.Taken(ref int)\"; } "
                + "public class Maker { public string Make<T>() => \"Zeta.Make\"; "
                + "public string Pick(int a, int b) => \"Zeta.Pick\"; "
                + "public string Pick<T>(ref int a, int b) => null; public string Pick<T>(int a, ref int b) => null; } }", "1");
            solution = AddProject(
                solution, "App5", zeta, Compile("Eta", "namespace Veto { public class Leaf : Root { } "
                    + "public class Maker { public string Make() => \"Eta.Make\"; } }", "1", zeta),
                Compile("Theta", """
                    namespace Veto
                    {
                        public class Leaf : Root
                        {
                            public string Run(ref int a, int b) => "Theta.Run(ref int, int)";
                            public string Run(int a, ref int b) => "Theta.Run(int, ref int)";
                        }
                        public class Lone : Root
                        {
                            public string Run(ref int a, int b) => "Theta.Lone.Run(ref int, int)";
                            public string Run(int a, ref int b) => "Theta.Lone.Run(int, ref int)";
                        }
                        public class Hiding : Root { public new string Run(int a, int b) => "Theta.Hiding.Run"; public new int Name; public new class Part { }
                            public new string Kept(int a) => "Theta.Kept"; public new string Taken(int a) => "Theta.Taken"; }
                    }
                    """, "1", zeta));
            solution = AddProject(solution, "App6", CompileSwapper("1", "ref int a, int b"));
            solution = AddProject(solution, "App7", CompileSwapper("2", "ref int a, int b", "int a, ref int b"));
            solution = AddProject(solution, "Copied");
            solution = solution.AddDocument(
                DocumentId.CreateNewId(solution.Projects.Single(p => p.Name is "Copied").Id), "Copied.cs", Copied, filePath: "Copied/Copied.cs");
            _loaded = new LoadedSolution
            {
                Solution = solution,
                Compilations = new ConcurrentDictionary<ProjectId, Compilation>(solution.Projects.Select(
                    p => KeyValuePair.Create(p.Id, p.GetCompilationAsync().GetAwaiter().GetResult()!))),
            };
            _resolver = new SymbolResolver(_loaded);
            _metadata = new MetadataSymbolResolver(_loaded, _resolver);
        }

        public IlPeekResult Peek(string symbol, string? assembly = null)
            => PeekIlLogic.Execute(_loaded, _resolver, _metadata, new IlDisassemblerAdapter(_peCache), symbol, assembly);

        public ExternalAssemblyOverview Inspect(string assembly)
            => InspectExternalAssemblyLogic.Execute(_metadata, assembly, "summary", null);

        public void Dispose()
        {
            _peCache.Dispose();
            Directory.Delete(_directory, recursive: true);
        }

        private static Solution AddProject(Solution solution, string name, params MetadataReference[] references)
        {
            var id = ProjectId.CreateNewId();
            return solution
                .AddProject(ProjectInfo
                    .Create(id, VersionStamp.Create(), name, name, LanguageNames.CSharp, filePath: $"{name}/{name}.csproj",
                        compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
                    .WithMetadataReferences([TestReferences.CoreLib, .. references]))
                .AddDocument(
                    DocumentId.CreateNewId(id), "Program.cs", "namespace App { public class Program { public static void Main() { } } }",
                    filePath: $"{name}/Program.cs");
        }

        private MetadataReference CompileSwapper(string version, params string[] overloads)
            => Compile("Kappa", $$"""
                [assembly: System.Reflection.AssemblyVersion("{{version}}.0.0.0")]
                namespace Refs
                {
                    public interface ISwap { {{string.Concat(overloads.Select(o => $"string Swap({o}); "))}} }
                    public class Swapper : ISwap
                    {
                        {{string.Concat(overloads.Select(o => $"string ISwap.Swap({o}) => \"Kappa{version}.Swap\"; "))}}
                    }
                }
                """, version);

        private MetadataReference CompileRoot(string name)
            => Compile(name, $"namespace Inh {{ public class Root {{ public string Shared() => \"{name}.Shared\"; public string Own() => \"{name}.Own\"; }} }}", "1");

        private MetadataReference CompileLeaf(string name, MetadataReference root, string mixedMembers)
            => Compile(
                name, $"namespace Inh {{ public class Leaf : Root {{ }} public class Mixed : Root {{ {mixedMembers} }} }}", "1", root);

        private MetadataReference Compile(string name, string source, string version, params MetadataReference[] references)
        {
            var path = Path.Combine(Directory.CreateDirectory(Path.Combine(_directory, version)).FullName, $"{name}.dll");
            var emitted = CSharpCompilation
                .Create(name, [CSharpSyntaxTree.ParseText(source)], [TestReferences.CoreLib, .. references],
                    new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
                .Emit(path);
            Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics.Select(d => d.ToString())));
            return MetadataReference.CreateFromImage(File.ReadAllBytes(path), filePath: path);
        }
    }
}
