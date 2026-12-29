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
/// peek_il against a compiled library whose method bodies each load a string of their own, so a test sees which
/// method's IL came back.
/// </summary>
public sealed class PeekIlExplicitImplementationTests : IClassFixture<PeekIlExplicitImplementationTests.Library>
{
    private const string LibrarySource = """
        namespace Lib
        {
            public interface IStore
            {
                string Insert(object item);
                string Insert(string item);
                string Save();
                string Save<T>();
                string Load();
                string Tag<T>(string value);
                string Tag(string value);
                string Count { get; }
            }
            public interface IIndexed { string this[int index] { get; set; } }
            public class Indexed : IIndexed
            {
                string IIndexed.this[int index] { get => "Indexed.get"; set => System.GC.KeepAlive("Indexed.set"); }
                public string Label { get => "Label.get"; }
            }
            public class Base { public Base(int value) { } }
            public class Derived : Base { public Derived() : base(1) { } }
            public class Item { }
            public class Wrap
            {
                public Wrap(Item item, ref int count) { }
                public Wrap(Item item, string name) { }
                public Wrap(out Item item) { item = null; }
                public Wrap(in int count, Item item) { }
                public Wrap(ref readonly Item item, int count) { }
                public string this[Item item] { get => "Wrap.get"; }
            }
            public class Passing
            {
                public string Run<T>(int a) => "Run<T>(int)";
                public string Run(ref int a) => "Run(ref int)";
                public string Pair<T>(int a, ref int b) => "Pair<T>(int, ref int)";
                public string Pair(ref int a, int b) => "Pair(ref int, int)";
                public string Three<T>(int a) => "Three<T>(int)";
                public string Three(ref int a) => "Three(ref int)";
                public string Three(int a) => "Three(int)";
                public string Kind<T>(out int a) { a = 0; return "Kind<T>(out int)"; }
                public string Kind(ref int a) => "Kind(ref int)";
                public string Both<T>(int a, ref int b) => "Both<T>(int, ref int)";
                public string Both(int a, ref int b) => "Both(int, ref int)";
                public string Value(int a) => "Value(int)";
                public string Value(ref int a) => "Value(ref int)";
                public string Only(ref int a) => "Only(ref int)";
                public string Swap(ref int a, int b) => "Swap(ref int, int)";
                public string Swap(int a, ref int b) => "Swap(int, ref int)";
                public string Swap<T>(int a, int b) => "Swap<T>(int, int)";
                public string Many<T>(ref int a, int b) => "Many<T>(ref int, int)";
                public string Many<T>(int a, ref int b) => "Many<T>(int, ref int)";
                public string Many<T, U>(int a, int b) => "Many<T, U>(int, int)";
                public string Drop(ref int a, int b) => "Drop(ref int, int)";
                public string Drop(int a, ref int b) => "Drop(int, ref int)";
                public string Drop<T>(ref int a, ref int b) => "Drop<T>(ref int, ref int)";
                public string In(in int a) => "In(in int)";
                public string ReadOnly(ref readonly int a) => "ReadOnly(ref readonly int)";
            }
            public class Loose { }
            public class LooseHolder { public string Take(Loose item) => "Take(Lib.Loose)"; }
            public class LooseTaker { public string Take(global::Loose item) => "Take(global::Loose)"; }
            public interface ISum<T> where T : ISum<T> { static abstract string operator +(T a, T b); }
            public class Sum : ISum<Sum>
            {
                static string ISum<Sum>.operator +(Sum a, Sum b) => "Sum.ISum.+";
                public static string operator -(Sum a, Sum b) => "Sum.-";
                public static implicit operator string(Sum a) => "Sum.string";
                public static implicit operator int(Sum a) => "Sum.int".Length;
            }
            public interface ICast<T> where T : ICast<T>
            {
                static abstract explicit operator int(T a);
                static abstract explicit operator long(T a);
            }
            public class Cast : ICast<Cast>
            {
                static explicit ICast<Cast>.operator int(Cast a) => "Cast.int".Length;
                static explicit ICast<Cast>.operator long(Cast a) => "Cast.long".Length;
            }
            public class LibBin : IRepo<Loose> { string IRepo<Loose>.Get(int id) => "LibBin.Get"; }
            public class Bin : IRepo<global::Loose> { string IRepo<global::Loose>.Get(int id) => "Bin.Get"; }
            public class Holder { public string Take(Item item) => "Take(Lib.Item)"; }
            public interface IRepo<T> { string Get(int id); }
            public interface IMap<K, V> { string Get(K key); }
            public class Map : IMap<int, string> { string IMap<int, string>.Get(int key) => "Map.Get"; }
            public class Store : IStore, IRepo<int>, IRepo<string>
            {
                string IStore.Insert(object item) => "Store.Insert(object)";
                string IStore.Insert(string item) => "Store.Insert(string)";
                string IStore.Save() => "Store.Save";
                string IStore.Save<T>() => "Store.Save<T>";
                string IStore.Load() => "Store.Load";
                string IStore.Tag<T>(string value) => "Store.Tag<T>";
                string IStore.Tag(string value) => "Store.Tag";
                public string Mark<T>(string value) => "Mark<T>";
                public string Mark(string value) => "Mark";
                string IStore.Count => "Store.Count";
                string IRepo<int>.Get(int id) => "Store.IRepo<int>.Get";
                string IRepo<string>.Get(int id) => "Store.IRepo<string>.Get";
                public Store() { }
                public string One(int value) => "One";
                public string Many(System.Collections.Generic.List<int> values) => "Many<int>";
                public string Many(System.Collections.Generic.List<string> values) => "Many<string>";
                public string Echo<T>(T value) => "Echo<T>";
                public string Make<T>(T value) => "Make<T>(T)";
                public string Make<T>(int value) => "Make<T>(int)";
                public string Pick(int value) => "Pick(int)";
                public string Pick(string value) => "Pick(string)";
                public class Nested : IRepo<int>
                {
                    string IRepo<int>.Get(int id) => "Nested.Get";
                    public string Plain() => "Nested.Plain";
                }
            }
            public class Box : IRepo<int> { string IRepo<int>.Get(int id) => "Box.Get"; }
            public class Box<T> : IRepo<T> { string IRepo<T>.Get(int id) => "Box<T>.Get"; }
            public interface IDefaulted : IStore
            {
                string IStore.Load() => "IDefaulted.Load";
                abstract string IStore.Save();
                string Plain() => "IDefaulted.Plain";
            }
            public class Crate<T> : IRepo<int> { string IRepo<int>.Get(int id) => "Crate<T>.Get"; }
            public class Shelf : IRepo<Item> { string IRepo<Item>.Get(int id) => "Shelf.Get"; }
            public class Rack : IRepo<System.Collections.Generic.List<Item[]>>
            {
                string IRepo<System.Collections.Generic.List<Item[]>>.Get(int id) => "Rack.Get";
                public class Slot { }
            }
            public class Slots : IRepo<Rack.Slot> { string IRepo<Rack.Slot>.Get(int id) => "Slots.Get"; }
            public class Mixed : IRepo<Item>, IRepo<global::Other.Item>
            {
                string IRepo<Item>.Get(int id) => "Mixed.Get(Lib)";
                string IRepo<global::Other.Item>.Get(int id) => "Mixed.Get(Other)";
            }
            public interface IKeyed { string Key(); }
            public interface IKeyed<T> { string Key(); }
            public class Multi : IKeyed, IKeyed<int>
            {
                string IKeyed.Key() => "Multi.Key";
                string IKeyed<int>.Key() => "Multi.Key<int>";
            }
            public class Single : IKeyed { string IKeyed.Key() => "Single.Key"; }
            public interface IHas<T> { string Value { get; } }
            public class Twin : IHas<int>, IHas<string>
            {
                string IHas<int>.Value => "Twin.Value<int>";
                string IHas<string>.Value => "Twin.Value<string>";
            }
        }
        namespace Other { public class Item { } }
        public class Loose { }
        """;

    private const string AppSource = """
        namespace App
        {
            public interface ILoad { void Load(); }
            public class Box : ILoad { void ILoad.Load() { } }
            namespace Other { public class Box : ILoad { void ILoad.Load() { } } }
            namespace Lib { public class Map : global::Lib.IMap<int, string> { string global::Lib.IMap<int, string>.Get(int key) => ""; } }
            public interface IStore { void Insert(); }
            public class Store : IStore { void IStore.Insert() { } }
        }
        """;

    private readonly Library _library;

    public PeekIlExplicitImplementationTests(Library library) => _library = library;

    [Theory]
    // The runtime's spelling, as a stack frame writes it.
    [InlineData("Lib.Store.Lib.IStore.Load()", "Store.Load")]
    [InlineData("Lib.Store.Lib.IStore.Load", "Store.Load")]
    [InlineData("Lib.Store.Lib.IStore.get_Count()", "Store.Count")]
    [InlineData("Lib.Store.Lib.IRepo<System.Int32>.Get(System.Int32)", "Store.IRepo<int>.Get")]
    [InlineData("Lib.Store.Lib.IRepo<string>.Get(int)", "Store.IRepo<string>.Get")]
    [InlineData("Lib.Store+Nested.Lib.IRepo<System.Int32>.Get(System.Int32)", "Nested.Get")]
    [InlineData("Lib.Store.Nested.Lib.IRepo<int>.Get(int)", "Nested.Get")]
    [InlineData("Lib.Store.Lib.IStore.Insert(String item)", "Store.Insert(string)")]
    // Overloads by parameter type and by arity.
    [InlineData("Lib.Store.Lib.IStore.Insert(System.Object)", "Store.Insert(object)")]
    [InlineData("Lib.Store.Lib.IStore.Insert(string)", "Store.Insert(string)")]
    [InlineData("Lib.Store.Lib.IStore.Save<T>()", "Store.Save<T>")]
    [InlineData("Lib.Store.Lib.IStore.Save<T>", "Store.Save<T>")]
    [InlineData("Lib.Store.Lib.IStore.Save()", "Store.Save")]
    // The arity of the containing type: a backtick, type parameters, or left out where it names one type.
    [InlineData("Lib.Box.Lib.IRepo<int>.Get(int)", "Box.Get")]
    [InlineData("Lib.Box`1.Lib.IRepo<T>.Get(int)", "Box<T>.Get")]
    [InlineData("Lib.Box<T>.Lib.IRepo<T>.Get(int)", "Box<T>.Get")]
    [InlineData("Lib.Crate`1.Lib.IRepo<int>.Get(int)", "Crate<T>.Get")]
    // Overloads that differ in arity alone.
    [InlineData("Lib.Store.Lib.IStore.Tag(string)", "Store.Tag")]
    [InlineData("Lib.Store.Lib.IStore.Tag<T>(string)", "Store.Tag<T>")]
    [InlineData("Lib.Store.Lib.IStore.Tag(String value)", "Store.Tag")]
    [InlineData("Lib.Store.Lib.IStore.Tag<T>(String value)", "Store.Tag<T>")]
    [InlineData("Lib.Store.Lib.IStore.Tag[T](String value)", "Store.Tag<T>")]
    // Type arguments of the interface: with their namespace, by simple name, or left out where one interface fits.
    [InlineData("Lib.Shelf.Lib.IRepo<Lib.Item>.Get(int)", "Shelf.Get")]
    [InlineData("Lib.Shelf.Lib.IRepo<Item>.Get(int)", "Shelf.Get")]
    [InlineData("Lib.Shelf.Lib.IRepo.Get(int)", "Shelf.Get")]
    [InlineData("Lib.Shelf.Lib.IRepo`1.Get(int)", "Shelf.Get")]
    [InlineData("Lib.Box`1.Lib.IRepo.Get(int)", "Box<T>.Get")]
    [InlineData("Lib.Rack.Lib.IRepo<List<Lib.Item[]>>.Get(int)", "Rack.Get")]
    [InlineData("Lib.Slots.Lib.IRepo<Lib.Rack+Slot>.Get(int)", "Slots.Get")]
    [InlineData("Lib.Mixed.Lib.IRepo<Other.Item>.Get(int)", "Mixed.Get(Other)")]
    [InlineData("Lib.Mixed.Lib.IRepo<global::Other.Item>.Get(int)", "Mixed.Get(Other)")]
    [InlineData("Lib.Bin.Lib.IRepo<global::Loose>.Get(int)", "Bin.Get")]
    [InlineData("Lib.Bin.Lib.IRepo<Loose>.Get(int)", "Bin.Get")]
    [InlineData("Lib.LibBin.Lib.IRepo<Loose>.Get(int)", "LibBin.Get")]
    [InlineData("Lib.Multi.Lib.IKeyed.Key()", "Multi.Key")]
    [InlineData("Lib.Multi.Lib.IKeyed`1.Key()", "Multi.Key<int>")]
    // A default interface method.
    [InlineData("Lib.IDefaulted.Lib.IStore.Load()", "IDefaulted.Load")]
    // Documentation comment ids.
    [InlineData("M:Lib.Store.Lib#IStore#Load", "Store.Load")]
    [InlineData("M:Lib.Store.Lib#IStore#Insert(System.String)", "Store.Insert(string)")]
    [InlineData("M:Lib.Store.Lib#IStore#Save``1", "Store.Save<T>")]
    [InlineData("M:Lib.Store.Lib#IRepo{System#String}#Get(System.Int32)", "Store.IRepo<string>.Get")]
    [InlineData("M:Lib.Map.Lib#IMap{System#Int32,System#String}#Get(System.Int32)", "Map.Get")]
    [InlineData("Lib.Map.Lib.IMap<System.Int32,System.String>.Get(int)", "Map.Get")]
    [InlineData("M:Lib.Box`1.Lib#IRepo{T}#Get(System.Int32)", "Box<T>.Get")]
    [InlineData("M:Lib.Box.Lib#IRepo{System#Int32}#Get(System.Int32)", "Box.Get")]
    [InlineData("M:Lib.Store.Nested.Lib#IRepo{System#Int32}#Get(System.Int32)", "Nested.Get")]
    public void ExplicitImplementation_ReturnsItsIl(string symbol, string body)
        => Assert.Contains($"ldstr \"{body}\"", _library.Peek(symbol).Il, StringComparison.Ordinal);

    [Theory]
    [InlineData("System.Collections.Generic.List`1.System.Collections.IList.Add(System.Object)")]
    [InlineData("System.Collections.Generic.List<T>.System.Collections.IList.Add(object)")]
    [InlineData("System.Collections.Generic.List.System.Collections.IList.Add(object)")]
    [InlineData("M:System.Collections.Generic.List`1.System#Collections#IList#Add(System.Object)")]
    public void ExplicitImplementation_OfAFrameworkType_ReturnsItsIl(string symbol)
    {
        var result = _library.Peek(symbol);
        Assert.Contains("System.Collections.IList.Add", result.Il, StringComparison.Ordinal);
        Assert.Contains("IL_", result.Il, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("at System.Collections.Generic.List`1.System.Collections.IList.Add(Object item)", "System.Collections.IList.Add")]
    [InlineData("at Lib.Store.Lib.IStore.Insert(String item)", "Store.Insert(string)")]
    [InlineData("at Lib.Store.Lib.IRepo<System.String>.Get(Int32 id)", "Store.IRepo<string>.Get")]
    [InlineData("at Lib.Box`1.Lib.IRepo<T>.Get(Int32 id)", "Box<T>.Get")]
    [InlineData("at Lib.Store.Lib.IStore.get_Count()", "Store.Count")]
    [InlineData("at Lib.Indexed.Lib.IIndexed.get_Item(Int32 index)", "Indexed.get")]
    [InlineData("at Lib.Indexed.Lib.IIndexed.set_Item(Int32 index, String value)", "Indexed.set")]
    public void SymbolThatResolveStackTracePrints_ReturnsItsIl(string frame, string expected)
    {
        var printed = Assert.Single(ResolveStackTraceLogic.Execute(_library.Resolver, _library.Metadata, frame).Frames);
        Assert.Equal("metadata", printed.Origin);
        Assert.Contains(expected, _library.Peek(printed.Symbol).Il, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Lib.Box`1.Lib.IRepo<T>.Get(int)")]
    [InlineData("Lib.Store.Lib.IStore.get_Count()")]
    [InlineData("Lib.Indexed.Lib.IIndexed.set_Item(int, string)")]
    [InlineData("Lib.Indexed.get_Label()")]
    [InlineData("Lib.Store..ctor()")]
    [InlineData("Lib.Wrap..ctor(Lib.Item, ref int)")]
    [InlineData("Lib.Wrap.get_Item(Lib.Item)")]
    [InlineData("Lib.Wrap..ctor(out Lib.Item)")]
    [InlineData("Lib.Wrap..ctor(in int, Lib.Item)")]
    [InlineData("Lib.Wrap..ctor(ref readonly Lib.Item, int)")]
    [InlineData("Lib.Base..ctor(int)")]
    [InlineData("Lib.Store.Mark<T>(string)")]
    [InlineData("Lib.Sum.op_Subtraction")]
    [InlineData("Lib.Sum.op_Implicit")]
    [InlineData("M:Lib.Sum.op_Implicit(Lib.Sum)~System.Int32")]
    [InlineData("M:Lib.Sum.op_Implicit(Lib.Sum)~System.String")]
    [InlineData("Lib.Sum.Lib.ISum<Lib.Sum>.op_Addition")]
    [InlineData("Lib.Twin.Lib.IHas<string>.get_Value()")]
    public void SymbolThatPeekIlPrints_ReturnsTheSameIl(string symbol)
    {
        var first = _library.Peek(symbol);
        Assert.Equal(first.Il, _library.Peek(first.MethodFullName).Il);
    }

    [Theory]
    [InlineData("Lib.Store.Lib.IRepo.Get", "Lib.Store.Lib.IRepo<int>.Get(int)", "Lib.Store.Lib.IRepo<string>.Get(int)")]
    [InlineData("Lib.Store.Lib.IRepo.Get(int)", "Lib.Store.Lib.IRepo<int>.Get(int)", "Lib.Store.Lib.IRepo<string>.Get(int)")]
    [InlineData("Lib.Mixed.Lib.IRepo<Item>.Get(int)", "Lib.Mixed.Lib.IRepo<Lib.Item>.Get(int)", "Lib.Mixed.Lib.IRepo<Other.Item>.Get(int)")]
    [InlineData("Lib.Twin.Lib.IHas.get_Value", "Lib.Twin.Lib.IHas<System.Int32>.get_Value()", "Lib.Twin.Lib.IHas<System.String>.get_Value()")]
    [InlineData("Lib.Sum.op_Implicit(Lib.Sum)", "M:Lib.Sum.op_Implicit(Lib.Sum)~System.Int32", "M:Lib.Sum.op_Implicit(Lib.Sum)~System.String")]
    [InlineData("Lib.Cast.Lib.ICast.op_Explicit", "~System.Int32", "~System.Int64")]
    public void NameThatFitsSeveral_ListsNamesThatCanBeRead(string symbol, params string[] candidates)
    {
        var error = Assert.Throws<McpToolException>(() => _library.Peek(symbol));
        Assert.Equal(ToolErrorCode.AmbiguousMatch, error.Code);
        var listed = (IReadOnlyList<string>)error.Details!.GetType().GetProperty("candidates")!.GetValue(error.Details)!;
        Assert.Equal(candidates.Length, listed.Count);
        Assert.All(candidates, candidate => Assert.Contains(listed, name => name.EndsWith(candidate, StringComparison.Ordinal)));
        Assert.Equal(listed.Count, listed.Select(name => _library.Peek(name).Il).Distinct(StringComparer.Ordinal).Count());
    }

    // Without type parameters and ref kinds the request leaves something out for each of them (#866).
    [Theory]
    [InlineData("Lib.Passing.Run(int)", "Lib.Passing.Run<T>(int)", "Lib.Passing.Run(ref int)")]
    [InlineData("Lib.Passing.Run(Int32 a)", "Lib.Passing.Run<T>(int)", "Lib.Passing.Run(ref int)")]
    [InlineData("Lib.Passing.Run(int a)", "Lib.Passing.Run<T>(int)", "Lib.Passing.Run(ref int)")]
    [InlineData("Lib.Passing.Pair(int, int)", "Lib.Passing.Pair<T>(int, ref int)", "Lib.Passing.Pair(ref int, int)")]
    [InlineData("Lib.Passing.Pair(Int32 a, Int32 b)", "Lib.Passing.Pair<T>(int, ref int)", "Lib.Passing.Pair(ref int, int)")]
    [InlineData("Lib.Passing.Swap(int, int)", "Lib.Passing.Swap<T>(int, int)", "Lib.Passing.Swap(ref int, int)", "Lib.Passing.Swap(int, ref int)")]
    [InlineData("Lib.Passing.Swap(Int32 a, Int32 b)", "Lib.Passing.Swap<T>(int, int)", "Lib.Passing.Swap(ref int, int)", "Lib.Passing.Swap(int, ref int)")]
    // Only generic overloads fit, and not all of them differ in ref kinds alone.
    [InlineData("Lib.Passing.Many(int, int)", "Lib.Passing.Many<T>(ref int, int)", "Lib.Passing.Many<T>(int, ref int)", "Lib.Passing.Many<T, U>(int, int)")]
    [InlineData("Lib.Passing.Many(Int32 a, Int32 b)", "Lib.Passing.Many<T>(ref int, int)", "Lib.Passing.Many<T>(int, ref int)", "Lib.Passing.Many<T, U>(int, int)")]
    [InlineData("Lib.Passing.Many<T>(int, int)", "Lib.Passing.Many<T>(ref int, int)", "Lib.Passing.Many<T>(int, ref int)")]
    // The generic one leaves out more than each of the others.
    [InlineData("Lib.Passing.Drop(int, int)", "Lib.Passing.Drop(ref int, int)", "Lib.Passing.Drop(int, ref int)")]
    [InlineData("Lib.Passing.Drop(Int32 a, Int32 b)", "Lib.Passing.Drop(ref int, int)", "Lib.Passing.Drop(int, ref int)")]
    public void RequestThatFitsNoOverloadExactly_ListsThoseThatFit(string symbol, params string[] candidates)
        => NameThatFitsSeveral_ListsNamesThatCanBeRead(symbol, candidates);

    // resolve_stack_trace does not list choices, so it holds a frame to other rules than peek_il does a request.
    [Theory]
    [InlineData("at Lib.Store.Lib.IRepo.Get(Int32 id)", "unresolved")]
    [InlineData("at Lib.Shelf.Lib.IRepo.Get(Int32 id)", "unresolved")]
    [InlineData("at Lib.Slots.Lib.IRepo<Rack.Slot>.Get(Int32 id)", "metadata")]
    public void FrameWithAnIncompleteInterface_ResolvesAsBefore(string line, string origin)
    {
        var frame = Assert.Single(ResolveStackTraceLogic.Execute(_library.Resolver, _library.Metadata, line).Frames);
        Assert.Equal(origin, frame.Origin);
    }

    // Overloads that share their parameter names, and a nested type, whose metadata row has no namespace.
    [Theory]
    [InlineData("Lib.Store.Pick(int)", "Pick(int)")]
    [InlineData("Lib.Store.Pick(string)", "Pick(string)")]
    [InlineData("Lib.Store.Nested.Plain()", "Nested.Plain")]
    [InlineData("Lib.Store+Nested.Plain()", "Nested.Plain")]
    // The parameters as a stack frame writes them.
    [InlineData("Lib.Store.Pick(String value)", "Pick(string)")]
    [InlineData("Lib.Store.One(Int32 value)", "One")]
    [InlineData("Lib.Holder.Take(Item item)", "Take(Lib.Item)")]
    [InlineData("Lib.Indexed.get_Label()", "Label.get")]
    // Overloads that differ in arity alone.
    [InlineData("Lib.Store.Mark(string)", "Mark")]
    [InlineData("Lib.Store.Mark<T>(string)", "Mark<T>")]
    [InlineData("Lib.Store.Mark<T>", "Mark<T>")]
    [InlineData("Lib.Store.Mark(String value)", "Mark")]
    [InlineData("Lib.Store.Mark<T>(String value)", "Mark<T>")]
    [InlineData("Lib.Store.Mark[T](String value)", "Mark<T>")]
    [InlineData("Lib.LooseTaker.Take(global::Loose)", "Take(global::Loose)")]
    [InlineData("Lib.LooseTaker.Take(global::Loose item)", "Take(global::Loose)")]
    [InlineData("Lib.Holder.Take(Lib.Item item)", "Take(Lib.Item)")]
    [InlineData("Lib.Store.Many(List`1[System.String] values)", "Many<string>")]
    [InlineData("Lib.Store.Many(System.Collections.Generic.List<int> values)", "Many<int>")]
    [InlineData("Lib.Holder.Take(global::Lib.Item)", "Take(Lib.Item)")]
    // The type arguments a stack frame writes on the method.
    [InlineData("Lib.Store.Echo[Int32[]](Int32[] value)", "Echo<T>")]
    [InlineData("Lib.Store.Echo[List`1[Int32]](List`1 value)", "Echo<T>")]
    [InlineData("Lib.Store.Make<Boolean>(Int32 value)", "Make<T>(int)")]
    [InlineData("Lib.Store.Make[Boolean](Int32 value)", "Make<T>(int)")]
    [InlineData("Lib.Store.Make[Boolean] (Int32 value)", "Make<T>(int)")]
    [InlineData("Lib.Store.Echo<Lib.Item>(Lib.Item value)", "Echo<T>")]
    [InlineData("Lib.Store.Echo<Lib.Item>(Item value)", "Echo<T>")]
    [InlineData("Lib.Store.Echo<List<Lib.Item>>(List<Item> value)", "Echo<T>")]
    [InlineData("Lib.Store.Make[Boolean](Boolean value)", "Make<T>(T)")]
    [InlineData("Lib.Store.Make[T](T value)", "Make<T>(T)")]
    // Overloads that differ in type parameters and ref kinds, with what tells them apart.
    [InlineData("Lib.Passing.Run<T>(int)", "Run<T>(int)")]
    [InlineData("Lib.Passing.Run[T](Int32 a)", "Run<T>(int)")]
    [InlineData("Lib.Passing.Run(ref int)", "Run(ref int)")]
    [InlineData("Lib.Passing.Run(ref int a)", "Run(ref int)")]
    [InlineData("Lib.Passing.Run(Int32& a)", "Run(ref int)")]
    [InlineData("Lib.Passing.Pair(Int32 a, Int32& b)", "Pair<T>(int, ref int)")]
    [InlineData("Lib.Passing.Pair(ref int, int)", "Pair(ref int, int)")]
    // One overload leaves out less than each other one.
    [InlineData("Lib.Passing.Three(int)", "Three(int)")]
    [InlineData("Lib.Passing.Three(Int32 a)", "Three(int)")]
    [InlineData("Lib.Passing.Kind(int)", "Kind(ref int)")]
    [InlineData("Lib.Passing.Kind(Int32 a)", "Kind(ref int)")]
    [InlineData("Lib.Passing.Both(int, int)", "Both(int, ref int)")]
    [InlineData("Lib.Passing.Both(Int32 a, Int32 b)", "Both(int, ref int)")]
    [InlineData("Lib.Passing.Value(int)", "Value(int)")]
    [InlineData("Lib.Passing.Value(Int32 a)", "Value(int)")]
    // The ref kind may be left out where there is no other overload.
    [InlineData("Lib.Passing.Only(int)", "Only(ref int)")]
    [InlineData("Lib.Passing.Only(Int32 a)", "Only(ref int)")]
    [InlineData("Lib.Passing.In(Int32 a)", "In(in int)")]
    [InlineData("Lib.Passing.ReadOnly(Int32 a)", "ReadOnly(ref readonly int)")]
    [InlineData("Lib.IDefaulted.Plain()", "IDefaulted.Plain")]
    public void OrdinaryMethod_ReturnsItsOwnIl(string symbol, string body)
        => Assert.Contains($"ldstr \"{body}\"", _library.Peek(symbol).Il, StringComparison.Ordinal);

    [Theory]
    [InlineData("Lib.Store.Lib.IStore.Missing()")]
    [InlineData("Lib.Store.Lib.IStore.Load(int)")]
    [InlineData("Lib.Store.One(long)")]
    [InlineData("Lib.Store.One(Int64 value)")]
    [InlineData("Lib.Store.Pick(long)")]
    [InlineData("Lib.Store.Pick(int [])")]
    [InlineData("Lib.Store.Pick(int *)")]
    [InlineData("Lib.Map.Lib.IMap<int, string>.Get(long)")]
    // Short names are not completed: they could name another type's member.
    [InlineData("Store.IStore.Load()")]
    [InlineData("Lib.Store..ctor(int)")]
    // A constructor is not inherited.
    [InlineData("Lib.Derived..ctor(int)")]
    [InlineData("Lib.Holder.Take(Other.Item item)")]
    [InlineData("Lib.Box`2.Lib.IRepo<int>.Get(int)")]
    [InlineData("Lib.Store.Lib.IRepo<System.Int64>.Get(int)")]
    [InlineData("Lib.Shelf.Lib.IRepo<Other.Item>.Get(int)")]
    [InlineData("Lib.Rack.Lib.IRepo<List<Other.Item[]>>.Get(int)")]
    [InlineData("Lib.Slots.Lib.IRepo<Lib.Other.Slot>.Get(int)")]
    [InlineData("Lib.Slots.Lib.IRepo<Other.Lib.Rack.Slot>.Get(int)")]
    [InlineData("Lib.Slots.Lib.IRepo<Rack.Slot>.Get(int)")]
    [InlineData("Lib.LibBin.Lib.IRepo<global::Loose>.Get(int)")]
    [InlineData("Lib.LooseHolder.Take(global::Loose item)")]
    [InlineData("Lib.LooseHolder.Take(global::Loose)")]
    [InlineData("Lib.Store.Many(System.Collections.Generic.List<global::Int32>)")]
    [InlineData("Lib.Store.One<T>")]
    [InlineData("Lib.Store.One<T>(int)")]
    [InlineData("Lib.Store.Echo[Boolean](Int32 value)")]
    [InlineData("Lib.Store.Echo<Other.Item>(Lib.Item value)")]
    [InlineData("Lib.Store.Echo<global::Item>(Lib.Item value)")]
    [InlineData("Lib.Store.Echo<List<Other.Item>>(List<Lib.Item> value)")]
    [InlineData("Lib.Box.Lib.IRepo`2.Get(int)")]
    [InlineData("Lib.Single.Lib.IKeyed`1.Key()")]
    [InlineData("Lib.Store.Lib.IStore.Load<T>")]
    [InlineData("Store.IRepo.Get(int)")]
    [InlineData("M:Lib.Store.Lib#IStore#Missing")]
    [InlineData("M:Load")]
    public void NameThatNoImplementationHas_IsNotFound(string symbol)
    {
        var error = Assert.Throws<ArgumentException>(() => _library.Peek(symbol));
        Assert.Contains("not found", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Lib.IStore.Load()")]
    [InlineData("Lib.IDefaulted.Lib.IStore.Save()")]
    public void AbstractInterfaceMember_HasNoBody(string symbol)
    {
        var error = Assert.Throws<ArgumentException>(() => _library.Peek(symbol));
        Assert.Contains("has no body", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OverloadedExplicitImplementation_WithoutParameters_NamesTheOverloads()
    {
        var error = Assert.Throws<McpToolException>(() => _library.Peek("Lib.Store.Lib.IStore.Insert"));
        Assert.Equal(ToolErrorCode.AmbiguousMatch, error.Code);
        Assert.Contains("Insert(object)", error.Message, StringComparison.Ordinal);
        Assert.Contains("Insert(string)", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AssemblyReplacedOnDisk_IsNotRead()
    {
        // The metadata token of the loaded assembly can name another method in the new file.
        using var library = new Library();
        library.ReplaceOnDisk("namespace Lib { public class Store { public int Other() => 1; } }");

        var error = Assert.Throws<McpToolException>(() => library.Peek("Lib.Store.One(int)"));
        Assert.Contains("rebuild_solution", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AssemblyThatCannotBeReadAnymore_AsksForARebuild(bool deleted)
    {
        using var library = new Library();
        library.DamageOnDisk(deleted);

        var error = Assert.Throws<McpToolException>(() => library.Peek("Lib.Store.One(int)"));
        Assert.Contains("rebuild_solution", error.Message, StringComparison.Ordinal);
    }

    [ReplaceOpenFileFact]
    public void AssemblyReplacedAfterItWasRead_IsNotReadAgain()
    {
        using var library = new Library();
        Assert.Contains("One", library.Peek("Lib.Store.One(int)").Il, StringComparison.Ordinal);

        library.ReplaceOnDisk("namespace Lib { public class Store { public int Other() => 1; } }");

        var error = Assert.Throws<McpToolException>(() => library.Peek("Lib.Store.One(int)"));
        Assert.Contains("rebuild_solution", error.Message, StringComparison.Ordinal);
    }

    [ReplaceOpenFileFact]
    public void AssemblyReplacedWithTheSameTimestamp_IsReadAfterAReload()
    {
        using var library = new Library();
        Assert.Contains("One", library.Peek("Lib.Store.One(int)").Il, StringComparison.Ordinal);

        library.ReplaceOnDisk(
            "namespace Lib { public class Store { public string Other() => \"Other\"; } }", keepTimestamp: true);
        library.Load();

        Assert.Contains("ldstr \"Other\"", library.Peek("Lib.Store.Other()").Il, StringComparison.Ordinal);
    }

    // A build that replaces the library must not find it held by a call that is over (#802).
    [Theory]
    [InlineData("Lib.Store.One(int)", false)]
    [InlineData("Lib.Store.One(int)", true)]
    public void AfterACall_OnlyTheCacheHoldsTheFile(string symbol, bool replaced)
    {
        using var library = new Library();
        if (replaced)
        {
            library.ReplaceOnDisk("namespace Lib { public class Store { public int Other() => 1; } }");
            Assert.Throws<McpToolException>(() => library.Peek(symbol));
        }
        else
        {
            library.Peek(symbol);
        }

        library.DropFromCache();

        library.OpenExclusively();
    }

    [Fact]
    public void FullName_WinsOverALongerNameThatEndsInIt()
    {
        // App.Lib.Map, declared in source, also ends in "Lib.Map".
        Assert.Contains("Map.Get", _library.Peek("Lib.Map.Lib.IMap<int, string>.Get(int)").Il, StringComparison.Ordinal);
    }

    [Fact]
    public void FrameParametersThatFitTwoOverloads_NameBoth()
    {
        var error = Assert.Throws<McpToolException>(() => _library.Peek("Lib.Store.Many(List`1 values)"));
        Assert.Equal(ToolErrorCode.AmbiguousMatch, error.Code);
        Assert.Contains("Many(System.Collections.Generic.List<int>)", error.Message, StringComparison.Ordinal);
        Assert.Contains("Many(System.Collections.Generic.List<string>)", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ExplicitImplementationInSource_IsReportedAsSource()
    {
        var error = Assert.Throws<ArgumentException>(() => _library.Peek("App.Store.App.IStore.Insert()"));
        Assert.Contains("source symbol", error.Message, StringComparison.Ordinal);
    }

    /// <summary>The library compiled to a file, since the IL is read from disk, and a project that references it.</summary>
    public sealed class Library : IDisposable
    {
        private readonly string _directory = Directory.CreateTempSubdirectory("peek-il-").FullName;
        private readonly PEFileCache _peCache = new();
        private LoadedSolution _loaded = null!;

        public Library()
        {
            Compile(LibrarySource, Path.Combine(_directory, "Lib.dll"));
            Load();
        }

        /// <summary>Loads a project that references the library as it is on disk now.</summary>
        public void Load()
        {
            var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary);
            var path = Path.Combine(_directory, "Lib.dll");

            var id = ProjectId.CreateNewId();
            var solution = new AdhocWorkspace().CurrentSolution
                .AddProject(ProjectInfo
                    .Create(id, VersionStamp.Create(), "App", "App", LanguageNames.CSharp, compilationOptions: options)
                    .WithMetadataReferences(
                        [TestReferences.CoreLib, MetadataReference.CreateFromImage(File.ReadAllBytes(path), filePath: path)]))
                .AddDocument(DocumentId.CreateNewId(id), "App.cs", AppSource, filePath: "App/App.cs");
            _loaded = new LoadedSolution
            {
                Solution = solution,
                Compilations = new ConcurrentDictionary<ProjectId, Compilation>(
                    [KeyValuePair.Create(id, solution.GetProject(id)!.GetCompilationAsync().GetAwaiter().GetResult()!)]),
            };
            Resolver = new SymbolResolver(_loaded);
            Metadata = new MetadataSymbolResolver(_loaded, Resolver);
        }

        public SymbolResolver Resolver { get; private set; } = null!;

        public MetadataSymbolResolver Metadata { get; private set; } = null!;

        public void ReplaceOnDisk(string source, bool keepTimestamp = false)
        {
            var path = Path.Combine(_directory, "Lib.dll");
            var timestamp = File.GetLastWriteTimeUtc(path);
            File.Delete(path);
            Compile(source, path);
            File.SetLastWriteTimeUtc(path, keepTimestamp ? timestamp : timestamp.AddMinutes(1));
        }

        /// <summary>Cuts the library's file short, as an interrupted build can leave it, or deletes it.</summary>
        public void DamageOnDisk(bool delete)
        {
            var path = Path.Combine(_directory, "Lib.dll");
            var bytes = File.ReadAllBytes(path);
            File.Delete(path);
            if (!delete)
                File.WriteAllBytes(path, bytes[..(bytes.Length / 3)]);
        }

        public void DropFromCache() => _peCache.Invalidate(Path.Combine(_directory, "Lib.dll"));

        /// <summary>Throws when any handle on the library's file is left.</summary>
        public void OpenExclusively()
        {
            using var _ = new FileStream(Path.Combine(_directory, "Lib.dll"), FileMode.Open, FileAccess.Read, FileShare.None);
        }

        private static void Compile(string source, string path)
        {
            var emitted = CSharpCompilation
                .Create("Lib", [CSharpSyntaxTree.ParseText(source)], [TestReferences.CoreLib],
                    new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
                .Emit(path);
            Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics.Select(d => d.ToString())));
        }

        public IlPeekResult Peek(string symbol)
            => PeekIlLogic.Execute(_loaded, Resolver, Metadata, new IlDisassemblerAdapter(_peCache), symbol);

        public void Dispose()
        {
            _peCache.Dispose();
            Directory.Delete(_directory, recursive: true);
        }
    }
}
