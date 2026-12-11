using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Operations;
using RoslynCodeLens.Models;
using RoslynCodeLens.Tests.Fixtures;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests.Tools;

/// <summary>
/// Issue 618: <c>find_allocations</c>. Each method of <see cref="Source"/> is one case, analyzed as the only root
/// unless the test says otherwise. A case that must not be reported either sits beside a reported control in the same
/// method, or relies on <see cref="SourceCompiles"/> and on the method being analyzed.
/// </summary>
public class FindAllocationsToolTests
{
    private const string Source = """
        using System;
        using System.Collections;
        using System.Collections.Generic;
        using System.Diagnostics.CodeAnalysis;
        using System.Linq;
        using System.Linq.Expressions;
        using System.Text;
        using System.Threading.Tasks;

        namespace Alloc;

        public struct Plain { public int X; }
        public struct WithToString { public int X; public override string ToString() => "w"; }
        public enum Color { Red, Green }
        public sealed class Widget { public int Size; }
        public record Rec(int A);

        [AttributeUsage(AttributeTargets.All)]
        public class HotPathAttribute : Attribute { }
        public sealed class VeryHotAttribute : HotPathAttribute { }

        public static class ThrowHelper
        {
            [DoesNotReturn]
            public static void Throw(string message) => throw new InvalidOperationException(message);

            [DoesNotReturn]
            public static void ThrowList(List<int> xs)
            {
                var sb = new StringBuilder();
                foreach (var x in xs)
                    sb.Append(x);
                throw new InvalidOperationException(sb.ToString());
            }
        }

        public static class Chain
        {
            public static void Root(int i) { H1(); if (i < 0) throw Short(); }
            private static void H1() => H2();
            private static void H2() => H3();
            private static void H3() => H4();
            private static void H4() { if (Environment.TickCount < 0) throw Shared(); }
            private static Exception Short() => Shared();
            private static Exception Shared() { Leaf(); return new InvalidOperationException(); }
            private static void Leaf() { _ = new Widget(); }
        }

        public static class StringExt
        {
            public static int Twice(this string s) => s.Length * 2 + new Widget().Size;
            extension(string s)
            {
                public int Thrice() => s.Length * 3 + new Widget().Size;
                public int Len => new Widget().Size + s.Length;
            }
        }

        public static class IntExt
        {
            extension(int i)
            {
                public int Double() => i * 2;
            }
        }

        public sealed class Notifier
        {
            private string _f = "";
            public string First { get => _f; set { _f = value; _ = new object(); OnChanged(nameof(FullName)); } }
            public string FullName => $"{First}!";
            private void OnChanged(string name) { }
        }

        public class Cases
        {
            private int _field;
            private static void StaticM() { }
            private void InstanceM() { }
            private static void Sink(object o) { }
            private static void Take(params int[] xs) { }

            // ---- object ----
            public object ObjectClass() => new Widget();
            public Plain ObjectStruct() { var w = new Widget(); return new Plain(); }
            public Widget ObjectTargetTyped() { Widget w = new(); return w; }
            public object ObjectAnonymous() => new { A = 1 };
            public T ObjectTypeParameter<T>() where T : new() => new T();
            public T ObjectTypeParameterStruct<T>() where T : struct { var w = new Widget(); return new T(); }
            public Rec ObjectWith(Rec r) => r with { A = 2 };
            public Expression<Func<int, int>> ObjectExpressionTree(int k) => x => x + k + "a".Length + new Widget().Size;

            // ---- array ----
            public int[] ArrayExplicit(int n) => new int[n];
            public void ArrayParams() { Take(1, 2); Take(); }
            public static ReadOnlySpan<byte> ArrayConstantBytes { get { _ = new Widget(); return new byte[] { 1, 2, 3 }; } }
            public static ReadOnlySpan<int> ArrayConstantInts { get { _ = new Widget(); return new int[] { 1, 2, 3 }; } }
            public Span<byte> ArraySpanTarget() => new byte[] { 1, 2 };
            public int ArrayNonConstantReadOnlySpan(int a) { ReadOnlySpan<int> s = new int[] { a, 2 }; return s[0]; }
            public void ArrayCollectionExpressions(int a)
            {
                int[] x = [a, 2];
                List<int> y = [a];
                IEnumerable<int> u = [a];
                ReadOnlySpan<int> z = [a, 2];
                int[] v = [];
                IEnumerable<int> w = [];
                IReadOnlyList<int> r = [];
                ICollection<int> m = [];
            }
            public int ArrayCollectionExpressionSpread(List<int> list) { ReadOnlySpan<int> z = [.. list]; return z.Length; }

            // ---- boxing ----
            public object BoxingToObject(int i) => i;
            public IComparable BoxingToInterface(int i) => i;
            public string BoxingConcatWithToString(int i, WithToString w, int? n) => "a" + i + w + n;
            public string BoxingConcatWithoutToString(Plain p) => "a" + p;
            public string BoxingConcatTypeParameter<T>(T t) => "a" + t;
            public void BoxingReceiver(Plain p, Color c, WithToString w)
            {
                p.GetHashCode();
                c.ToString();
                p.GetType();
                w.ToString();
            }
            public int BoxingTypeParameterReceiver<T>(T t) => t.GetHashCode() + new Widget().Size;
            public Func<string> BoxingMethodGroupOnStruct(Plain p) => p.ToString;
            public void BoxingArgument(int i) => Sink(i);

            // ---- closure ----
            public Func<int> ClosureCapturesLocal() { var k = 1; return () => k; }
            public void ClosureNonCapturing()
            {
                Func<int> a = () => 1;
                Func<int> b = static () => 2;
                Func<int, int> c = x => x + 1;
                var w = new Widget();
            }
            public Func<int> ClosureCapturesThis() => () => _field;
            public Func<int> ClosureCapturesParameter(int p) => () => p;
            public void ClosureThroughLocalFunction(int k)
            {
                Func<int> capturing = () => Captures();
                Func<int> plain = () => Pure();
                int Captures() => k;
                int Pure() => 3;
            }
            public void ClosureNested(int k)
            {
                Func<int, Func<int>> outer = x => () => x;
            }
            public void ClosureStaticMethodGroup(List<int> list)
            {
                Action a = StaticM;
                Action<object> s = Sink;
                var c = (Action)StaticM;
                var w = new Widget();
            }
            public Action ClosureExplicitDelegate() => new Action(StaticM);
            public Action ClosureInstanceMethodGroup() => InstanceM;
            public Action ClosureLocalFunctionDelegate()
            {
                Action cached = StaticLocal;
                return Local;
                void Local() { }
                static void StaticLocal() { }
            }
            public Func<int> ClosureExtensionOnReceiver(string s) => s.Twice;
            public Func<string, int> ClosureExtensionStaticForm() { var w = new Widget(); return StringExt.Twice; }
            public int ClosureConstLocal(List<int> xs) { const int Max = 10; return xs.Where(x => x < Max).Count(); }
            public Action ClosureWrapsDelegate(Action a) => new Action(a);
            public Func<string> ClosureNameof(int k) { Func<string> f = () => nameof(k); var w = new Widget(); return f; }
            public void ClosureLocalFunctionKinds()
            {
                Func<int> viaStatic = () => Static();
                Func<int, int> viaNested = x => { int Inner() => x; return Inner(); };
                Func<int> viaRecursion = () => Even(3);
                var w = new Widget();
                static int Static() => 1;
                int Even(int n) => n <= 0 ? 0 : Odd(n - 1);
                int Odd(int n) => Even(n);
            }
            public Func<Func<int>> ClosureMethodReferenceToLocal(int k)
            {
                return () => Captures;
                int Captures() => k;
            }

            // ---- string ----
            public string StringConcatChain(string a, string b, string c) => a + b + c;
            public string StringConstant() { const string x = "a" + "b"; var w = new Widget(); return x; }
            public string StringConstantInterpolated() { const string c = "c"; var s = $"x{c}"; var w = new Widget(); return s; }
            public string StringCompoundOperands(string s, int i, string a, string b) { s += i; s += a + b; s += $"z{i}"; return s; }
            public string StringCompound(string s, string x) { s += x; return s; }
            public string StringInterpolated(int i) => $"x{i}";
            public void StringHandler(StringBuilder sb, int i) { sb.Append($"x{i}"); var w = new Widget(); }
            public FormattableString StringFormattable(int i) => $"x{i}";
            public string StringInterpolatedInConcat(int i, string s) => $"x{i}" + s;
            public object StringInterpolationToObject(int i) => $"x{i}";
            public FormattableString StringFormattableHole(int i) => $"id {i}";
            public void StringHandlerAddition(StringBuilder sb, int x, int y) { sb.Append($"a{x}" + $"b{y}"); _ = new Widget(); }

            // ---- linq ----
            public int LinqWhere(List<int> xs) => xs.Where(x => x > 1).Count();
            public List<int> LinqToList(int[] xs) => xs.ToList();
            public IEnumerable<int> LinqQuery(List<int> list, int k) => from v in list where v > k select v;
            public IEnumerable<int> LinqNonAllocating(List<int> xs) { var e = Enumerable.Empty<int>(); var a = xs.AsEnumerable(); _ = new Widget(); return e; }

            // ---- foreach ----
            public int ForeachInterface(IEnumerable<int> seq) { var t = 0; foreach (var x in seq) t += x; return t; }
            public int ForeachNotReported(List<int> list, int[] arr, string str, Span<int> span)
            {
                var t = 0;
                foreach (var x in list) t += x;
                foreach (var x in arr) t += x;
                foreach (var c in str) t += c;
                foreach (var x in span) t += x;
                return t + new Widget().Size;
            }
            public int ForeachCastArray(int[] arr) { var t = 0; foreach (var x in (IEnumerable<int>)arr) t += x; return t; }
            public async Task ForeachAwait(IAsyncEnumerable<int> xs) { await foreach (var x in xs) { } }
            public int ForeachOverLinq(List<int> xs) { var t = 0; foreach (var x in xs.Where(v => v > 0)) t += x; return t; }
            public int ForeachOverSourceIterator() { var t = 0; foreach (var x in Iterator()) t += x; _ = new Widget(); return t; }
            public int ForeachOverAsEnumerable(List<int> xs) { var t = 0; foreach (var x in xs.AsEnumerable()) t += x; return t; }
            public int ForeachOverOrderBy(List<int> xs) { var t = 0; foreach (var x in xs.OrderBy(v => v)) t += x; return t; }
            public int ForeachOverDefaultIfEmpty(List<int> xs) { var t = 0; foreach (var x in xs.DefaultIfEmpty(0)) t += x; return t; }
            public int ForeachOverConcat(List<int> xs, int[] ys) { var t = 0; foreach (var x in xs.Concat(ys)) t += x; return t; }
            public int ForeachOverOfType(List<int> xs) { var t = 0; foreach (var x in xs.OfType<int>()) t += x; return t; }
            public int ForeachOverTake(int n) { var t = 0; foreach (var x in Enumerable.Range(0, n).Take(n)) t += x; return t; }
            public int ForeachOverVirtualIterator() { var t = 0; foreach (var x in VirtualItems()) t += x; return t; }
            public virtual IEnumerable<int> VirtualItems() { yield return 1; }
            public async Task ForeachAwaitSourceIterator() { await foreach (var x in AsyncItems()) { } }
            private static async IAsyncEnumerable<int> AsyncItems() { await Task.Yield(); yield return 1; }

            // ---- async / iterator ----
            public async Task AsyncTask() => await Task.Yield();
            public async Task<int> AsyncTaskOfT() { await Task.Yield(); return 1; }
            public async ValueTask AsyncValueTask() { await Task.Yield(); var w = new Widget(); }
            public Func<Task> AsyncLambda() => static async () => await Task.Yield();
            public async ValueTask<int> AsyncValueTaskOfT() { await Task.Yield(); return 1; }
            public async void AsyncVoid() { await Task.Yield(); }
            public Func<ValueTask> AsyncValueTaskLambda() => static async () => await Task.Yield();
            public IEnumerable<int> Iterator() { yield return 1; }

            // ---- range ----
            public int RangeArrayAndString(int[] a, string s) => a[1..].Length + s[..2].Length;
            public int RangeSpan(Span<int> sp) => sp[1..].Length + new Widget().Size;
            public int RangeList(List<int> list) => list[1..].Count;
            public Widget IndexFromEnd(Shelf shelf) => shelf[^1];

            public int BoxingExtensionBlockOnStruct(int x) => x.Double() + new Widget().Size;

            // ---- throw paths ----
            public Widget ThrowHotFrame(Dictionary<int, Widget> map, int id)
            {
                if (!map.TryGetValue(id, out var w))
                {
                    var near = map.Keys.Where(k => k == id).Count();
                    throw new KeyNotFoundException(near.ToString());
                }
                return w;
            }
            public Func<int>? ThrowHotLocalFunctionFrame(int id)
            {
                if (id < 0)
                {
                    Func<int> f = Local;
                    throw new ArgumentException(f.ToString());
                }
                return null;
                int Local() => id;
            }
            public void ThrowColdFrames(int i)
            {
                try { StaticM(); }
                catch (Exception ex) { Func<string> f = () => ex.Message; Sink(f); }
                if (i < 0)
                {
                    var label = i.ToString();
                    Func<string> g = () => label;
                    throw new ArgumentException(g());
                }
            }
            public void ThrowExpressionTreeCapture(int id)
            {
                if (id < 0)
                    throw new ArgumentException(DescribeTree(() => id));
            }
            private static string DescribeTree(Expression<Func<int>> e) => "";
            public void ThrowViaColdCalleeClosure(int id) { if (id < 0) FailWith(id); }
            [DoesNotReturn]
            private static void FailWith(int id) { Func<int> f = () => id; throw new ArgumentException(f().ToString()); }
            public Widget ThrowNestedLocalHelpers(Dictionary<int, Widget> map, int id)
            {
                if (!map.TryGetValue(id, out var w))
                    throw Outer();
                return w;
                Exception Outer() => Inner();
                Exception Inner() => new KeyNotFoundException();
            }
            public void ThrowClosureOverThis(int i)
            {
                if (i < 0)
                {
                    Func<int> f = () => _field;
                    throw new ArgumentException(f().ToString());
                }
            }
            public Widget ThrowLocalHelper(Dictionary<int, Widget> map, int id)
            {
                if (!map.TryGetValue(id, out var w))
                    throw NotFound();
                return w;
                Exception NotFound() => new KeyNotFoundException($"Id {id}");
            }
            public Widget ThrowLocalHelperClosure(Dictionary<int, Widget> map, int id)
            {
                if (!map.TryGetValue(id, out var w))
                    throw NotFound();
                return w;
                Exception NotFound() { Func<int> f = () => id; return new KeyNotFoundException(); }
            }
            public int LocalHotAndCold(int i)
            {
                if (i < 0)
                    throw new ArgumentException(Make().ToString());
                return Make().Size;
                Widget Make() => new Widget();
            }
            public void ThrowViaHelper(List<int> xs) { if (xs.Count == 0) ThrowHelper.ThrowList(xs); }
            public void ThrowSwitchSectionLocalClosure(int k)
            {
                switch (k)
                {
                    case 0:
                        return;
                    default:
                        var name = k.ToString();
                        Func<string> f = () => name;
                        throw new ArgumentException(f());
                }
            }
            public void ThrowAfterLoop(List<Widget> buffer, int n)
            {
                var i = 0;
                while (i++ < n)
                    buffer.Add(new Widget());
                throw new InvalidOperationException();
            }
            public void ThrowOperand(int i) => throw new InvalidOperationException($"bad {i}");
            public void ThrowBlock(int i)
            {
                var w = new Widget();
                if (i > 0)
                {
                    var m = "bad " + i.ToString();
                    throw new InvalidOperationException(m);
                }
            }
            public Widget ThrowBlockWithEarlyExit(int i)
            {
                if (i > 0)
                {
                    if (i > 5) return new Widget();
                    throw new InvalidOperationException();
                }
                return null!;
            }
            public void ThrowCatch(int i)
            {
                try { StaticM(); }
                catch (Exception ex) when (ex.Message != $"x{i}") { var s = "caught " + ex.Message; }
            }
            public void ThrowSwitchSection(int k)
            {
                switch (k)
                {
                    case 1:
                        var m = "a" + k.ToString();
                        throw new InvalidOperationException(m);
                    default:
                        var w = new Widget();
                        break;
                }
            }
            public void ThrowDoesNotReturn(int i) { if (i > 0) ThrowHelper.Throw($"bad {i}"); }
            public void ThrowColdCallee(int i) { if (i > 0) throw MakeError(i); }
            private static Exception MakeError(int i) => new InvalidOperationException(Describe(i));
            private static string Describe(int i) => "e" + i.ToString();
            public void ThrowHotAndCold(int i) { var x = Shared(); if (i > 0) throw new InvalidOperationException(Shared().ToString()); }
            private static Widget Shared() => new Widget();

            // ---- transitive ----
            public int TransitiveRoot() => LevelA() + 1;
            private int LevelA() => LevelB();
            private int LevelB() => new Widget().Size;
            public int Recursive(int n) => n <= 0 ? new Widget().Size : Recursive(n - 1);

            // ---- callees ----
            private Widget Prop { get => new Widget(); set { _ = new int[1]; } }
            private Widget this[int i] => new Widget();
            public void CalleeProperty() { var p = Prop; Prop = p; var x = this[0]; }
            public Holder CalleeConstructor() => new Holder();
            public Derived CalleeBaseConstructor() => new Derived(1);
            public ImplicitCtor CalleeImplicitConstructor() => new ImplicitCtor();
            public Primary CalleePrimaryConstructor() => new Primary(3);
            public Money CalleeOperators(Money a, Money b) { var c = a + b; int v = c; return c; }
            public int CalleeForeach(Bag bag) { var t = 0; foreach (var x in bag) t += x; return t; }
            public int CalleeExtensions(string s) => s.Twice() + s.Thrice() + s.Len;
            public int CalleeLocalFunction() { return Local(); static int Local() => new Widget().Size; }
            public int CalleeVirtual(IShape shape) => shape.Area();
            public int CalleePartial(PartialHost host) => host.Compute();
            public Widget CalleePartialProperty(PartialProps p) => p.Item;
            public IEnumerable<int> CalleeMethodGroup(List<string> xs) => xs.Select(ParseIt);
            private static int ParseIt(string s) => new Widget().Size + s.Length;
        }

        public class Holder
        {
            private readonly List<int> _items = new();
            public Holder() { }
            public Holder(int x) : this() { }
        }

        public class BaseWithAlloc { public BaseWithAlloc() { _ = new Widget(); } }
        public class Derived : BaseWithAlloc { public Derived(int x) { } }
        public class ImplicitCtor : BaseWithAlloc { private readonly int[] _buffer = new int[8]; }
        public class Primary(int size) { private readonly int[] _data = new int[size]; }

        public readonly struct Money
        {
            public readonly int Value;
            public Money(int v) { Value = v; }
            public static Money operator +(Money a, Money b) { _ = new Widget(); return new Money(a.Value + b.Value); }
            public static implicit operator int(Money m) { _ = new int[1]; return m.Value; }
        }

        public sealed class Bag
        {
            public Enumerator GetEnumerator() => new Enumerator(new Widget());
            public struct Enumerator
            {
                private readonly Widget _w;
                public Enumerator(Widget w) { _w = w; }
                public int Current => 0;
                public bool MoveNext() => false;
            }
        }

        public sealed class Shelf
        {
            public int Count => 1;
            public Widget this[int i] { get { return new Widget(); } }
        }

        public partial class PartialHost { public partial int Compute(); }
        public partial class PartialProps { public partial Widget Item { get; } }
        public partial class PartialProps { public partial Widget Item { get => new Widget(); } }
        public partial class PartialHost { public partial int Compute() => new Widget().Size; }

        public interface IShape { int Area(); }
        public sealed class Square : IShape { public int Area() => new Widget().Size; }

        public class Hot
        {
            [HotPath] public int Marked() => new Widget().Size;
            [VeryHot] public int MarkedBySubclass() => new int[1].Length;
            [HotPath] public Widget MarkedProperty => new Widget();
            public int Unmarked() => new Widget().Size;
        }

        public static class Statics
        {
            private static readonly Func<int> s_cached;
            static Statics() { s_cached = () => 1; }
        }

        public static class StaticLambdaStatics
        {
            private static readonly Func<int> s_cached;
            static StaticLambdaStatics() { s_cached = static () => 1; }
        }

        public static class GenericLocal
        {
            public static int Count(List<int> xs)
            {
                return N(xs);
                static int N<T>(List<T> items) => items.Count(x => x is not null);
            }
        }
        """;

    /// <summary>Callee member kinds beyond methods, constructor chains and records.</summary>
    private const string MoreSource = """
        using System;
        using System.Collections.Generic;
        using System.Runtime.CompilerServices;
        using System.Threading.Tasks;

        namespace More;

        public struct Pair
        {
            public int A, B;
            public void Deconstruct(out int a, out int b) { _ = new object(); a = A; b = B; }
        }

        public sealed class Counter
        {
            public static Counter operator ++(Counter c) { _ = new int[1]; return c; }
            public static Counter operator -(Counter c) { _ = new object[1]; return c; }
        }

        public sealed class Source
        {
            private EventHandler? _handler;
            public event EventHandler Changed
            {
                add { _handler = (EventHandler?)Delegate.Combine(_handler, value); _ = new object(); }
                remove { _ = new int[1]; }
            }
        }

        public sealed class Awaitable { public Awaiter GetAwaiter() => new Awaiter(new object()); }

        public readonly struct Awaiter : INotifyCompletion
        {
            private readonly object _state;
            public Awaiter(object state) { _state = state; }
            public bool IsCompleted => true;
            public void GetResult() { }
            public void OnCompleted(Action continuation) { }
        }

        public record BaseRecord(int X) { public List<int> Items { get; } = new(); }
        public record DerivedRecord(int X, string Y) : BaseRecord(X);

        public class BaseService { private readonly List<int> _items = new(); }
        public class Service(int x) : BaseService { public int X => x; }
        public record PlainBase { public List<int> Items { get; } = new(); }
        public record PositionalOnPlainBase(int X) : PlainBase;

        public struct BaseCaller
        {
            public override string ToString() => base.ToString() ?? "";
            public override int GetHashCode() => base.GetHashCode();
        }

        public struct InitStruct
        {
            public object O = new();
            public InitStruct(int x) { }
        }

        public class Chained
        {
            private readonly int[] _a = new int[2];
            public Chained() { }
            public Chained(int x) : this() { }
        }

        public class Props
        {
            private int _v;
            public int Value { get { _ = new object(); return _v; } set { _v = value; _ = new int[1]; } }
        }

        public enum Flag : byte { A, B }

        public static class Spans
        {
            public static ReadOnlySpan<Flag> Flags { get { _ = new object(); return new Flag[] { Flag.A, Flag.B }; } }
            public static ReadOnlySpan<string> Names => new string[] { "a" };
        }

        public class Uses
        {
            public int Deconstructs(Pair p) { var (a, b) = p; return a + b; }
            public int Matches(object o) => o is Pair(var a, var b) ? a + b : 0;
            public Counter Ops(Counter c) { c++; return -c; }
            public void Subscribes(Source s) { s.Changed += StaticHandler; }
            public void Unsubscribes(Source s) { s.Changed -= StaticHandler; }
            public void Writes(Props p) { p.Value++; (p.Value, var y) = (1, 2); }
            private static void StaticHandler(object? sender, EventArgs e) { }
            public async Task Awaits(Awaitable a) => await a;
            public DerivedRecord MakeRecord() => new DerivedRecord(1, "y");
            public Chained MakeChained() => new Chained(1);
            public Service MakeService() => new Service(1);
            public InitStruct MakeDefaultStruct() { _ = new int[1]; return new InitStruct(); }
            public InitStruct MakeInitStruct() => new InitStruct(1);
            public bool SameRecord(DerivedRecord a, DerivedRecord b) { _ = new int[1]; return a == b && a.Equals(b) && a.ToString() != "" && a.GetHashCode() != 0; }
            public PositionalOnPlainBase MakePositional() => new PositionalOnPlainBase(1);
            public void Bump(Props p) { p.Value += 1; }
            public int Locals()
            {
                return 0;
                async Task L() => await Task.Yield();
                IEnumerable<int> I() { yield return 1; }
            }
            public IEnumerable<int> IteratorProperty { get { yield return 1; } }
            public void WritesRef(RefHolder h) { h.Value = 1; h[0] = 2; }
            public void WritesLast(Ring r) { r[^1] = 7; }
            public int ReadsLast(Ring r) => r[^1];
            public void BumpsLast(Ring r) { r[^1] += 1; }
            public Ring MakeRing() => new Ring { [^1] = 7 };
            public ChainedStruct MakeChainedStruct() => new ChainedStruct(1);
            public ExplicitDefaultStruct MakeExplicitDefaultStruct() => new ExplicitDefaultStruct(1);
            public ImplicitDerived MakeImplicitDerived() => new ImplicitDerived();
            public PrimaryDerived MakePrimaryDerived() => new PrimaryDerived(1);
            public OptionalOnlyDerived MakeOptionalOnlyDerived() => new OptionalOnlyDerived();
            public PrivateDefaultDerived MakePrivateDefaultDerived() => new PrivateDefaultDerived();
            public PriorityDerived MakePriorityDerived() => new PriorityDerived();
            public LowPriorityDerived MakeLowPriorityDerived() => new LowPriorityDerived();
            public OptionalAndParamsDerived MakeOptionalAndParamsDerived() => new OptionalAndParamsDerived();
            public OptionalAndParamsExplicit MakeOptionalAndParamsExplicit() => new OptionalAndParamsExplicit();
            public ParamsOnlyDerived MakeParamsOnlyDerived() => new ParamsOnlyDerived();
        }

        public class RefHolder
        {
            private int _v;
            public ref int Value { get { _ = new object(); return ref _v; } }
            public ref int this[int i] { get { _ = new int[1]; return ref _v; } }
        }

        public class Ring
        {
            public int Count { get { _ = new long[1]; return 4; } }
            public int this[int i] { get { _ = new object(); return 0; } set { _ = new int[1]; } }
        }

        public struct ChainedStruct
        {
            public object O = new();
            public ChainedStruct(int x) : this() { }
        }

        public struct ExplicitDefaultStruct
        {
            public object O = new();
            public ExplicitDefaultStruct() { _ = new int[1]; }
            public ExplicitDefaultStruct(int x) : this() { }
        }

        public class OverloadedBase
        {
            public OverloadedBase() { _ = new object(); }
            public OverloadedBase(int n = 1) { _ = new int[n]; }
        }

        public class ImplicitDerived : OverloadedBase { }
        public class PrimaryDerived(int x) : OverloadedBase { public int X => x; }
        public class OptionalOnlyBase { public OptionalOnlyBase(int n = 1) { _ = new int[n]; } }
        public class OptionalOnlyDerived : OptionalOnlyBase { }

        public class PrivateDefaultBase
        {
            private PrivateDefaultBase() { _ = new object(); }
            protected PrivateDefaultBase(params int[] xs) { _ = new long[1]; }
        }

        public class PrivateDefaultDerived : PrivateDefaultBase { }

        public class PriorityBase
        {
            public PriorityBase() { _ = new object(); }
            [OverloadResolutionPriority(1)] public PriorityBase(int n = 1) { _ = new int[n]; }
        }

        public class PriorityDerived : PriorityBase { }

        public class LowPriorityBase
        {
            [OverloadResolutionPriority(-1)] public LowPriorityBase() { _ = new object(); }
            public LowPriorityBase(int n = 1) { _ = new int[n]; }
            public LowPriorityBase(params long[] xs) { _ = new long[1]; }
        }

        public class LowPriorityDerived : LowPriorityBase { }

        public class OptionalAndParamsBase
        {
            public OptionalAndParamsBase(int n = 1) { _ = new int[n]; }
            public OptionalAndParamsBase(params long[] xs) { _ = new long[1]; }
        }

        public class OptionalAndParamsDerived : OptionalAndParamsBase { }

        // The compiler binds this explicit base() call, so it shows which constructor the implicit one runs.
        public class OptionalAndParamsExplicit : OptionalAndParamsBase { public OptionalAndParamsExplicit() : base() { } }

        public class ParamsOnlyBase { public ParamsOnlyBase(params long[] xs) { _ = new long[1]; } }
        public class ParamsOnlyDerived : ParamsOnlyBase { }

        public static class Depth
        {
            public static void Root(bool fail) { Middle(); if (fail) throw Shared(); }
            private static void Middle() => Shared();
            private static Exception Shared() { Leaf(); return new InvalidOperationException(); }
            private static void Leaf() { _ = new int[1]; }
        }

        public static class Handlers
        {
            private static Func<object>? s_factory;
            private static string s_last = "";

            public static Func<object> Factory()
            {
                try { return s_factory!; }
                catch (InvalidOperationException e) { s_last = e.Message + "!"; return () => new List<int>(); }
            }

            public static Func<Task<object>> AsyncFactory()
            {
                try { return null!; }
                catch (InvalidOperationException) { return async () => { await Task.Yield(); return new List<int>(); }; }
            }

            public static Func<object> LocalFunctionFactory()
            {
                try { return s_factory!; }
                catch (InvalidOperationException) { return Local; }
                object Local() => new List<int>();
            }

            public static Func<object> NestedLocalFunctionFactory()
            {
                try { return s_factory!; }
                catch (InvalidOperationException) { return Local; object Local() => new List<int>(); }
            }

            public static Func<object> ColdLocalFunctionFactory()
            {
                try { return s_factory!; }
                catch (InvalidOperationException) { return Make(); }
                Func<object> Make() => () => new List<int>();
            }

            public static Func<object> ThrowingFactory()
            {
                try { return s_factory!; }
                catch (InvalidOperationException) { return () => throw new ArgumentException(); }
            }

            public static Func<object> NestedInColdLocalFunctionFactory()
            {
                try { return s_factory!; }
                catch (InvalidOperationException) { return Outer(); }
                Func<object> Outer() { Direct(); return () => Inner(); void Direct() => _ = new object[1]; object Inner() => new List<int>(); }
            }

            private static Func<Exception>? s_again;

            public static void Rearm(bool fail)
            {
                if (fail) throw Make();
                s_again?.Invoke();
                Exception Make() { s_again = () => Make(); return new InvalidOperationException(); }
            }

            public static int Validate(int id)
            {
                if (id < 0) throw new ArgumentException(string.Join(",", Values()));
                return id;
                IEnumerable<int> Values() { yield return 1; }
            }

            public static Func<object> MethodGroupFactory()
            {
                try { return s_factory!; }
                catch (InvalidOperationException) { return new Func<object>(MakeList); }
            }

            public static Func<object> DoesNotReturnMethodGroup() => new Func<object>(Fail);

            public static Func<object> ColdLocalMethodGroupFactory()
            {
                try { return s_factory!; }
                catch (InvalidOperationException) { return Make(); }
                Func<object> Make() => new Func<object>(MakeList);
            }

            public static Func<object> ColdCallerFactory()
            {
                try { return s_factory!; }
                catch (InvalidOperationException) { return MakeFactory(); }
            }

            private static Func<object> MakeFactory() => new Func<object>(MakeList);

            private static object MakeList() => new List<int>();

            [System.Diagnostics.CodeAnalysis.DoesNotReturn]
            private static object Fail() { _ = new object[1]; throw new InvalidOperationException(); }
        }

        public sealed class Bag : IEnumerable<int>
        {
            public IEnumerator<int> GetEnumerator() { _ = new object(); yield return 1; }
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() { _ = new int[1]; return GetEnumerator(); }
        }

        public sealed class StaticAndInstance
        {
            private static readonly object s_gate;
            static StaticAndInstance() { s_gate = new object(); }
            public StaticAndInstance() { _ = new int[1]; }
        }

        public static class RefOverloads
        {
            public static object Run(int n) => new object();
            public static object Run(ref int n) => new int[n];
        }

        public static class StaticsMore
        {
            private static readonly Action s_action;
            static StaticsMore() { s_action = Helper; }
            private static void Helper() { }
        }
        """;

    private static readonly Lazy<(LoadedSolution Loaded, SymbolResolver Resolver)> MoreWorkspace = new(() => Load(MoreSource));

    private static readonly Lazy<(LoadedSolution Loaded, SymbolResolver Resolver)> Workspace = new(() => Load(Source));

    private static (LoadedSolution Loaded, SymbolResolver Resolver) Load(string source, LanguageVersion? version = null)
    {
        var workspace = RenameTestWorkspace.Create(
            RenameTestWorkspaceOptions.FrameworkReferences | RenameTestWorkspaceOptions.PreviewLanguage,
            ("/src/Alloc/Cases.cs", source));
        return version is null ? workspace : WithLanguageVersion(workspace, version.Value);
    }

    private static (LoadedSolution Loaded, SymbolResolver Resolver) WithLanguageVersion(
        (LoadedSolution Loaded, SymbolResolver Resolver) workspace, LanguageVersion version)
    {
        var project = workspace.Loaded.Solution.Projects.Single();
        var options = ((CSharpParseOptions)project.ParseOptions!).WithLanguageVersion(version);
        var solution = project.WithParseOptions(options).Solution;
        var compilations = new System.Collections.Concurrent.ConcurrentDictionary<ProjectId, Compilation>();
        compilations[project.Id] = solution.GetProject(project.Id)!.GetCompilationAsync().GetAwaiter().GetResult()!;
        var loaded = new LoadedSolution { Solution = solution, Compilations = compilations };
        return (loaded, new SymbolResolver(loaded));
    }

    private static FindAllocationsResult Run(
        string? symbol = null,
        string? scope = null,
        string? hotPathAttribute = null,
        bool transitive = false,
        int maxDepth = 5,
        bool includeThrowPaths = false,
        (LoadedSolution Loaded, SymbolResolver Resolver)? workspace = null)
    {
        var (loaded, resolver) = workspace ?? Workspace.Value;
        var result = FindAllocationsLogic.Execute(
            loaded,
            resolver,
            new FindAllocationsOptions(symbol, scope, hotPathAttribute, transitive, maxDepth, includeThrowPaths, MaxMethods: 500));
        Assert.NotNull(result);
        return result;
    }

    private static List<AllocationSite> Sites(string method, bool transitive = false, bool includeThrowPaths = false)
    {
        var result = Run("Cases." + method, transitive: transitive, includeThrowPaths: includeThrowPaths);
        Assert.True(result.MethodsAnalyzed >= 1, $"{method} was not analyzed");
        return result.Sites.ToList();
    }

    private static List<string> Kinds(string method, bool transitive = false, bool includeThrowPaths = false)
        => Sites(method, transitive, includeThrowPaths).Select(s => s.Kind).ToList();

    private static List<string> Errors(LoadedSolution loaded)
        => loaded.Compilations.Values
            .SelectMany(c => c.GetDiagnostics())
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.ToString())
            .ToList();

    [Fact]
    public void SourceCompiles() => Assert.Empty(Errors(Workspace.Value.Loaded));

    // ---- object ----

    [Theory]
    [InlineData("ObjectClass", "Alloc.Widget")]
    [InlineData("ObjectTargetTyped", "Alloc.Widget")]
    [InlineData("ObjectAnonymous", "<anonymous type: int A>")]
    [InlineData("ObjectTypeParameter", "T")]
    [InlineData("ObjectWith", "Alloc.Rec")]
    public void Object_IsReported(string method, string type)
    {
        var site = Assert.Single(Sites(method));
        Assert.Equal("object", site.Kind);
        Assert.Equal(type, site.Type);
        Assert.False(site.InThrowPath);
    }

    [Theory]
    [InlineData("ObjectStruct")]
    [InlineData("ObjectTypeParameterStruct")]
    public void Object_ValueTypeIsNotReported(string method)
    {
        // The Widget beside it is the control: the method was walked.
        var site = Assert.Single(Sites(method));
        Assert.Equal("Alloc.Widget", site.Type);
    }

    [Fact]
    public void Object_ExpressionTreeIsReportedAndItsBodyIsNot()
    {
        var site = Assert.Single(Sites("ObjectExpressionTree"));
        Assert.Equal("object", site.Kind);
        Assert.StartsWith("System.Linq.Expressions.Expression<", site.Type, StringComparison.Ordinal);
    }

    // ---- array ----

    [Fact]
    public void Array_Explicit()
    {
        var site = Assert.Single(Sites("ArrayExplicit"));
        Assert.Equal("array", site.Kind);
        Assert.Equal("int[]", site.Type);
    }

    [Fact]
    public void Array_ParamsWithArgumentsOnly()
    {
        // Take() with no arguments passes Array.Empty<int>().
        var site = Assert.Single(Sites("ArrayParams"));
        Assert.Equal("array", site.Kind);
        Assert.Contains("Take(1, 2)", site.Snippet, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ArrayConstantBytes")]
    [InlineData("ArrayConstantInts")]
    public void Array_ConstantDataAsReadOnlySpanIsNotReported(string property)
    {
        // The Widget in the same getter shows the body was scanned.
        var result = Run("Cases." + property);
        Assert.Equal(["Alloc.Widget"], result.Sites.Select(s => s.Type));
    }

    [Theory]
    [InlineData("ArraySpanTarget")]
    [InlineData("ArrayNonConstantReadOnlySpan")]
    public void Array_SpanTargetsThatStillAllocate(string method)
        => Assert.Equal(["array"], Kinds(method));

    [Fact]
    public void Array_CollectionExpressions()
    {
        var sites = Sites("ArrayCollectionExpressions");
        Assert.All(sites, s => Assert.Equal("array", s.Kind));
        Assert.Equal(
            [
                "int[]",
                "System.Collections.Generic.List<int>",
                "System.Collections.Generic.IEnumerable<int>",
                "System.Collections.Generic.ICollection<int>",
            ],
            sites.Select(s => s.Type));
    }

    [Fact]
    public void Array_SpreadIntoSpanAllocates()
        => Assert.Equal(["array"], Kinds("ArrayCollectionExpressionSpread"));

    // ---- boxing ----

    [Theory]
    [InlineData("BoxingToObject")]
    [InlineData("BoxingToInterface")]
    [InlineData("BoxingArgument")]
    public void Boxing_Conversion(string method)
    {
        var site = Assert.Single(Sites(method));
        Assert.Equal("boxing", site.Kind);
        Assert.Equal("int", site.Type);
    }

    [Fact]
    public void Boxing_ConcatOperandWithOwnToStringIsNotReported()
        => Assert.Equal(["string"], Kinds("BoxingConcatWithToString"));

    [Theory]
    [InlineData("BoxingConcatWithoutToString", "Alloc.Plain")]
    [InlineData("BoxingConcatTypeParameter", "T")]
    public void Boxing_ConcatOperandWithoutOwnToString(string method, string type)
    {
        var sites = Sites(method);
        Assert.Equal(["string", "boxing"], sites.Select(s => s.Kind).Order(StringComparer.Ordinal).Reverse());
        Assert.Equal(type, sites.Single(s => s.Kind == "boxing").Type);
    }

    [Fact]
    public void Boxing_ReceiverOfMethodDeclaredOnReferenceType()
    {
        var sites = Sites("BoxingReceiver");
        Assert.All(sites, s => Assert.Equal("boxing", s.Kind));
        Assert.Equal(["p.GetHashCode()", "c.ToString()", "p.GetType()"], sites.Select(s => s.Snippet));
    }

    [Fact]
    public void Boxing_TypeParameterReceiverIsNotReported()
    {
        var site = Assert.Single(Sites("BoxingTypeParameterReceiver"));
        Assert.Equal("object", site.Kind);
    }

    [Fact]
    public void Boxing_ExtensionBlockMemberOnStructIsNotReceiverBoxing()
        => Assert.Equal(["object"], Kinds("BoxingExtensionBlockOnStruct"));

    [Fact]
    public void Boxing_MethodGroupOnStructReceiver()
        => Assert.Equal(["boxing", "closure"], Kinds("BoxingMethodGroupOnStruct").Order(StringComparer.Ordinal));

    // ---- closure ----

    [Theory]
    [InlineData("ClosureCapturesLocal")]
    [InlineData("ClosureCapturesThis")]
    [InlineData("ClosureCapturesParameter")]
    [InlineData("ClosureExplicitDelegate")]
    [InlineData("ClosureInstanceMethodGroup")]
    [InlineData("ClosureLocalFunctionDelegate")]
    [InlineData("ClosureExtensionOnReceiver")]
    public void Closure_IsReported(string method)
    {
        var site = Assert.Single(Sites(method));
        Assert.Equal("closure", site.Kind);
        Assert.StartsWith("System.", site.Type, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ClosureNameof")]
    [InlineData("ClosureLocalFunctionKinds")]
    public void Closure_LambdasThatCaptureNothingAreNotReported(string method)
        => Assert.Equal(["object"], Kinds(method));

    [Fact]
    public void Closure_StaticFormExtensionMethodGroupIsCached()
        => Assert.Equal(["object"], Kinds("ClosureExtensionStaticForm"));

    [Fact]
    public void Closure_ConstLocalIsNotACapture()
        => Assert.Equal(["linq", "linq"], Kinds("ClosureConstLocal"));

    [Fact]
    public void Closure_WrappingAnExistingDelegate()
        => Assert.Equal(["closure"], Kinds("ClosureWrapsDelegate"));

    [Fact]
    public void Closure_LambdaConvertingACapturingLocalFunction()
        => Assert.Equal(["closure", "closure"], Kinds("ClosureMethodReferenceToLocal"));

    [Fact]
    public void Closure_NonCapturingLambdasAreNotReported()
        => Assert.Equal(["object"], Kinds("ClosureNonCapturing"));

    [Fact]
    public void Closure_ThroughLocalFunction()
    {
        var site = Assert.Single(Sites("ClosureThroughLocalFunction"));
        Assert.Equal("closure", site.Kind);
        Assert.Contains("Captures()", site.Snippet, StringComparison.Ordinal);
    }

    [Fact]
    public void Closure_NestedLambdaCapturesTheOuterLambdasParameter()
    {
        var site = Assert.Single(Sites("ClosureNested"));
        Assert.Equal("() => x", site.Snippet);
    }

    [Fact]
    public void Closure_StaticMethodGroupIsCached()
        => Assert.Equal(["object"], Kinds("ClosureStaticMethodGroup"));

    [Fact]
    public void Closure_StaticMethodGroupBeforeCSharp11IsReported()
    {
        // LocalRewriter_Conversion.cs caches a static method group only from C# 11 on.
        const string source = """
            using System;
            namespace Old;
            public class Groups
            {
                private static void StaticM() { }
                public Action Make() => StaticM;
            }
            """;
        var workspace = Load(source, LanguageVersion.CSharp10);
        Assert.Empty(Errors(workspace.Loaded));
        var result = Run("Groups.Make", workspace: workspace);
        Assert.Equal(["closure"], result.Sites.Select(s => s.Kind));
        Assert.Empty(Run("Groups.Make", workspace: Load(source, LanguageVersion.CSharp11)).Sites);
    }

    [Fact]
    public void Closure_NonCapturingLambdaInStaticConstructorIsReported()
    {
        var result = Run(scope: "Alloc.Statics");
        var site = Assert.Single(result.Sites);
        Assert.Equal("closure", site.Kind);
        Assert.Equal(["closure"], Run(scope: "Alloc.StaticLambdaStatics").Sites.Select(s => s.Kind));
    }

    [Fact]
    public void Closure_NonCapturingLambdaInAGenericLocalFunctionIsReported()
    {
        // ClosureConversion caches only a non-generic lowered lambda, and it takes the local function's type parameters.
        Assert.Contains(Run("GenericLocal.Count").Sites, s => s.Kind == "closure");
    }

    // ---- string ----

    [Theory]
    [InlineData("StringConcatChain")]
    [InlineData("StringCompound")]
    [InlineData("StringInterpolated")]
    [InlineData("StringFormattable")]
    [InlineData("StringInterpolatedInConcat")]
    public void String_IsReportedOncePerExpression(string method)
        => Assert.Equal(["string"], Kinds(method));

    [Fact]
    public void String_InterpolationConvertedToObjectIsAString()
    {
        var site = Assert.Single(Sites("StringInterpolationToObject"));
        Assert.Equal("string", site.Kind);
        Assert.Equal("string", site.Type);
    }

    [Fact]
    public void String_FormattableHoleBoxingIsNotReported()
    {
        // Stated limit: the hole's conversion to object is not in the operation tree.
        Assert.Equal(["string"], Kinds("StringFormattableHole"));
    }

    [Fact]
    public void String_HandlerAdditionIsNotReported() => Assert.Equal(["object"], Kinds("StringHandlerAddition"));

    [Fact]
    public void String_ConstantInterpolationIsNotReported() => Assert.Equal(["object"], Kinds("StringConstantInterpolated"));

    [Fact]
    public void String_CompoundAssignmentOperandsAreOneConcatenationEach()
        => Assert.Equal(["string", "string", "string"], Kinds("StringCompoundOperands"));

    [Theory]
    [InlineData("StringConstant")]
    [InlineData("StringHandler")]
    public void String_ConstantAndHandlerAreNotReported(string method)
        => Assert.Equal(["object"], Kinds(method));

    // ---- linq ----

    [Fact]
    public void Linq_WhereAndCount()
    {
        var sites = Sites("LinqWhere");
        Assert.Equal(["linq", "linq"], sites.Select(s => s.Kind));
        // Both calls start at xs: the shorter, Where, comes first.
        Assert.Equal(["System.Linq.Enumerable.Where", "System.Linq.Enumerable.Count"], sites.Select(s => s.Type));
    }

    [Fact]
    public void Linq_EmptyAndAsEnumerableAreNotReported() => Assert.Equal(["object"], Kinds("LinqNonAllocating"));

    [Fact]
    public void Linq_Materialize()
    {
        var site = Assert.Single(Sites("LinqToList"));
        Assert.Equal("materialize", site.Kind);
        Assert.Equal("System.Linq.Enumerable.ToList", site.Type);
    }

    [Fact]
    public void Linq_QuerySyntaxWithCapture()
        => Assert.Equal(["closure", "linq"], Kinds("LinqQuery").Order(StringComparer.Ordinal));

    // ---- foreach ----

    [Fact]
    public void Foreach_InterfaceEnumerator()
    {
        var site = Assert.Single(Sites("ForeachInterface"));
        Assert.Equal("enumeratorBoxing", site.Kind);
        Assert.Equal("System.Collections.Generic.IEnumerator<int>", site.Type);
    }

    [Fact]
    public void Foreach_StructEnumeratorArrayStringAndSpanAreNotReported()
        => Assert.Equal(["object"], Kinds("ForeachNotReported"));

    [Fact]
    public void Foreach_ArrayCastToInterface()
        => Assert.Equal(["enumeratorBoxing"], Kinds("ForeachCastArray"));

    [Theory]
    [InlineData("ForeachOverOrderBy", new[] { "enumeratorBoxing", "linq" })]
    [InlineData("ForeachOverDefaultIfEmpty", new[] { "enumeratorBoxing", "linq" })]
    [InlineData("ForeachOverVirtualIterator", new[] { "enumeratorBoxing" })]
    [InlineData("ForeachOverConcat", new[] { "enumeratorBoxing", "linq" })]
    [InlineData("ForeachOverOfType", new[] { "enumeratorBoxing", "linq" })]
    public void Foreach_OverAResultThatMayNotBeItsOwnEnumeratorIsReported(string method, string[] kinds)
        => Assert.Equal(kinds, Kinds(method).Order(StringComparer.Ordinal));

    [Fact]
    public void Foreach_OverTakeIsNotReported()
    {
        // Stated limit: Take can return an iterator that was already enumerated, whose GetEnumerator clones.
        Assert.Equal(["linq", "linq"], Kinds("ForeachOverTake"));
    }

    [Theory]
    [InlineData("ForeachOverLinq", new[] { "linq" })]
    [InlineData("ForeachOverSourceIterator", new[] { "object" })]
    [InlineData("ForeachAwaitSourceIterator", new[] { "asyncStateMachine" })]
    [InlineData("ForeachOverAsEnumerable", new[] { "enumeratorBoxing" })]
    public void Foreach_OverAnIteratorItCreatesIsNotEnumeratorBoxing(string method, string[] kinds)
        => Assert.Equal(kinds, Kinds(method).Order(StringComparer.Ordinal));

    [Fact]
    public void Foreach_AwaitForeach()
        => Assert.Equal(["asyncStateMachine", "enumeratorBoxing"], Kinds("ForeachAwait").Order(StringComparer.Ordinal));

    // ---- async / iterator ----

    [Theory]
    [InlineData("AsyncTask", "System.Threading.Tasks.Task")]
    [InlineData("AsyncTaskOfT", "System.Threading.Tasks.Task<int>")]
    public void Async_TaskReturning(string method, string type)
    {
        var site = Assert.Single(Sites(method));
        Assert.Equal("asyncStateMachine", site.Kind);
        Assert.Equal(type, site.Type);
    }

    [Theory]
    [InlineData("AsyncValueTask", new[] { "asyncStateMachine", "object" })]
    [InlineData("AsyncValueTaskOfT", new[] { "asyncStateMachine" })]
    [InlineData("AsyncVoid", new[] { "asyncStateMachine" })]
    [InlineData("AsyncValueTaskLambda", new[] { "asyncStateMachine" })]
    public void Async_EveryAsyncFunctionIsReported(string method, string[] kinds)
        => Assert.Equal(kinds, Kinds(method).Order(StringComparer.Ordinal));

    [Fact]
    public void Async_Lambda() => Assert.Equal(["asyncStateMachine"], Kinds("AsyncLambda"));

    [Fact]
    public void Iterator_IsReported()
    {
        var site = Assert.Single(Sites("Iterator"));
        Assert.Equal("iterator", site.Kind);
    }

    // ---- range ----

    [Fact]
    public void Range_ArrayAndString()
    {
        var sites = Sites("RangeArrayAndString");
        Assert.Equal(["rangeCopy", "rangeCopy"], sites.Select(s => s.Kind));
    }

    [Fact]
    public void Range_ListSliceFromCompiledCodeCopies()
    {
        var site = Assert.Single(Sites("RangeList"));
        Assert.Equal("rangeCopy", site.Kind);
        Assert.Equal("System.Collections.Generic.List<int>", site.Type);
    }

    [Fact]
    public void Range_IndexFromEndFollowsTheIndexer()
    {
        var site = Assert.Single(Sites("IndexFromEnd", transitive: true));
        Assert.Contains("Shelf.this[int].get", site.ContainingMethod, StringComparison.Ordinal);
    }

    [Fact]
    public void Range_SpanIsNotReported() => Assert.Equal(["object"], Kinds("RangeSpan"));

    // ---- throw paths ----

    [Theory]
    [InlineData("ThrowOperand", 0, 2)]
    [InlineData("ThrowBlock", 1, 2)]
    [InlineData("ThrowCatch", 0, 2)]
    [InlineData("ThrowSwitchSection", 1, 2)]
    [InlineData("ThrowDoesNotReturn", 0, 1)]
    public void Throw_ColdSitesAreOmittedByDefault(string method, int hot, int cold)
    {
        var result = Run("Cases." + method);
        Assert.Equal(hot, result.Sites.Count);
        Assert.All(result.Sites, s => Assert.False(s.InThrowPath));
        Assert.Equal(cold, result.ThrowPathSitesOmitted);

        var all = Run("Cases." + method, includeThrowPaths: true);
        Assert.Equal(hot + cold, all.Sites.Count);
        Assert.Equal(cold, all.Sites.Count(s => s.InThrowPath));
        Assert.Equal(0, all.ThrowPathSitesOmitted);
    }

    [Fact]
    public void Throw_ClosureCapturingAVariableFromOutsideTheThrowPathIsHot()
    {
        // The frame holding id is allocated when the method is entered, whether or not the throw happens.
        var site = Assert.Single(Sites("ThrowHotFrame"));
        Assert.Equal("closure", site.Kind);
        var local = Assert.Single(Sites("ThrowHotLocalFunctionFrame"));
        Assert.Equal("closure", local.Kind);
    }

    [Fact]
    public void Throw_ClosureCapturingAVariableIsNeverOnTheThrowPath()
    {
        // Its frame is allocated where the variable's scope begins, which is not modeled: the closure counts as hot.
        Assert.Equal(["closure", "closure"], Kinds("ThrowColdFrames"));
    }

    [Fact]
    public void Throw_ClosureCapturingOnlyThisFollowsTheThrowPath()
    {
        var result = Run("Cases.ThrowClosureOverThis");
        Assert.Empty(result.Sites);
        Assert.Equal(2, result.ThrowPathSitesOmitted);
    }

    [Fact]
    public void Throw_LocalFunctionCalledOnlyFromAThrowPathIsCold()
    {
        var result = Run("Cases.ThrowLocalHelper");
        Assert.Empty(result.Sites);
        Assert.Equal(2, result.ThrowPathSitesOmitted);
    }

    [Fact]
    public void Throw_ClosureInAColdLocalFunctionCapturingAParameterIsHot()
        => Assert.Equal(["closure"], Kinds("ThrowLocalHelperClosure"));

    [Fact]
    public void Throw_LocalFunctionCalledFromHotAndColdIsHot()
        => Assert.Equal(["object"], Kinds("LocalHotAndCold"));

    [Fact]
    public void Throw_DoesNotReturnCalleeIsCold()
    {
        var result = Run("Cases.ThrowViaHelper", transitive: true);
        Assert.Empty(result.Sites);
        Assert.Equal(2, result.ThrowPathSitesOmitted);
    }

    [Fact]
    public void Throw_DoesNotReturnRootIsWalkedAsWritten()
    {
        // Only a [DoesNotReturn] callee is cold as a whole. The loop keeps the block from ending in a throw on its own.
        var result = Run("ThrowHelper.ThrowList");
        Assert.False(Assert.Single(result.Sites, s => s.Type == "System.Text.StringBuilder").InThrowPath);
        Assert.Equal(1, result.ThrowPathSitesOmitted);
    }

    [Fact]
    public void Throw_ClosureOverASwitchSectionLocalIsHot()
    {
        // A local declared in a switch section belongs to the whole switch block, so its frame is allocated on entry.
        var site = Assert.Single(Sites("ThrowSwitchSectionLocalClosure"));
        Assert.Equal("closure", site.Kind);
    }

    [Fact]
    public void Throw_ColdCalleeIsReachedByItsShortestChain()
    {
        var result = Run("Chain.Root", transitive: true, includeThrowPaths: true);
        var leaf = Assert.Single(result.Sites, s => s.ContainingMethod.Contains("Leaf", StringComparison.Ordinal));
        Assert.Equal(4, leaf.CallChain.Count);
    }

    [Fact]
    public void Throw_CapturingExpressionTreeIsHot()
    {
        // The frame holding id is allocated on every call, as for a closure.
        var site = Assert.Single(Sites("ThrowExpressionTreeCapture"));
        Assert.Equal("object", site.Kind);
    }

    [Fact]
    public void Throw_CapturingClosureInAColdCalleeIsOmitted()
    {
        var result = Run("Cases.ThrowViaColdCalleeClosure", transitive: true);
        Assert.Empty(result.Sites);
        Assert.Contains(Run("Cases.ThrowViaColdCalleeClosure", transitive: true, includeThrowPaths: true).Sites,
            s => s.Kind == "closure" && s.InThrowPath);
    }

    [Fact]
    public void Throw_LocalFunctionCalledOnlyFromAColdLocalFunctionIsHot()
    {
        // Stated limit: a call from a sibling local function counts only by its position there.
        Assert.Equal(["object"], Kinds("ThrowNestedLocalHelpers"));
    }

    [Fact]
    public void Throw_LoopBeforeTrailingThrowIsHot()
        => Assert.Equal(["Alloc.Widget"], Sites("ThrowAfterLoop").Select(s => s.Type));

    [Fact]
    public void Callee_NameofPropertyIsNotFollowed()
        => Assert.Equal(["object"], Run("Notifier.First", transitive: true).Sites.Select(s => s.Kind));

    [Fact]
    public void Throw_BlockWithEarlyExitIsHot()
    {
        // The block ends in a throw, but the return inside it leaves the block on a normal path.
        var sites = Sites("ThrowBlockWithEarlyExit");
        var site = Assert.Single(sites, s => s.Kind == "object" && s.Type == "Alloc.Widget");
        Assert.False(site.InThrowPath);
    }

    [Fact]
    public void Throw_CalleeReachedOnlyFromThrowPathIsCold()
    {
        var result = Run("Cases.ThrowColdCallee", transitive: true, includeThrowPaths: true);
        Assert.All(result.Sites, s => Assert.True(s.InThrowPath));
        Assert.Contains(result.Sites, s => s.ContainingMethod.Contains("MakeError", StringComparison.Ordinal) && s.Kind == "object");
        Assert.Contains(result.Sites, s => s.ContainingMethod.Contains("Describe", StringComparison.Ordinal) && s.Kind == "string");
    }

    [Fact]
    public void Throw_CalleeReachedFromHotAndColdIsHot()
    {
        var result = Run("Cases.ThrowHotAndCold", transitive: true);
        var site = Assert.Single(result.Sites, s => s.ContainingMethod.Contains("Shared", StringComparison.Ordinal));
        Assert.False(site.InThrowPath);
    }

    // ---- transitive ----

    [Fact]
    public void Transitive_TwoCallsDeep()
    {
        var result = Run("Cases.TransitiveRoot", transitive: true);
        var site = Assert.Single(result.Sites);
        Assert.Equal("object", site.Kind);
        Assert.Contains("LevelB", site.ContainingMethod, StringComparison.Ordinal);
        Assert.Equal(3, site.CallChain.Count);
        Assert.Contains("TransitiveRoot", site.CallChain[0], StringComparison.Ordinal);
        Assert.Contains("LevelA", site.CallChain[1], StringComparison.Ordinal);
        Assert.Contains("LevelB", site.CallChain[2], StringComparison.Ordinal);
    }

    [Fact]
    public void Transitive_MaxDepthStopsTheWalk()
    {
        var result = Run("Cases.TransitiveRoot", transitive: true, maxDepth: 1);
        Assert.Empty(result.Sites);
        Assert.Equal(2, result.MethodsAnalyzed);
    }

    [Fact]
    public void Transitive_OffAnalyzesOnlyTheRoot()
    {
        var result = Run("Cases.TransitiveRoot");
        Assert.Empty(result.Sites);
        Assert.Equal(1, result.MethodsAnalyzed);
    }

    [Fact]
    public void Transitive_RecursionTerminates()
    {
        var result = Run("Cases.Recursive", transitive: true);
        Assert.Single(result.Sites);
        // Recursive itself, once, and Widget's implicit constructor, which could run field initializers.
        Assert.Equal(2, result.MethodsAnalyzed);
    }

    // ---- callees ----

    [Fact]
    public void Callee_PropertyAccessorsAndIndexer()
    {
        var result = Run("Cases.CalleeProperty", transitive: true);
        Assert.Equal(["array", "object", "object"], result.Sites.Select(s => s.Kind).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Callee_ConstructorRunsFieldInitializers()
    {
        var result = Run("Cases.CalleeConstructor", transitive: true);
        Assert.Equal(["object", "object"], result.Sites.Select(s => s.Kind));
        Assert.Contains(result.Sites, s => s.Type == "System.Collections.Generic.List<int>");
    }

    [Theory]
    [InlineData("CalleeBaseConstructor", new[] { "Alloc.Derived", "Alloc.Widget" })]
    [InlineData("CalleeImplicitConstructor", new[] { "Alloc.ImplicitCtor", "Alloc.Widget", "int[]" })]
    [InlineData("CalleePrimaryConstructor", new[] { "Alloc.Primary", "int[]" })]
    public void Callee_ConstructorChains(string method, string[] types)
    {
        var result = Run("Cases." + method, transitive: true);
        Assert.Equal(types, result.Sites.Select(s => s.Type).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Callee_UserDefinedOperatorAndConversion()
    {
        var result = Run("Cases.CalleeOperators", transitive: true);
        Assert.Equal(["array", "object"], result.Sites.Select(s => s.Kind).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Callee_ForeachGetEnumeratorInSource()
    {
        var result = Run("Cases.CalleeForeach", transitive: true);
        var site = Assert.Single(result.Sites);
        Assert.Equal("Alloc.Widget", site.Type);
        Assert.Contains("GetEnumerator", site.ContainingMethod, StringComparison.Ordinal);
    }

    [Fact]
    public void Callee_ExtensionMethodsAndExtensionMembers()
    {
        var result = Run("Cases.CalleeExtensions", transitive: true);
        Assert.Equal(3, result.Sites.Count);
        Assert.All(result.Sites, s => Assert.Equal("Alloc.Widget", s.Type));
    }

    [Fact]
    public void Callee_LocalFunctionBodyIsPartOfTheMethod()
    {
        var result = Run("Cases.CalleeLocalFunction", transitive: true);
        var site = Assert.Single(result.Sites);
        Assert.Contains("CalleeLocalFunction", site.ContainingMethod, StringComparison.Ordinal);
        // The method and Widget's implicit constructor; the local function is not a method of its own.
        Assert.Equal(2, result.MethodsAnalyzed);
    }

    [Fact]
    public void Callee_PartialMethodImplementation()
    {
        var site = Assert.Single(Run("Cases.CalleePartial", transitive: true).Sites);
        Assert.Contains("Compute", site.ContainingMethod, StringComparison.Ordinal);
    }

    [Fact]
    public void Callee_PartialPropertyImplementation()
        => Assert.Equal(["Alloc.Widget"], Run("Cases.CalleePartialProperty", transitive: true).Sites.Select(s => s.Type));

    [Fact]
    public void Callee_MethodGroupTargetIsFollowed()
        => Assert.Contains(Run("Cases.CalleeMethodGroup", transitive: true).Sites,
            s => s.ContainingMethod.Contains("ParseIt", StringComparison.Ordinal) && s.Type == "Alloc.Widget");

    [Theory]
    [InlineData("PartialHost.Compute", null)]
    [InlineData("PartialProps.Item", null)]
    [InlineData(null, "Alloc.PartialHost")]
    [InlineData(null, "Alloc.PartialProps")]
    public void Root_PartialMemberScansTheImplementation(string? symbol, string? scope)
        => Assert.Equal(["Alloc.Widget"], Run(symbol, scope: scope).Sites.Select(s => s.Type));

    [Fact]
    public void Callee_InterfaceDispatchIsNotFollowed()
    {
        var result = Run("Cases.CalleeVirtual", transitive: true);
        Assert.Empty(result.Sites);
    }

    // ---- roots ----

    [Fact]
    public void Scope_TypeName()
    {
        var result = Run(scope: "Alloc.Hot");
        Assert.Equal(4, result.Roots.Count);
        Assert.Equal(4, result.Sites.Count);
    }

    [Fact]
    public void Scope_NamespacePatternMatchesNothingOutside()
    {
        var result = Run(scope: "Other.*");
        Assert.Empty(result.Roots);
        Assert.Empty(result.Sites);
    }

    [Theory]
    [InlineData("**/Alloc/*.cs", true)]
    [InlineData("/src/Alloc/**", true)]
    [InlineData("**/Alloc/Case?.cs", true)]
    [InlineData("**/Other/*.cs", false)]
    [InlineData("/src/Alloc/C?.cs", false)]
    public void Scope_FileGlob(string glob, bool matches)
        => Assert.Equal(matches, Run(scope: glob).Roots.Count > 0);

    [Theory]
    [InlineData("HotPath")]
    [InlineData("HotPathAttribute")]
    [InlineData("Alloc.HotPathAttribute")]
    public void HotPath_MarkedMembersIncludingSubclassAndProperty(string name)
    {
        var result = Run(hotPathAttribute: name);
        Assert.Equal(3, result.Roots.Count);
        Assert.Equal(["array", "object", "object"], result.Sites.Select(s => s.Kind).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(result.Sites, s => s.ContainingMethod.Contains("Unmarked", StringComparison.Ordinal));
    }

    [Fact]
    public void HotPath_SubclassNameMatchesOnlyItself()
    {
        var result = Run(hotPathAttribute: "VeryHot");
        var root = Assert.Single(result.Roots);
        Assert.Contains("MarkedBySubclass", root, StringComparison.Ordinal);
    }

    [Fact]
    public void HotPath_CombinesWithScope()
    {
        var result = Run(scope: "Alloc.Cases", hotPathAttribute: "HotPath");
        Assert.Empty(result.Roots);
    }

    [Fact]
    public void Input_UnknownSymbolReturnsNull()
    {
        var (loaded, resolver) = Workspace.Value;
        Assert.Null(FindAllocationsLogic.Execute(
            loaded, resolver, new FindAllocationsOptions("Cases.Missing", null, null, true, 5, false, 500)));
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData("Cases.ObjectClass", "Alloc.*", null)]
    [InlineData("Cases.ObjectClass", null, "HotPath")]
    [InlineData(null, "Alloc.*.Bad.*", null)]
    public void Input_InvalidCombinations(string? symbol, string? scope, string? attribute)
    {
        var (loaded, resolver) = Workspace.Value;
        Assert.Throws<McpToolException>(() => FindAllocationsLogic.Execute(
            loaded, resolver, new FindAllocationsOptions(symbol, scope, attribute, true, 5, false, 500)));
    }

    [Fact]
    public void Input_PropertySymbolAnalyzesItsAccessors()
    {
        var result = Run("Hot.MarkedProperty");
        Assert.Equal(["object"], result.Sites.Select(s => s.Kind));
    }

    [Fact]
    public void Truncated_WhenMethodCapIsHit()
    {
        var (loaded, resolver) = Workspace.Value;
        var result = FindAllocationsLogic.Execute(
            loaded, resolver, new FindAllocationsOptions("Cases.TransitiveRoot", null, null, true, 5, false, MaxMethods: 2))!;
        Assert.True(result.Truncated);
        Assert.Equal(2, result.MethodsAnalyzed);
    }

    // ---- output ----

    [Fact]
    public void Summary_CountsReportedSitesByKind()
    {
        var result = Run(scope: "Alloc.Hot");
        Assert.Equal(3, result.Summary["object"]);
        Assert.Equal(1, result.Summary["array"]);
    }

    [Fact]
    public void Site_HasLocationSnippetAndProject()
    {
        var site = Assert.Single(Sites("ObjectClass"));
        Assert.Equal("/src/Alloc/Cases.cs", site.FilePath);
        Assert.True(site.Line > 0);
        Assert.Equal("new Widget()", site.Snippet);
        Assert.Equal("RenameProj", site.Project);
        Assert.Contains("ObjectClass", site.ContainingMethod, StringComparison.Ordinal);
        Assert.Single(site.CallChain);
    }

    [Fact]
    public void Roots_SameTypeNameInTwoNamespacesStaysDistinct()
    {
        var workspace = Load("""
            namespace First { public static class Worker { public static object Run() => new object(); } }
            namespace Second { public static class Worker { public static int[] Run() => new int[1]; } }
            public static class Worker { public static string Run() => new string('a', 2); }
            """);
        var result = Run(scope: "*", workspace: workspace);
        string[] names = ["First.Worker.Run()", "Second.Worker.Run()", "Worker.Run()"];
        Assert.Equal(names, result.Roots.Order(StringComparer.Ordinal));
        Assert.Equal(names, result.Sites.Select(s => s.ContainingMethod).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Roots_OverloadsWithSameNamedParameterTypesKeepTheirOwnLabels()
    {
        var workspace = Load("""
            namespace A { public sealed class Foo { } }
            namespace B { public sealed class Foo { } }
            namespace Work
            {
                public static class Worker
                {
                    public static object Run(A.Foo foo) => new object();
                    public static int[] Run(B.Foo foo) => new int[1];
                    public static void Both() { Run(new A.Foo()); Run(new B.Foo()); }
                }
            }
            """);
        string[] names = ["Work.Worker.Run(A.Foo)", "Work.Worker.Run(B.Foo)"];

        var result = Run("Worker.Run", workspace: workspace);
        Assert.Equal(names, result.Roots.Order(StringComparer.Ordinal));
        Assert.Equal(names, result.Sites.Select(s => s.ContainingMethod).Order(StringComparer.Ordinal));

        var chains = Run("Worker.Both", transitive: true, workspace: workspace).Sites
            .Where(s => s.CallChain.Count > 1)
            .Select(s => s.CallChain[^1]);
        Assert.Equal(names, chains.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Roots_TreeWithoutAFilePathIsWalkedOnce()
    {
        var workspace = RenameTestWorkspace.WithGeneratedTree(
            RenameTestWorkspace.Create(RenameTestWorkspaceOptions.FrameworkReferences, ("/src/Alloc/Plain.cs", "namespace Alloc; public static class Plain { }")),
            "", "namespace Gen; public static class Made { public static object Make() => new object(); }");
        var result = Run("Made.Make", workspace: workspace);
        Assert.Equal(1, result.MethodsAnalyzed);
        Assert.Equal(["object"], result.Sites.Select(s => s.Type));
    }

    // ---- one project built for two target frameworks ----

    private const string TargetsSource = """
        namespace Targets;

        public sealed class Widget { }

        public static class Shared
        {
            public static object Root()
            {
                var shared = new object();
        #if NET10
                var only = new System.Text.StringBuilder();
        #endif
                return shared;
            }

            public static string Consumer(bool fail)
            {
                if (fail) Consume(new Widget());
                return "";
            }

        #if COLD
            [System.Diagnostics.CodeAnalysis.DoesNotReturn]
        #endif
            private static void Consume(object o) => throw new System.InvalidOperationException();
        }
        """;

    /// <summary>
    /// A project with two target frameworks, as MSBuild loads it: two projects with one assembly name, each with its
    /// own parse of the same file. <paramref name="symbols"/> are defined in the project named
    /// <paramref name="definedIn"/>. The tests run with each, so whichever target is walked first, it is once the one
    /// with the symbols and once the other.
    /// </summary>
    private static (LoadedSolution Loaded, SymbolResolver Resolver) MultiTarget(string definedIn, params string[] symbols)
    {
        var (created, _) = RenameTestWorkspace.Create(
            RenameTestWorkspaceOptions.FrameworkReferences | RenameTestWorkspaceOptions.PreviewLanguage,
            ("Lib(net8.0)", [("/src/Lib/Shared.cs", TargetsSource)]),
            ("Lib(net10.0)", [("/src/Lib/Shared.cs", TargetsSource)]));
        var solution = created.Solution;
        var ids = solution.ProjectIds.ToList();
        foreach (var id in ids)
            solution = solution.WithProjectReferences(id, []).WithProjectAssemblyName(id, "Lib");
        var target = solution.Projects.Single(p => p.Name == definedIn);
        solution = solution.WithProjectParseOptions(
            target.Id, ((CSharpParseOptions)target.ParseOptions!).WithPreprocessorSymbols(symbols));

        var compilations = new System.Collections.Concurrent.ConcurrentDictionary<ProjectId, Compilation>();
        foreach (var id in ids)
            compilations[id] = solution.GetProject(id)!.GetCompilationAsync().GetAwaiter().GetResult()!;
        var loaded = new LoadedSolution { Solution = solution, Compilations = compilations };
        return (loaded, new SymbolResolver(loaded));
    }

    private const string PlatformDefinitionSource = """
        namespace Targets
        {
            public static partial class Platform
            {
                public static partial object Run();
                public static partial object Value { get; }
            }
        }
        """;

    private const string PlatformPartSource = """
        namespace Targets
        {
            public static partial class Platform
            {
                public static partial object Run() => new ALLOCATED();
                public static partial object Value => new ALLOCATED();
                public static object Own() => new ALLOCATED();
                public static partial object OwnPartial();
                public static partial object OwnPartial() => new ALLOCATED();
            }
        }
        """;

    [Theory]
    [InlineData("Platform.Run")]
    [InlineData("Platform.Value")]
    [InlineData("Platform.Own")]
    [InlineData("Platform.OwnPartial")]
    public void MultiTarget_AMemberInEachTargetsOwnFileIsWalkedInEach(string symbol)
    {
        // A type with a shared file and a file that only one target compiles, as for platform files: a partial member
        // defined in the shared file, or a member declared only in the target's own file.
        var (created, _) = RenameTestWorkspace.Create(
            RenameTestWorkspaceOptions.FrameworkReferences | RenameTestWorkspaceOptions.PreviewLanguage,
            ("Lib(net8.0)", [
                ("/src/Lib/Platform.cs", PlatformDefinitionSource),
                ("/src/Lib/Platform.net8.cs", PlatformPartSource.Replace("ALLOCATED", "System.Text.StringBuilder", StringComparison.Ordinal)),
            ]),
            ("Lib(net10.0)", [
                ("/src/Lib/Platform.cs", PlatformDefinitionSource),
                ("/src/Lib/Platform.net10.cs", PlatformPartSource.Replace("ALLOCATED", "object", StringComparison.Ordinal)),
            ]));
        var solution = created.Solution;
        foreach (var id in solution.ProjectIds)
            solution = solution.WithProjectReferences(id, []).WithProjectAssemblyName(id, "Lib");
        var workspace = Compiled(solution);
        Assert.Empty(Errors(workspace.Loaded));

        var result = Run(symbol, workspace: workspace);
        Assert.Equal(["System.Text.StringBuilder", "object"], result.Sites.Select(s => s.Type).Order(StringComparer.Ordinal));
    }

    private static (LoadedSolution Loaded, SymbolResolver Resolver) Compiled(Solution solution)
    {
        var compilations = new System.Collections.Concurrent.ConcurrentDictionary<ProjectId, Compilation>();
        foreach (var id in solution.ProjectIds)
            compilations[id] = solution.GetProject(id)!.GetCompilationAsync().GetAwaiter().GetResult()!;
        var loaded = new LoadedSolution { Solution = solution, Compilations = compilations };
        return (loaded, new SymbolResolver(loaded));
    }

    [Theory]
    [InlineData("Lib(net8.0)")]
    [InlineData("Lib(net10.0)")]
    public void MultiTarget_EachTargetIsWalkedAndASharedSiteIsReportedOnce(string definedIn)
    {
        var workspace = MultiTarget(definedIn, "NET10");
        Assert.Empty(Errors(workspace.Loaded));
        var result = Run("Shared.Root", workspace: workspace);
        Assert.Equal(2, result.MethodsAnalyzed);
        Assert.Equal(["System.Text.StringBuilder", "object"], result.Sites.Select(s => s.Type).Order(StringComparer.Ordinal));
        Assert.Equal(["Targets.Shared.Root()"], result.Roots);
    }

    [Theory]
    [InlineData("Lib(net8.0)")]
    [InlineData("Lib(net10.0)")]
    public void MultiTarget_ASiteOnANormalPathInOneTargetIsNormal(string definedIn)
    {
        // Consume is [DoesNotReturn] in one target only, so the Widget is on a throw path there and not in the other.
        var result = Run("Shared.Consumer", includeThrowPaths: true, workspace: MultiTarget(definedIn, "COLD"));
        var widget = Assert.Single(result.Sites, s => s.Type == "Targets.Widget");
        Assert.False(widget.InThrowPath);
    }

    // ---- callee member kinds, constructor chains and records ----

    [Fact]
    public void More_SourceCompiles() => Assert.Empty(Errors(MoreWorkspace.Value.Loaded));

    private static List<AllocationSite> MoreSites(string symbol, bool transitive = true)
        => Run(symbol, transitive: transitive, workspace: MoreWorkspace.Value).Sites.ToList();

    [Theory]
    [InlineData("Uses.Unsubscribes", new[] { "array" })]
    [InlineData("Uses.Writes", new[] { "array", "object" })]
    [InlineData("Props.Value", new[] { "array", "object" })]
    [InlineData("Uses.Deconstructs", new[] { "object" })]
    [InlineData("Uses.Matches", new[] { "object" })]
    [InlineData("Uses.Ops", new[] { "array", "array" })]
    [InlineData("Uses.Subscribes", new[] { "object" })]
    [InlineData("Uses.Awaits", new[] { "asyncStateMachine", "object" })]
    [InlineData("Uses.Bump", new[] { "array", "object" })]
    public void More_CalleeMemberKinds(string symbol, string[] kinds)
        => Assert.Equal(kinds, MoreSites(symbol).Select(s => s.Kind).Order(StringComparer.Ordinal));

    [Fact]
    public void More_RecordPrimaryConstructorRunsTheBaseRecordsInitializers()
        => Assert.Equal(
            ["More.DerivedRecord", "System.Collections.Generic.List<int>"],
            MoreSites("Uses.MakeRecord").Select(s => s.Type).Order(StringComparer.Ordinal));

    [Theory]
    [InlineData("Uses.MakeService", "More.Service")]
    [InlineData("Uses.MakePositional", "More.PositionalOnPlainBase")]
    public void More_PrimaryConstructorWithoutBaseArgumentsRunsTheBaseConstructor(string symbol, string type)
        => Assert.Equal([type, "System.Collections.Generic.List<int>"], MoreSites(symbol).Select(s => s.Type).Order(StringComparer.Ordinal));

    [Fact]
    public void More_BaseCallInAStructBoxesThis()
    {
        Assert.Equal(["boxing"], MoreSites("BaseCaller.ToString").Select(s => s.Kind));
        Assert.Equal(["boxing"], MoreSites("BaseCaller.GetHashCode").Select(s => s.Kind));
    }

    [Fact]
    public void More_DefaultStructCreationRunsNoInitializers()
    {
        Assert.Equal(["int[]"], MoreSites("Uses.MakeDefaultStruct").Select(s => s.Type));
        Assert.Equal(["object"], MoreSites("Uses.MakeInitStruct").Select(s => s.Type));
    }

    [Fact]
    public void More_CompilerGeneratedRecordMembersAreNotFollowed()
        => Assert.Equal(["int[]"], MoreSites("Uses.SameRecord").Select(s => s.Type));

    [Fact]
    public void More_ConstructorChainingToThisRunsInitializersOnce()
        => Assert.Equal(["More.Chained", "int[]"], MoreSites("Uses.MakeChained").Select(s => s.Type).Order(StringComparer.Ordinal));

    [Fact]
    public void More_ConstantEnumDataIsNotReportedAndStringArrayIs()
    {
        Assert.Equal(["object"], MoreSites("Spans.Flags").Select(s => s.Kind));
        Assert.Equal(["array"], MoreSites("Spans.Names").Select(s => s.Kind));
    }

    [Fact]
    public void More_AsyncAndIteratorLocalFunctions()
        => Assert.Equal(["asyncStateMachine", "iterator"], MoreSites("Uses.Locals", transitive: false).Select(s => s.Kind).Order(StringComparer.Ordinal));

    [Fact]
    public void More_IteratorProperty()
    {
        var site = Assert.Single(MoreSites("Uses.IteratorProperty"));
        Assert.Equal("iterator", site.Kind);
        Assert.StartsWith("get", site.Snippet, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Uses.WritesRef", new[] { "int[]", "object" })]
    [InlineData("Uses.WritesLast", new[] { "int[]", "long[]" })]
    [InlineData("Uses.ReadsLast", new[] { "long[]", "object" })]
    [InlineData("Uses.BumpsLast", new[] { "int[]", "long[]", "object" })]
    [InlineData("Uses.MakeRing", new[] { "More.Ring", "int[]", "long[]" })]
    public void More_AccessorFollowsTheUse(string symbol, string[] types)
        => Assert.Equal(types, MoreSites(symbol).Select(s => s.Type).Order(StringComparer.Ordinal));

    [Theory]
    [InlineData("Uses.MakeChainedStruct", new[] { "object" })]
    [InlineData("Uses.MakeImplicitDerived", new[] { "More.ImplicitDerived", "object" })]
    [InlineData("Uses.MakePrimaryDerived", new[] { "More.PrimaryDerived", "object" })]
    [InlineData("Uses.MakeOptionalOnlyDerived", new[] { "More.OptionalOnlyDerived", "int[]" })]
    [InlineData("Uses.MakePrivateDefaultDerived", new[] { "More.PrivateDefaultDerived", "long[]" })]
    [InlineData("Uses.MakePriorityDerived", new[] { "More.PriorityDerived", "int[]" })]
    // Below the parameterless one's priority, LowPriorityBase(int n = 1) applies in its normal form and wins over the
    // params one, which applies only in its expanded form.
    [InlineData("Uses.MakeLowPriorityDerived", new[] { "More.LowPriorityDerived", "int[]" })]
    [InlineData("Uses.MakeOptionalAndParamsDerived", new[] { "More.OptionalAndParamsDerived", "int[]" })]
    [InlineData("Uses.MakeOptionalAndParamsExplicit", new[] { "More.OptionalAndParamsExplicit", "int[]" })]
    [InlineData("Uses.MakeParamsOnlyDerived", new[] { "More.ParamsOnlyDerived", "long[]" })]
    public void More_ConstructorFollowsTheConstructorItChainsTo(string symbol, string[] types)
        => Assert.Equal(types, MoreSites(symbol).Select(s => s.Type).Order(StringComparer.Ordinal));

    [Fact]
    public void More_ChainingToAnExplicitParameterlessStructConstructorLeavesItTheInitializers()
    {
        var site = Assert.Single(MoreSites("Uses.MakeExplicitDefaultStruct"), s => s.Type == "object");
        Assert.EndsWith("ExplicitDefaultStruct()", site.ContainingMethod, StringComparison.Ordinal);
    }

    private const string PriorityLibrarySource = """
        using System.Runtime.CompilerServices;
        namespace Lib
        {
            public sealed class Box { }
            public class Base
            {
                [OverloadResolutionPriority(1)] public Base(int n = 1) { _ = new int[n]; }
                public Base() { _ = new Box(); }
            }
        }
        """;

    private const string PriorityAppSource = """
        namespace App
        {
            public sealed class Derived : Lib.Base { }
            public sealed class Explicit : Lib.Base { public Explicit() { } }
            public static class Entry { public static object Create() { return new Derived(); } }
        }
        """;

    [Theory]
    [InlineData(LanguageVersion.CSharp12, "Lib.Base.Base()", new[] { "App.Derived", "Lib.Box" })]
    [InlineData(LanguageVersion.CSharp13, "Lib.Base.Base(int)", new[] { "App.Derived", "int[]" })]
    public void Roots_ImplicitBaseCallAppliesOverloadResolutionPriorityFromCSharp13(
        LanguageVersion appVersion, string bound, string[] types)
    {
        // The compiler ignores [OverloadResolutionPriority] below C# 13, by the language version of the derived type's
        // compilation, also on a base constructor in a C# 13 library.
        var (created, _) = RenameTestWorkspace.Create(
            RenameTestWorkspaceOptions.FrameworkReferences | RenameTestWorkspaceOptions.PreviewLanguage,
            ("Lib", [("/src/Lib/Base.cs", PriorityLibrarySource)]),
            ("App", [("/src/App/App.cs", PriorityAppSource)]));
        var app = created.Solution.Projects.Single(p => p.Name == "App");
        var solution = app.WithParseOptions(((CSharpParseOptions)app.ParseOptions!).WithLanguageVersion(appVersion)).Solution;
        var compilations = new System.Collections.Concurrent.ConcurrentDictionary<ProjectId, Compilation>();
        foreach (var id in solution.ProjectIds)
            compilations[id] = solution.GetProject(id)!.GetCompilationAsync().GetAwaiter().GetResult()!;
        var loaded = new LoadedSolution { Solution = solution, Compilations = compilations };
        Assert.Empty(Errors(loaded));
        Assert.Equal(bound, BoundBaseConstructor(compilations[app.Id], "App.Explicit"));

        var result = Run("Entry.Create", transitive: true, workspace: (loaded, new SymbolResolver(loaded)));
        Assert.Equal(types, result.Sites.Select(s => s.Type).Order(StringComparer.Ordinal));
    }

    /// <summary>The compiler's own pick for the implicit base() call of the type's one explicit constructor.</summary>
    private static string BoundBaseConstructor(Compilation compilation, string type)
    {
        var ctor = compilation.GetTypeByMetadataName(type)!.InstanceConstructors.Single().DeclaringSyntaxReferences.Single().GetSyntax();
        var body = (IConstructorBodyOperation)compilation.GetSemanticModel(ctor.SyntaxTree).GetOperation(ctor)!;
        return body.Initializer!.DescendantsAndSelf().OfType<IInvocationOperation>().Single().TargetMethod.ToDisplayString();
    }

    [Theory]
    [InlineData("2", "-2", "Polyfill.Base.Base()", "object")]
    [InlineData("-2", "2", "Polyfill.Base.Base(int)", "int[]")]
    public void Roots_ImplicitBaseCallUsesTheLastOverloadResolutionPriorityAttribute(string first, string last, string bound, string type)
    {
        // A polyfill may allow the attribute more than once; the compiler keeps the last one, as each overwrites it.
        var source = """
            namespace System.Runtime.CompilerServices
            {
                [AttributeUsage(AttributeTargets.Constructor | AttributeTargets.Method, AllowMultiple = true)]
                public sealed class OverloadResolutionPriorityAttribute(int priority) : Attribute
                {
                    public int Priority { get; } = priority;
                }
            }
            namespace Polyfill
            {
                using System.Runtime.CompilerServices;
                public class Base
                {
                    public Base() { _ = new object(); }
                    [OverloadResolutionPriority(FIRST)][OverloadResolutionPriority(LAST)] public Base(int n = 1) { _ = new int[n]; }
                }
                public sealed class Derived : Base { }
                public sealed class Explicit : Base { public Explicit() { } }
                public static class Entry { public static object Create() { return new Derived(); } }
            }
            """.Replace("FIRST", first, StringComparison.Ordinal).Replace("LAST", last, StringComparison.Ordinal);
        var workspace = Load(source);
        Assert.Empty(Errors(workspace.Loaded));
        Assert.Equal(bound, BoundBaseConstructor(workspace.Loaded.Compilations.Values.Single(), "Polyfill.Explicit"));

        var result = Run("Entry.Create", transitive: true, workspace: workspace);
        Assert.Equal(["Polyfill.Derived", type], result.Sites.Select(s => s.Type).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void More_ShorterThrowPathExpandsAMethodReachedNormallyAtMaxDepth()
    {
        // Root -> Middle -> Shared is normal and ends at maxDepth; Root -> Shared is a throw path, one call shorter.
        // Throw paths are decided within maxDepth: Leaf also runs through Middle, but one call beyond it.
        var result = Run("Depth.Root", transitive: true, maxDepth: 2, includeThrowPaths: true, workspace: MoreWorkspace.Value);
        Assert.False(Assert.Single(result.Sites, s => s.Type == "System.InvalidOperationException").InThrowPath);
        var leaf = Assert.Single(result.Sites, s => s.Type == "int[]");
        Assert.True(leaf.InThrowPath);
        Assert.Equal(3, leaf.CallChain.Count);
        Assert.Equal(1, Run("Depth.Root", transitive: true, maxDepth: 2, workspace: MoreWorkspace.Value).ThrowPathSitesOmitted);
    }

    [Theory]
    [InlineData("Handlers.Factory", new[] { "System.Collections.Generic.List<int>" }, 1)]
    [InlineData("Handlers.AsyncFactory", new[] { "System.Collections.Generic.List<int>", "System.Threading.Tasks.Task<object>" }, 0)]
    [InlineData("Handlers.LocalFunctionFactory", new[] { "System.Collections.Generic.List<int>" }, 1)]
    [InlineData("Handlers.NestedLocalFunctionFactory", new[] { "System.Collections.Generic.List<int>" }, 1)]
    [InlineData("Handlers.ColdLocalFunctionFactory", new[] { "System.Collections.Generic.List<int>" }, 0)]
    [InlineData("Handlers.ThrowingFactory", new string[0], 1)]
    [InlineData("Handlers.NestedInColdLocalFunctionFactory", new[] { "System.Collections.Generic.List<int>" }, 1)]
    [InlineData("Handlers.Rearm", new[] { "System.InvalidOperationException" }, 0)]
    [InlineData("Handlers.Validate", new string[0], 2)]
    public void More_AFunctionWrittenOnAThrowPathRunsWhereItIsInvoked(string symbol, string[] types, int omitted)
    {
        // The lambda or local function may be invoked after the handler returns. A throw inside it stays cold, and so
        // do the allocations made in the handler itself, a local function called directly in the cold one that
        // declares it, and an iterator local function called only on a throw path. A lambda that calls its own local
        // function again may run it later on a normal path.
        var result = Run(symbol, workspace: MoreWorkspace.Value);
        Assert.Equal(types, result.Sites.Select(s => s.Type).Order(StringComparer.Ordinal));
        Assert.Equal(omitted, result.ThrowPathSitesOmitted);
    }

    [Theory]
    [InlineData("Handlers.MethodGroupFactory", new[] { "System.Collections.Generic.List<int>" }, 1)]
    [InlineData("Handlers.DoesNotReturnMethodGroup", new[] { "System.Func<object>" }, 2)]
    [InlineData("Handlers.ColdLocalMethodGroupFactory", new[] { "System.Collections.Generic.List<int>" }, 1)]
    [InlineData("Handlers.ColdCallerFactory", new string[0], 2)]
    public void More_AMethodGroupMadeOnAThrowPathRunsWhereItIsInvoked(string symbol, string[] types, int omitted)
    {
        // The delegate made in the handler, or in a cold local function, is on the throw path, but its target may run
        // after the handler returns, as a lambda's body may. A [DoesNotReturn] target stays cold wherever its delegate
        // is made, and so does every callee of a method that runs only on throw paths.
        var result = Run(symbol, transitive: true, workspace: MoreWorkspace.Value);
        Assert.Equal(types, result.Sites.Select(s => s.Type).Order(StringComparer.Ordinal));
        Assert.Equal(omitted, result.ThrowPathSitesOmitted);
    }

    [Theory]
    [InlineData("More.Bag", new[] { "More.Bag.GetEnumerator()", "More.Bag.System.Collections.IEnumerable.GetEnumerator()" })]
    [InlineData("More.StaticAndInstance", new[] { "More.StaticAndInstance.StaticAndInstance()", "static More.StaticAndInstance.StaticAndInstance()" })]
    public void Roots_ExplicitImplementationsAndStaticConstructorsKeepTheirOwnLabels(string scope, string[] roots)
        => Assert.Equal(roots, Run(scope: scope, workspace: MoreWorkspace.Value).Roots.Order(StringComparer.Ordinal));

    [Fact]
    public void Roots_OverloadsThatDifferOnlyByRefKeepTheirOwnLabels()
    {
        var result = Run("RefOverloads.Run", workspace: MoreWorkspace.Value);
        Assert.Equal(["More.RefOverloads.Run(int)", "More.RefOverloads.Run(ref int)"], result.Roots.Order(StringComparer.Ordinal));
        Assert.Equal(
            ["More.RefOverloads.Run(int)", "More.RefOverloads.Run(ref int)"],
            result.Sites.Select(s => s.ContainingMethod).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void More_StaticMethodGroupInStaticConstructorIsReported()
    {
        var result = Run(scope: "More.StaticsMore", workspace: MoreWorkspace.Value);
        Assert.Equal(["closure"], result.Sites.Select(s => s.Kind));
    }

    [Fact]
    public void Input_NegativeDepthIsRejected()
    {
        var (loaded, resolver) = Workspace.Value;
        Assert.Throws<McpToolException>(() => FindAllocationsLogic.Execute(
            loaded, resolver, new FindAllocationsOptions("Cases.ObjectClass", null, null, true, -1, false, 500)));
    }
}
